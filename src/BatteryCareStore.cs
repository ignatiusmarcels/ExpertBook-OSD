using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    /// <summary>
    /// Synchronizes Battery Care (80% / 100%) across all system-wide ASUS locations so the charge limit
    /// persists permanently across cold boots, at the Windows lock screen (before login), across S3/S4/Modern
    /// Standby, and across all Windows user accounts — matching MyASUS &amp; ASUSOptimization service behavior:
    ///
    ///   1. HKLM\SOFTWARE\ASUS\ASUS System Control Interface\AsusOptimization\ASUS Keyboard Hotkeys
    ///        -> ChargingRate (REG_DWORD: 80 or 100)
    ///      Read directly by ASUSOptimization (LocalSystem service) on Boot, S3/S4/MS resume, monitor wake,
    ///      and battery percentage changes.
    ///   2. C:\ProgramData\ASUS\ASUS System Control Interface\AsusOptimization\Customization.ini
    ///        -> [BatteryHealthCharging] version=3, value=80|100
    ///   3. WMI root\wmi -> AsusAtkWmi_WMNB -> DEVS(0x00120057, 80|100)
    ///   4. Shared ExpertBookOSD.ini -> BatteryCareLimit=80|100
    ///   5. Optional background restart of ASUSOptimization service on manual toggles so its in-memory
    ///      g_ChargingRate cache never pushes a stale 100% value back to the EC later.
    /// </summary>
    public static class BatteryCareStore
    {
        public const string AsusHotkeyRegSubKey =
            @"SOFTWARE\ASUS\ASUS System Control Interface\AsusOptimization\ASUS Keyboard Hotkeys";
        public const string ChargingRateValueName = "ChargingRate";
        private const string AsusOptimizationServiceName = "ASUSOptimization";

        public static readonly string AsusCustomizationIniPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"ASUS\ASUS System Control Interface\AsusOptimization\Customization.ini");

        private const string CustomizationSection = "BatteryHealthCharging";

        private static readonly object _serviceSyncLock = new object();
        private static int _pendingServiceSyncLimit = -1;
        private static int _serviceSyncRunning;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WritePrivateProfileString(
            string lpAppName,
            string lpKeyName,
            string lpString,
            string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetPrivateProfileInt(
            string lpAppName,
            string lpKeyName,
            int nDefault,
            string lpFileName);

        /// <summary>
        /// Reads the authoritative system-wide Battery Care limit (80 or 100).
        /// Priority:
        ///   1. HKLM\...\ASUS Keyboard Hotkeys\ChargingRate (authoritative source for ASUSOptimization service)
        ///   2. C:\ProgramData\...\AsusOptimization\Customization.ini [BatteryHealthCharging] value
        ///   3. Local ExpertBookOSD.ini fallback (defaults to 100)
        /// </summary>
        public static int ReadSystemLimit(AppConfig fallbackConfig)
        {
            int regRate;
            if (TryReadRegistryChargingRate(out regRate))
                return regRate;

            int iniRate;
            if (TryReadCustomizationIni(out iniRate))
                return iniRate;

            if (fallbackConfig != null && AppConfig.IsValidBatteryLimit(fallbackConfig.BatteryCareLimit))
                return fallbackConfig.BatteryCareLimit;

            return 100;
        }

        public static bool HasSystemWideSetting()
        {
            int dummy;
            return TryReadRegistryChargingRate(out dummy) || TryReadCustomizationIni(out dummy);
        }

        /// <summary>
        /// Atomically writes the target Battery Care threshold (80 or 100) to all 4 stores
        /// and asynchronously restarts ASUSOptimization so its in-memory cache stays in sync.
        /// </summary>
        public static bool ApplySystemWide(AsusWmiController wmi, AppConfig config, int limitPercent)
        {
            return ApplySystemWide(wmi, config, limitPercent, true);
        }

        /// <summary>
        /// Atomically writes the target Battery Care threshold (80 or 100) to:
        ///   1. HKLM\...\ASUS Keyboard Hotkeys\ChargingRate (REG_DWORD)
        ///   2. C:\ProgramData\...\Customization.ini ([BatteryHealthCharging] version=3, value=80|100)
        ///   3. ASUS ACPI WMI EC register DEVS(0x00120057, 80|100)
        ///   4. Shared ExpertBookOSD.ini mirror
        /// Optionally restarts ASUSOptimization asynchronously to reload its in-memory g_ChargingRate.
        /// </summary>
        public static bool ApplySystemWide(AsusWmiController wmi, AppConfig config, int limitPercent, bool syncAsusService)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(limitPercent);

            // 1. Update HKLM ChargingRate first so ASUSOptimization service immediately sees the target rate
            bool regOk = TryWriteRegistryChargingRate(normalized);

            // 2. Update ProgramData Customization.ini before & after WMI DEVS so driver callbacks stay in sync
            TryWriteCustomizationIni(normalized);

            // 3. Apply directly to EC hardware via WMI DEVS(0x00120057, 80|100)
            bool wmiOk = ApplyWmiLimit(wmi, normalized);

            // 4. Re-affirm Customization.ini & HKLM after DEVS in case ASUS driver hook touched either
            TryWriteCustomizationIni(normalized);
            if (!regOk)
            {
                TryWriteRegistryChargingRate(normalized);
            }

            // 5. Mirror into shared ExpertBookOSD.ini
            if (config != null)
            {
                config.BatteryCareLimit = normalized;
                config.BatteryCareConfigured = true;
                config.Save();
            }

            // 6. Restart ASUSOptimization asynchronously so its in-memory cache matches HKLM ChargingRate
            if (syncAsusService && wmiOk)
            {
                RestartAsusOptimizationServiceAsync(normalized);
            }

            return wmiOk;
        }

        /// <summary>
        /// Silently re-enforces HKLM ChargingRate, Customization.ini, and EC DEVS(0x00120057, limit)
        /// without touching ExpertBookOSD.ini or restarting ASUSOptimization.
        /// Used by self-healing guards, AC plug-in retries, and delayed post-wake enforcement.
        /// </summary>
        public static void EnforceLimitSilent(AsusWmiController wmi, int limitPercent)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(limitPercent);
            TryWriteRegistryChargingRate(normalized);
            TryWriteCustomizationIni(normalized);
            ApplyWmiLimit(wmi, normalized);
        }

        /// <summary>
        /// Ensures HKLM ChargingRate, Customization.ini, ExpertBookOSD.ini, and EC 0x00120057
        /// are all aligned to the current authoritative system-wide setting without changing the user's choice.
        /// </summary>
        public static int SyncAndEnforceOnStartup(AsusWmiController wmi, AppConfig config)
        {
            int activeLimit = ReadSystemLimit(config);

            EnforceLimitSilent(wmi, activeLimit);

            if (config != null)
            {
                if (config.BatteryCareLimit != activeLimit || !File.Exists(AppConfig.ConfigFilePath))
                {
                    config.BatteryCareLimit = activeLimit;
                    config.BatteryCareConfigured = true;
                    config.Save();
                }
            }

            return activeLimit;
        }

        /// <summary>
        /// Coalesces and runs a background non-blocking restart of ASUSOptimization so its in-memory
        /// g_ChargingRate reloads the newly written HKLM\...\ChargingRate value, then re-affirms EC.
        /// </summary>
        public static void RestartAsusOptimizationServiceAsync(int expectedLimit)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(expectedLimit);
            lock (_serviceSyncLock)
            {
                _pendingServiceSyncLimit = normalized;
            }

            if (Interlocked.CompareExchange(ref _serviceSyncRunning, 1, 0) != 0)
            {
                // Worker already in flight; it will pick up _pendingServiceSyncLimit before exiting.
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    while (true)
                    {
                        int targetLimit;
                        lock (_serviceSyncLock)
                        {
                            targetLimit = _pendingServiceSyncLimit;
                            _pendingServiceSyncLimit = -1;
                        }

                        if (targetLimit < 0)
                            break;

                        PerformAsusServiceSync(targetLimit);
                    }
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _serviceSyncRunning, 0);

                    // Close the check-then-exit race if another toggle arrived right before clearing the flag
                    int leftover;
                    lock (_serviceSyncLock)
                    {
                        leftover = _pendingServiceSyncLimit;
                    }
                    if (leftover >= 0)
                    {
                        RestartAsusOptimizationServiceAsync(leftover);
                    }
                }
            });
        }

        /// <summary>
        /// Synchronously restarts ASUSOptimization so its in-memory g_ChargingRate reloads
        /// HKLM\...\ChargingRate, then re-affirms EC. Intended for short-lived CLI invocations (--battery).
        /// </summary>
        public static void SyncAsusOptimizationServiceBlocking(int expectedLimit)
        {
            try
            {
                PerformAsusServiceSync(expectedLimit);
            }
            catch
            {
            }
        }

        private static void PerformAsusServiceSync(int expectedLimit)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(expectedLimit);

            // Stop ASUSOptimization cleanly (up to 4s)
            RunScCommand("stop " + AsusOptimizationServiceName);
            WaitForServiceState("STOPPED", 4000);

            // Start ASUSOptimization so it re-reads HKLM ChargingRate into memory (up to 4s)
            RunScCommand("start " + AsusOptimizationServiceName);
            WaitForServiceState("RUNNING", 4000);

            // Give service init ~800ms to finish loading ChargingRate and applying boot checks
            Thread.Sleep(800);

            // Use the latest requested target in case user toggled again while the service restarted
            int finalLimit = ReadLatestTargetLimit(normalized);
            ApplyWmiLimit(null, finalLimit);
        }

        private static int ReadLatestTargetLimit(int fallbackLimit)
        {
            lock (_serviceSyncLock)
            {
                if (AppConfig.IsValidBatteryLimit(_pendingServiceSyncLimit))
                    return _pendingServiceSyncLimit;
            }

            int regRate;
            if (TryReadRegistryChargingRate(out regRate))
                return regRate;

            return fallbackLimit;
        }

        private static void WaitForServiceState(string desiredState, int timeoutMs)
        {
            int waited = 0;
            const int pollStepMs = 150;

            while (waited < timeoutMs)
            {
                string output = RunScCommand("query " + AsusOptimizationServiceName);
                if (!string.IsNullOrEmpty(output) &&
                    output.IndexOf(desiredState, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return;
                }

                Thread.Sleep(pollStepMs);
                waited += pollStepMs;
            }
        }

        private static string RunScCommand(string arguments)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "sc.exe";
                psi.Arguments = arguments;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                        return string.Empty;

                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(5000);
                    return output;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool ApplyWmiLimit(AsusWmiController wmi, int normalizedLimit)
        {
            if (wmi != null)
            {
                return wmi.TrySetBatteryCareLimit(normalizedLimit);
            }

            using (AsusWmiController tempWmi = new AsusWmiController())
            {
                return tempWmi.TrySetBatteryCareLimit(normalizedLimit);
            }
        }

        public static bool TryReadRegistryChargingRate(out int limitPercent)
        {
            limitPercent = 100;
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(AsusHotkeyRegSubKey, false))
                {
                    if (key == null)
                        return false;

                    object raw = key.GetValue(ChargingRateValueName);
                    if (raw == null)
                        return false;

                    int val = Convert.ToInt32(raw);
                    if (AppConfig.IsValidBatteryLimit(val))
                    {
                        limitPercent = val;
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool TryWriteRegistryChargingRate(int limitPercent)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(limitPercent);
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.CreateSubKey(AsusHotkeyRegSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree))
                {
                    if (key == null)
                        return false;

                    key.SetValue(ChargingRateValueName, normalized, RegistryValueKind.DWord);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool TryReadCustomizationIni(out int limitPercent)
        {
            limitPercent = 100;
            try
            {
                if (!File.Exists(AsusCustomizationIniPath))
                    return false;

                int val = (int)GetPrivateProfileInt(CustomizationSection, "value", -1, AsusCustomizationIniPath);
                if (AppConfig.IsValidBatteryLimit(val))
                {
                    limitPercent = val;
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool TryWriteCustomizationIni(int limitPercent)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(limitPercent);
            try
            {
                string dir = Path.GetDirectoryName(AsusCustomizationIniPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // Ensure file exists as clean ASCII/ANSI (no UTF-8 BOM) matching AsusOptimization.exe expectations
                if (!File.Exists(AsusCustomizationIniPath))
                {
                    string seed =
                        "[Main]\r\nlegal=1\r\n" +
                        "[BatteryHealthCharging]\r\nversion=3\r\nvalue=" + normalized + "\r\n";
                    File.WriteAllText(AsusCustomizationIniPath, seed, Encoding.ASCII);
                    return true;
                }

                bool ok1 = WritePrivateProfileString(CustomizationSection, "version", "3", AsusCustomizationIniPath);
                bool ok2 = WritePrivateProfileString(CustomizationSection, "value", normalized.ToString(), AsusCustomizationIniPath);
                // Flush Win32 INI cache to disk immediately
                WritePrivateProfileString(null, null, null, AsusCustomizationIniPath);
                return ok1 && ok2;
            }
            catch
            {
                return false;
            }
        }
    }
}
