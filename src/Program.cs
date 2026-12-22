using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("ASUS ExpertBook OSD")]
[assembly: AssemblyDescription("ASUS ExpertBook OSD")]
[assembly: AssemblyCompany("Custom System Utility")]
[assembly: AssemblyProduct("ASUS ExpertBook OSD")]
[assembly: AssemblyVersion("1.4.2.0")]
[assembly: AssemblyFileVersion("1.4.2.0")]

namespace ExpertBookOSD
{
    internal static class Program
    {
        private const string MutexName = @"Local\ExpertBook_B1402CBA_ThermalOSD_Mutex";
        private const string ShowOsdEventName = @"Local\ExpertBook_B1402CBA_ThermalOSD_ShowEvent";
        private const string ShowBatteryOsdEventName = @"Local\ExpertBook_B1402CBA_BatteryOSD_ShowEvent";

        private static TrayApplicationContext _activeContext;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiFlag);

        [DllImport("shcore.dll")]
        private static extern int SetProcessDpiAwareness(int value);

        [STAThread]
        private static int Main(string[] args)
        {
            EnableHighDpi();

            bool silent = false;
            bool noElevate = false;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = (args[i] ?? string.Empty).Trim();

                    if (string.Equals(arg, "--generate-icon", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        IconRenderer.WriteIcoFile(args[i + 1]);
                        return 0;
                    }

                    if (string.Equals(arg, "--apply-boot", StringComparison.OrdinalIgnoreCase))
                    {
                        // Executed by NT AUTHORITY\SYSTEM at Windows boot (before login / at lock screen),
                        // S4 Hibernate resume, and Modern Standby exit to enforce Battery Care (80% / 100%).
                        AppConfig bootCfg = AppConfig.Load();
                        int activeLimit = BatteryCareStore.SyncAndEnforceOnStartup(null, bootCfg);
                        if (bootCfg.RememberLastMode)
                        {
                            using (AsusWmiController ctrl = new AsusWmiController())
                            {
                                ctrl.TrySetMode(bootCfg.LastMode, false);
                            }
                        }

                        // Second delayed pass beats slow post-boot/post-S4 EC init or ASUSOptimization resume race
                        if (activeLimit == 80)
                        {
                            Thread.Sleep(6000);
                            BatteryCareStore.EnforceLimitSilent(null, 80);
                        }
                        return 0;
                    }

                    if (string.Equals(arg, "--install-startup", StringComparison.OrdinalIgnoreCase))
                    {
                        string err;
                        string targetExe = System.IO.File.Exists(StartupManager.InstalledExePath)
                            ? StartupManager.InstalledExePath
                            : Application.ExecutablePath;
                        return StartupManager.RegisterStartupTask(targetExe, out err) ? 0 : 1;
                    }

                    if (string.Equals(arg, "--uninstall-startup", StringComparison.OrdinalIgnoreCase))
                    {
                        string err;
                        return StartupManager.UnregisterStartupTask(out err) ? 0 : 1;
                    }

                    if (string.Equals(arg, "--set", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        int targetVal;
                        if (int.TryParse(args[i + 1], out targetVal) && ThermalModeInfo.IsValidValue(targetVal))
                        {
                            using (AsusWmiController ctrl = new AsusWmiController())
                            {
                                bool ok = ctrl.TrySetMode((ThermalMode)targetVal, false);
                                SignalNamedEvent(ShowOsdEventName);
                                return ok ? 0 : 2;
                            }
                        }
                        return 1;
                    }

                    if (string.Equals(arg, "--battery", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        int limitVal;
                        if (int.TryParse(args[i + 1], out limitVal) && AppConfig.IsValidBatteryLimit(limitVal))
                        {
                            AppConfig cfg = AppConfig.Load();
                            bool ok = BatteryCareStore.ApplySystemWide(null, cfg, limitVal, false);
                            if (ok)
                            {
                                SignalNamedEvent(ShowBatteryOsdEventName);
                                BatteryCareStore.SyncAsusOptimizationServiceBlocking(limitVal);
                            }
                            return ok ? 0 : 2;
                        }
                        return 1;
                    }

                    if (string.Equals(arg, "--uninstall", StringComparison.OrdinalIgnoreCase))
                    {
                        string uninstallerPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Uninstall.exe");
                        if (!System.IO.File.Exists(uninstallerPath))
                        {
                            uninstallerPath = System.IO.Path.Combine(StartupManager.InstalledDirectory, "Uninstall.exe");
                        }
                        if (System.IO.File.Exists(uninstallerPath))
                        {
                            ProcessStartInfo uPsi = new ProcessStartInfo();
                            uPsi.FileName = uninstallerPath;
                            uPsi.Arguments = silent ? "--silent" : string.Empty;
                            uPsi.UseShellExecute = true;
                            if (!StartupManager.IsRunningAsAdmin())
                                uPsi.Verb = "runas";
                            Process.Start(uPsi);
                            return 0;
                        }
                        return 1;
                    }

                    if (string.Equals(arg, "--show-osd", StringComparison.OrdinalIgnoreCase))
                    {
                        silent = false;
                    }
                    else if (string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase))
                    {
                        silent = true;
                    }
                    else if (string.Equals(arg, "--no-elevate", StringComparison.OrdinalIgnoreCase))
                    {
                        noElevate = true;
                    }
                }
            }

            // Ensure Administrator privileges so HKLM ChargingRate, ProgramData Customization.ini,
            // DEVS(0x00110019, ...), and DEVS(0x00120057, ...) always succeed silently.
            if (!noElevate && !StartupManager.IsRunningAsAdmin())
            {
                if (StartupManager.TryRunScheduledTaskSilent())
                {
                    bool startedInSession = false;
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        Thread.Sleep(75);
                        if (DoesNamedEventExist(ShowOsdEventName))
                        {
                            startedInSession = true;
                            if (!silent)
                                SignalNamedEvent(ShowOsdEventName);
                            break;
                        }
                    }

                    if (startedInSession)
                        return 0;
                }

                return RelaunchElevated(silent);
            }

            bool createdNew;
            using (Mutex singleInstanceMutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    // Already running in tray: ping the active instance to flash current OSD status
                    SignalNamedEvent(ShowOsdEventName);
                    return 0;
                }

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += OnApplicationThreadException;
                AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (EventWaitHandle showOsdEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowOsdEventName))
                using (EventWaitHandle showBatteryEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowBatteryOsdEventName))
                using (TrayApplicationContext ctx = new TrayApplicationContext(silent))
                {
                    _activeContext = ctx;
                    RegisteredWaitHandle waitThermal = ThreadPool.RegisterWaitForSingleObject(
                        showOsdEvent,
                        (state, timedOut) =>
                        {
                            if (!timedOut)
                            {
                                try { ctx.ShowCurrentOsdThreadSafe(); } catch { }
                            }
                        },
                        null,
                        -1,
                        false);

                    RegisteredWaitHandle waitBattery = ThreadPool.RegisterWaitForSingleObject(
                        showBatteryEvent,
                        (state, timedOut) =>
                        {
                            if (!timedOut)
                            {
                                try { ctx.ReloadBatteryCareAndShowOsdThreadSafe(); } catch { }
                            }
                        },
                        null,
                        -1,
                        false);

                    try
                    {
                        Application.Run(ctx);
                    }
                    finally
                    {
                        _activeContext = null;
                        waitBattery.Unregister(null);
                        waitThermal.Unregister(null);
                    }
                }
            }

            return 0;
        }

        private static void OnApplicationThreadException(object sender, ThreadExceptionEventArgs e)
        {
            // Zero-allocation silent recovery so OOM/DWM/GDI+ errors never pop up a blocking .NET modal dialog
            try
            {
                TrayApplicationContext ctx = _activeContext;
                if (ctx != null)
                {
                    ctx.RecoverFromUiError();
                }
            }
            catch
            {
            }
        }

        private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
            }
            catch
            {
            }
        }

        private static bool DoesNamedEventExist(string eventName)
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(eventName))
                {
                    return ev != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool SignalNamedEvent(string eventName)
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(eventName))
                {
                    ev.Set();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static int RelaunchElevated(bool silent)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Application.ExecutablePath;
                psi.Arguments = (silent ? "--silent " : "") + "--no-elevate";
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                return 0;
            }
            catch
            {
                // User declined UAC prompt
                return 1;
            }
        }

        private static void EnableHighDpi()
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
                if (SetProcessDpiAwarenessContext((IntPtr)(-4)))
                    return;
            }
            catch { }

            try
            {
                // PROCESS_PER_MONITOR_DPI_AWARE = 2
                SetProcessDpiAwareness(2);
            }
            catch { }
        }
    }
}
