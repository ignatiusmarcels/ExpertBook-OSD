using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

namespace ExpertBookOSD
{
    /// <summary>
    /// Manages system-wide Windows Task Scheduler integration:
    ///   1. ExpertBookBatteryBoot (NT AUTHORITY\SYSTEM, At system startup + Power-Resume event):
    ///      Enforces Battery Care 80%/100% in EC &amp; ASUSOptimization settings BEFORE any user logs in
    ///      (at the Windows lock screen) and across all user accounts (including Standard users).
    ///   2. ExpertBookThermalOSD (All Interactive Administrators S-1-5-32-544, At log on of ANY user,
    ///      HighestAvailable privileges, Parallel sessions for Fast User Switching):
    ///      Launches the silent background tray + Fn+F OSD utility across every user account without UAC.
    /// </summary>
    public static class StartupManager
    {
        public const string TaskName = "ExpertBookThermalOSD";
        public const string BootTaskName = "ExpertBookBatteryBoot";
        public const string InstalledDirectory = @"C:\Program Files\ExpertBook OSD";
        public const string InstalledExePath = @"C:\Program Files\ExpertBook OSD\ExpertBookOSD.exe";
        public const string StartMenuShortcutPath = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\ExpertBook OSD.lnk";

        public static bool IsRunningAsAdmin()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool IsStartupTaskRegistered()
        {
            return IsSingleTaskRegistered(TaskName) && IsSingleTaskRegistered(BootTaskName);
        }

        public static bool IsLogonTaskRegistered()
        {
            return IsSingleTaskRegistered(TaskName);
        }

        private static bool IsSingleTaskRegistered(string name)
        {
            int exitCode;
            string output;
            if (!RunProcess("schtasks.exe", "/Query /TN \"" + name + "\"", out exitCode, out output))
                return false;

            return exitCode == 0;
        }

        /// <summary>
        /// Triggers the existing HighestAvailable scheduled task on demand so ExpertBookOSD
        /// starts with Administrator privileges silently without a UAC prompt.
        /// </summary>
        public static bool TryRunScheduledTaskSilent()
        {
            if (!IsLogonTaskRegistered())
                return false;

            int exitCode;
            string output;
            if (!RunProcess("schtasks.exe", "/Run /TN \"" + TaskName + "\"", out exitCode, out output))
                return false;

            return exitCode == 0;
        }

        public static bool RegisterStartupTask(string exePath, out string errorMessage)
        {
            errorMessage = null;

            if (string.IsNullOrEmpty(exePath))
            {
                exePath = File.Exists(InstalledExePath) ? InstalledExePath : Application.ExecutablePath;
            }

            if (!IsRunningAsAdmin())
            {
                return RunElevatedSelf("--install-startup", out errorMessage);
            }

            string workDir = Path.GetDirectoryName(exePath) ?? AppDomain.CurrentDomain.BaseDirectory;

            // 1. Register all-users interactive logon task (Tray + OSD across all accounts & Fast User Switching)
            string logonXml = BuildAllUsersLogonTaskXml(exePath, workDir);
            if (!CreateTaskFromXml(TaskName, logonXml, out errorMessage))
                return false;

            // 2. Register NT AUTHORITY\SYSTEM boot + wake task (Lock screen / pre-login EC enforcement)
            string bootXml = BuildSystemBootTaskXml(exePath, workDir);
            if (!CreateTaskFromXml(BootTaskName, bootXml, out errorMessage))
                return false;

            return true;
        }

        public static bool UnregisterStartupTask(out string errorMessage)
        {
            errorMessage = null;

            bool hasLogon = IsSingleTaskRegistered(TaskName);
            bool hasBoot = IsSingleTaskRegistered(BootTaskName);
            if (!hasLogon && !hasBoot)
                return true;

            if (!IsRunningAsAdmin())
            {
                return RunElevatedSelf("--uninstall-startup", out errorMessage);
            }

            int code;
            string output;

            if (hasLogon)
            {
                if (!RunProcess("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F", out code, out output) || code != 0)
                {
                    errorMessage = string.IsNullOrWhiteSpace(output)
                        ? "Failed deleting " + TaskName + " (code " + code + ")"
                        : output.Trim();
                    return false;
                }
            }

            if (hasBoot)
            {
                if (!RunProcess("schtasks.exe", "/Delete /TN \"" + BootTaskName + "\" /F", out code, out output) || code != 0)
                {
                    errorMessage = string.IsNullOrWhiteSpace(output)
                        ? "Failed deleting " + BootTaskName + " (code " + code + ")"
                        : output.Trim();
                    return false;
                }
            }

            return true;
        }

        private static bool CreateTaskFromXml(string taskName, string xmlContent, out string errorMessage)
        {
            errorMessage = null;
            string tempXml = Path.Combine(Path.GetTempPath(), taskName + "_" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                // schtasks /XML expects UTF-16 LE with BOM
                File.WriteAllText(tempXml, xmlContent, Encoding.Unicode);

                int code;
                string output;
                string args = "/Create /TN \"" + taskName + "\" /XML \"" + tempXml + "\" /F";
                if (!RunProcess("schtasks.exe", args, out code, out output) || code != 0)
                {
                    errorMessage = string.IsNullOrWhiteSpace(output)
                        ? "schtasks.exe (" + taskName + ") exited with code " + code
                        : output.Trim();
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
            }
        }

        private static bool RunElevatedSelf(string argument, out string errorMessage)
        {
            errorMessage = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Application.ExecutablePath;
                psi.Arguments = argument;
                psi.UseShellExecute = true;
                psi.Verb = "runas";

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        errorMessage = "Elevation request was not started.";
                        return false;
                    }
                    proc.WaitForExit(15000);
                    if (proc.ExitCode != 0)
                    {
                        errorMessage = "Elevated task command exited with code " + proc.ExitCode + ".";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        private static string BuildAllUsersLogonTaskXml(string exePath, string workingDir)
        {
            string escExe = SecurityElement.Escape(exePath);
            string escDir = SecurityElement.Escape(workingDir);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo>");
            sb.AppendLine("    <Description>ASUS ExpertBook B1402CBA Thermal Mode &amp; Battery Care System Tray + OSD Utility (All Users)</Description>");
            sb.AppendLine("  </RegistrationInfo>");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <LogonTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("    </LogonTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            // S-1-5-32-544 = BUILTIN\Administrators: launches interactively with HighestAvailable token
            // for every Administrator user account on the machine (e.g. Owner, Other, etc.) with zero UAC.
            sb.AppendLine("      <GroupId>S-1-5-32-544</GroupId>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            // Parallel allows separate tray instances per logged-in user session during Fast User Switching;
            // per-session Local\ mutex inside ExpertBookOSD prevents duplicates within the same session.
            sb.AppendLine("    <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <IdleSettings>");
            sb.AppendLine("      <StopOnIdleEnd>false</StopOnIdleEnd>");
            sb.AppendLine("      <RestartOnIdle>false</RestartOnIdle>");
            sb.AppendLine("    </IdleSettings>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>5</Priority>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendLine("      <Command>\"" + escExe + "\"</Command>");
            sb.AppendLine("      <Arguments>--silent</Arguments>");
            sb.AppendLine("      <WorkingDirectory>" + escDir + "</WorkingDirectory>");
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        private static string BuildSystemBootTaskXml(string exePath, string workingDir)
        {
            string escExe = SecurityElement.Escape(exePath);
            string escDir = SecurityElement.Escape(workingDir);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
            sb.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
            sb.AppendLine("  <RegistrationInfo>");
            sb.AppendLine("    <Description>ASUS ExpertBook B1402CBA Pre-Login Boot &amp; Wake Battery Care Enforcer (SYSTEM)</Description>");
            sb.AppendLine("  </RegistrationInfo>");
            sb.AppendLine("  <Triggers>");
            sb.AppendLine("    <BootTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("    </BootTrigger>");
            sb.AppendLine("    <EventTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("      <Subscription>&lt;QueryList&gt;&lt;Query Id=\"0\" Path=\"System\"&gt;&lt;Select Path=\"System\"&gt;*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>");
            sb.AppendLine("    </EventTrigger>");
            sb.AppendLine("    <EventTrigger>");
            sb.AppendLine("      <Enabled>true</Enabled>");
            sb.AppendLine("      <Subscription>&lt;QueryList&gt;&lt;Query Id=\"0\" Path=\"System\"&gt;&lt;Select Path=\"System\"&gt;*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=507]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>");
            sb.AppendLine("    </EventTrigger>");
            sb.AppendLine("  </Triggers>");
            sb.AppendLine("  <Principals>");
            sb.AppendLine("    <Principal id=\"Author\">");
            // S-1-5-18 = NT AUTHORITY\SYSTEM: runs at Windows startup before user login (at lock screen)
            sb.AppendLine("      <UserId>S-1-5-18</UserId>");
            sb.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
            sb.AppendLine("    </Principal>");
            sb.AppendLine("  </Principals>");
            sb.AppendLine("  <Settings>");
            sb.AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>");
            sb.AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
            sb.AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
            sb.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
            sb.AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>");
            sb.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
            sb.AppendLine("    <IdleSettings>");
            sb.AppendLine("      <StopOnIdleEnd>false</StopOnIdleEnd>");
            sb.AppendLine("      <RestartOnIdle>false</RestartOnIdle>");
            sb.AppendLine("    </IdleSettings>");
            sb.AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>");
            sb.AppendLine("    <Enabled>true</Enabled>");
            sb.AppendLine("    <Hidden>false</Hidden>");
            sb.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
            sb.AppendLine("    <WakeToRun>false</WakeToRun>");
            sb.AppendLine("    <ExecutionTimeLimit>PT1M</ExecutionTimeLimit>");
            sb.AppendLine("    <Priority>5</Priority>");
            sb.AppendLine("  </Settings>");
            sb.AppendLine("  <Actions Context=\"Author\">");
            sb.AppendLine("    <Exec>");
            sb.AppendLine("      <Command>\"" + escExe + "\"</Command>");
            sb.AppendLine("      <Arguments>--apply-boot</Arguments>");
            sb.AppendLine("      <WorkingDirectory>" + escDir + "</WorkingDirectory>");
            sb.AppendLine("    </Exec>");
            sb.AppendLine("  </Actions>");
            sb.AppendLine("</Task>");
            return sb.ToString();
        }

        private static bool RunProcess(string fileName, string arguments, out int exitCode, out string output)
        {
            exitCode = -1;
            output = string.Empty;

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                        return false;

                    string stdOut = proc.StandardOutput.ReadToEnd();
                    string stdErr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(10000);
                    exitCode = proc.ExitCode;
                    output = (stdOut + "\n" + stdErr).Trim();
                    return true;
                }
            }
            catch (Exception ex)
            {
                output = ex.Message;
                return false;
            }
        }
    }
}
