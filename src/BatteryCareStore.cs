using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    ///   4. Local fallback ExpertBookOSD.ini -> BatteryCareLimit=80|100
    /// </summary>
    public static class BatteryCareStore
    {
        public const string AsusHotkeyRegSubKey =
            @"SOFTWARE\ASUS\ASUS System Control Interface\AsusOptimization\ASUS Keyboard Hotkeys";
        public const string ChargingRateValueName = "ChargingRate";

        public static readonly string AsusCustomizationIniPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"ASUS\ASUS System Control Interface\AsusOptimization\Customization.ini");

        private const string CustomizationSection = "BatteryHealthCharging";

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
        /// Atomically writes the target Battery Care threshold (80 or 100) to:
        ///   1. HKLM\...\ASUS Keyboard Hotkeys\ChargingRate (REG_DWORD)
        ///   2. C:\ProgramData\...\Customization.ini ([BatteryHealthCharging] version=3, value=80|100)
        ///   3. ASUS ACPI WMI EC register DEVS(0x00120057, 80|100)
        ///   4. Local ExpertBookOSD.ini mirror
        /// </summary>
        public static bool ApplySystemWide(AsusWmiController wmi, AppConfig config, int limitPercent)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(limitPercent);

            // 1. Update HKLM ChargingRate first so ASUSOptimization service immediately sees the target rate
            bool regOk = TryWriteRegistryChargingRate(normalized);

            // 2. Update ProgramData Customization.ini before & after WMI DEVS so driver callbacks stay in sync
            TryWriteCustomizationIni(normalized);

            // 3. Apply directly to EC hardware via WMI DEVS(0x00120057, 80|100)
            bool wmiOk = false;
            if (wmi != null)
            {
                wmiOk = wmi.TrySetBatteryCareLimit(normalized);
            }
            else
            {
                using (AsusWmiController tempWmi = new AsusWmiController())
                {
                    wmiOk = tempWmi.TrySetBatteryCareLimit(normalized);
                }
            }

            // 4. Re-affirm Customization.ini & HKLM after DEVS in case ASUS driver hook touched either
            TryWriteCustomizationIni(normalized);
            if (!regOk)
            {
                TryWriteRegistryChargingRate(normalized);
            }

            // 5. Mirror into local ExpertBookOSD.ini
            if (config != null)
            {
                config.BatteryCareLimit = normalized;
                config.BatteryCareConfigured = true;
                config.Save();
            }

            return wmiOk;
        }

        /// <summary>
        /// Ensures HKLM ChargingRate, Customization.ini, ExpertBookOSD.ini, and EC 0x00120057
        /// are all aligned to the current authoritative system-wide setting without changing the user's choice.
        /// </summary>
        public static int SyncAndEnforceOnStartup(AsusWmiController wmi, AppConfig config)
        {
            int activeLimit = ReadSystemLimit(config);

            TryWriteRegistryChargingRate(activeLimit);
            TryWriteCustomizationIni(activeLimit);

            if (wmi != null)
            {
                wmi.TrySetBatteryCareLimit(activeLimit);
            }
            else
            {
                using (AsusWmiController tempWmi = new AsusWmiController())
                {
                    tempWmi.TrySetBatteryCareLimit(activeLimit);
                }
            }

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
