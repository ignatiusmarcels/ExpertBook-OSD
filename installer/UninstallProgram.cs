using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ASUS ExpertBook OSD Uninstaller")]
[assembly: AssemblyDescription("ASUS ExpertBook OSD Uninstaller")]
[assembly: AssemblyCompany("Custom System Utility")]
[assembly: AssemblyProduct("ASUS ExpertBook OSD")]
[assembly: AssemblyVersion("1.4.0.0")]
[assembly: AssemblyFileVersion("1.4.0.0")]

namespace ExpertBookOSD.Uninstaller
{
    internal static class UninstallProgram
    {
        private const string InstallDir = @"C:\Program Files\ExpertBook OSD";
        private const string SharedConfigDir = @"C:\ProgramData\ExpertBookOSD";
        private const string StartMenuLnk = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\ExpertBook OSD.lnk";
        private const string UninstallRegSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ExpertBookOSD";
        private const string LogonTaskName = "ExpertBookThermalOSD";
        private const string BootTaskName = "ExpertBookBatteryBoot";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiFlag);

        [STAThread]
        private static int Main(string[] args)
        {
            try { SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool silent = false;
            bool fromTemp = false;

            if (args != null)
            {
                foreach (string raw in args)
                {
                    string a = (raw ?? string.Empty).Trim();
                    if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/quiet", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/qn", StringComparison.OrdinalIgnoreCase))
                    {
                        silent = true;
                    }
                    else if (string.Equals(a, "--from-temp", StringComparison.OrdinalIgnoreCase))
                    {
                        fromTemp = true;
                    }
                }
            }

            string currentExe = Application.ExecutablePath;
            bool runningInsideInstallDir = currentExe.StartsWith(InstallDir, StringComparison.OrdinalIgnoreCase);

            // Ask user confirmation before spawning temp worker when invoked interactively
            if (!silent && !fromTemp)
            {
                DialogResult ans = MessageBox.Show(
                    "Uninstall ASUS ExpertBook OSD and remove its startup tasks, Start Menu shortcut, and configuration?",
                    "ASUS ExpertBook OSD Uninstall",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (ans != DialogResult.Yes)
                    return 0;
            }

            // Relocate to %TEMP% if launched from C:\Program Files\ExpertBook OSD so the folder can be deleted cleanly
            if (runningInsideInstallDir && !fromTemp)
            {
                try
                {
                    string tempCopy = Path.Combine(
                        Path.GetTempPath(),
                        "ExpertBookOSD_Uninstall_" + Guid.NewGuid().ToString("N") + ".exe");
                    File.Copy(currentExe, tempCopy, true);

                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = tempCopy;
                    psi.Arguments = "--from-temp" + (silent ? " --silent" : string.Empty);
                    psi.WorkingDirectory = Path.GetTempPath();
                    psi.UseShellExecute = false;
                    Process.Start(psi);
                    return 0;
                }
                catch
                {
                    // Fall through and remove as much as possible directly
                }
            }

            if (fromTemp)
            {
                Thread.Sleep(350);
            }

            // 1. End scheduled tasks & terminate running ExpertBookOSD processes across all sessions
            RunHidden("schtasks.exe", "/End /TN \"" + LogonTaskName + "\"");
            RunHidden("schtasks.exe", "/End /TN \"" + BootTaskName + "\"");
            Thread.Sleep(250);

            try
            {
                foreach (Process p in Process.GetProcessesByName("ExpertBookOSD"))
                {
                    using (p)
                    {
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                    }
                }
            }
            catch { }

            // 2. Remove Scheduled Tasks
            RunHidden("schtasks.exe", "/Delete /TN \"" + LogonTaskName + "\" /F");
            RunHidden("schtasks.exe", "/Delete /TN \"" + BootTaskName + "\" /F");

            // 3. Remove Start Menu Shortcut
            try
            {
                if (File.Exists(StartMenuLnk))
                    File.Delete(StartMenuLnk);
            }
            catch { }

            // 4. Remove Windows Settings -> Installed Apps registry entry (64-bit HKLM)
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    hklm.DeleteSubKeyTree(UninstallRegSubKey, false);
                }
            }
            catch { }

            // 5. Remove C:\ProgramData\ExpertBookOSD
            DeleteDirectoryWithRetry(SharedConfigDir, 5, 150);

            // 6. Remove C:\Program Files\ExpertBook OSD
            if (!DeleteDirectoryWithRetry(InstallDir, 8, 200))
            {
                // Fallback delayed cleanup if running in-place
                ScheduleDelayedDeleteFolder(InstallDir);
            }

            if (!silent)
            {
                MessageBox.Show(
                    "ASUS ExpertBook OSD has been completely uninstalled.",
                    "ASUS ExpertBook OSD Uninstall",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            // 7. Self-delete temporary uninstaller binary in %TEMP%
            if (fromTemp)
            {
                ScheduleDelayedDeleteFile(currentExe);
            }

            return 0;
        }

        private static bool DeleteDirectoryWithRetry(string path, int attempts, int delayMs)
        {
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (!Directory.Exists(path))
                        return true;

                    Directory.Delete(path, true);
                    if (!Directory.Exists(path))
                        return true;
                }
                catch
                {
                    Thread.Sleep(delayMs);
                }
            }
            return !Directory.Exists(path);
        }

        private static void ScheduleDelayedDeleteFile(string filePath)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c ping 127.0.0.1 -n 2 >nul & del /f /q \"" + filePath + "\"";
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
            }
            catch { }
        }

        private static void ScheduleDelayedDeleteFolder(string dirPath)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q \"" + dirPath + "\"";
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
            }
            catch { }
        }

        private static void RunHidden(string fileName, string arguments)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                        p.WaitForExit(8000);
                }
            }
            catch { }
        }
    }
}
