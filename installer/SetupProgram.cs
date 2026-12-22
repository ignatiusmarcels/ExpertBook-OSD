using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ASUS ExpertBook OSD Setup")]
[assembly: AssemblyDescription("ASUS ExpertBook OSD Native x64 Installer")]
[assembly: AssemblyCompany("Custom System Utility")]
[assembly: AssemblyProduct("ASUS ExpertBook OSD")]
[assembly: AssemblyVersion("1.4.1.0")]
[assembly: AssemblyFileVersion("1.4.1.0")]

namespace ExpertBookOSD.Setup
{
    internal static class SetupInstaller
    {
        public const string DisplayVersion = "1.4.1";
        public const string InstallDir = @"C:\Program Files\ExpertBook OSD";
        public const string InstalledExePath = @"C:\Program Files\ExpertBook OSD\ExpertBookOSD.exe";
        public const string InstalledUninstallerPath = @"C:\Program Files\ExpertBook OSD\Uninstall.exe";
        public const string SharedConfigDir = @"C:\ProgramData\ExpertBookOSD";
        public const string SharedConfigPath = @"C:\ProgramData\ExpertBookOSD\ExpertBookOSD.ini";
        public const string StartMenuShortcutPath = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\ExpertBook OSD.lnk";
        public const string UninstallRegSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ExpertBookOSD";
        public const string LogonTaskName = "ExpertBookThermalOSD";
        public const string BootTaskName = "ExpertBookBatteryBoot";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiFlag);

        [STAThread]
        private static int Main(string[] args)
        {
            try { SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool silent = false;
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
                }
            }

            if (silent)
            {
                string err;
                if (!PerformInstall(true, out err))
                {
                    Console.Error.WriteLine("Install failed: " + err);
                    return 1;
                }
                return 0;
            }

            using (SetupDialog dlg = new SetupDialog())
            {
                Application.Run(dlg);
                return dlg.ExitCode;
            }
        }

        public static bool PerformInstall(bool silent, out string errorMessage)
        {
            errorMessage = null;
            try
            {
                // 1. Stop any running scheduled tasks or processes (including old C:\expertbook-osd instance)
                RunHidden("schtasks.exe", "/End /TN \"" + LogonTaskName + "\"");
                RunHidden("schtasks.exe", "/End /TN \"" + BootTaskName + "\"");
                Thread.Sleep(300);

                foreach (Process p in Process.GetProcessesByName("ExpertBookOSD"))
                {
                    using (p)
                    {
                        try { p.Kill(); p.WaitForExit(3000); } catch { }
                    }
                }

                // 2. Create C:\ProgramData\ExpertBookOSD with BUILTIN\Users Modify permissions & migrate legacy INI
                EnsureProgramDataWithUsersModify();
                MigrateLegacyIniIfNeeded();

                // 3. Create C:\Program Files\ExpertBook OSD and extract embedded ExpertBookOSD.exe & Uninstall.exe
                if (!Directory.Exists(InstallDir))
                {
                    Directory.CreateDirectory(InstallDir);
                }

                ExtractEmbeddedResource("ExpertBookOSD.exe", InstalledExePath);
                ExtractEmbeddedResource("Uninstall.exe", InstalledUninstallerPath);

                // 4. Create All-Users Start Menu shortcut: C:\ProgramData\Microsoft\Windows\Start Menu\Programs\ExpertBook OSD.lnk
                CreateStartMenuShortcut();

                // 5. Register SYSTEM boot/wake task & All-Users Administrator logon task pointing to Program Files
                int taskExit = RunHiddenWithExitCode(InstalledExePath, "--install-startup", InstallDir);
                if (taskExit != 0)
                {
                    errorMessage = "Failed registering Windows Task Scheduler tasks (exit code " + taskExit + ").";
                    return false;
                }

                // 6. Register Windows Settings -> Apps -> Installed apps entry under 64-bit HKLM
                RegisterInstalledAppMetadata();

                // 7. Start the newly installed background tray + OSD instance via Task Scheduler
                RunHidden("schtasks.exe", "/Run /TN \"" + LogonTaskName + "\"");

                if (!silent)
                {
                    // Flash the OSD square once so user gets instant visual confirmation
                    Thread.Sleep(600);
                    try
                    {
                        ProcessStartInfo showPsi = new ProcessStartInfo();
                        showPsi.FileName = InstalledExePath;
                        showPsi.Arguments = "--show-osd";
                        showPsi.WorkingDirectory = InstallDir;
                        showPsi.UseShellExecute = false;
                        Process.Start(showPsi);
                    }
                    catch { }
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        private static void EnsureProgramDataWithUsersModify()
        {
            if (!Directory.Exists(SharedConfigDir))
            {
                Directory.CreateDirectory(SharedConfigDir);
            }

            DirectoryInfo di = new DirectoryInfo(SharedConfigDir);
            DirectorySecurity security = di.GetAccessControl();

            SecurityIdentifier usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            FileSystemAccessRule usersModify = new FileSystemAccessRule(
                usersSid,
                FileSystemRights.Modify | FileSystemRights.Synchronize,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow);

            bool modified;
            security.ModifyAccessRule(AccessControlModification.Add, usersModify, out modified);
            di.SetAccessControl(security);
        }

        private static void MigrateLegacyIniIfNeeded()
        {
            if (File.Exists(SharedConfigPath))
                return;

            string setupDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(setupDir, "ExpertBookOSD.ini"),
                @"C:\expertbook-osd\ExpertBookOSD.ini"
            };

            foreach (string candidate in candidates)
            {
                try
                {
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                    {
                        File.Copy(candidate, SharedConfigPath, false);
                        return;
                    }
                }
                catch { }
            }
        }

        private static void ExtractEmbeddedResource(string resourceName, string destinationPath)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("Missing embedded installer payload: " + resourceName);

                using (FileStream fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.CopyTo(fs);
                }
            }
        }

        private static void CreateStartMenuShortcut()
        {
            string shortcutDir = Path.GetDirectoryName(StartMenuShortcutPath);
            if (!string.IsNullOrEmpty(shortcutDir) && !Directory.Exists(shortcutDir))
            {
                Directory.CreateDirectory(shortcutDir);
            }

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return;

            object shell = Activator.CreateInstance(shellType);
            try
            {
                object shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { StartMenuShortcutPath });

                if (shortcut == null)
                    return;

                try
                {
                    Type scType = shortcut.GetType();
                    scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { InstalledExePath });
                    scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "--show-osd" });
                    scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { InstallDir });
                    scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { InstalledExePath + ",0" });
                    scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "ASUS ExpertBook OSD — Thermal Mode, Battery Care & Hardware Indicators" });
                    scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                }
                finally
                {
                    if (Marshal.IsComObject(shortcut))
                        Marshal.ReleaseComObject(shortcut);
                }
            }
            finally
            {
                if (Marshal.IsComObject(shell))
                    Marshal.ReleaseComObject(shell);
            }
        }

        private static void RegisterInstalledAppMetadata()
        {
            long totalBytes = 0;
            if (File.Exists(InstalledExePath))
                totalBytes += new FileInfo(InstalledExePath).Length;
            if (File.Exists(InstalledUninstallerPath))
                totalBytes += new FileInfo(InstalledUninstallerPath).Length;

            int estimatedSizeKb = Math.Max(64, (int)Math.Ceiling(totalBytes / 1024.0));

            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.CreateSubKey(UninstallRegSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree))
            {
                if (key == null)
                    throw new InvalidOperationException("Unable to open HKLM Uninstall registry key.");

                key.SetValue("DisplayName", "ASUS ExpertBook OSD", RegistryValueKind.String);
                key.SetValue("DisplayIcon", InstalledExePath + ",0", RegistryValueKind.String);
                key.SetValue("Publisher", "Custom System Utility", RegistryValueKind.String);
                key.SetValue("DisplayVersion", DisplayVersion, RegistryValueKind.String);
                key.SetValue("InstallLocation", InstallDir, RegistryValueKind.String);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
                key.SetValue("UninstallString", "\"" + InstalledUninstallerPath + "\"", RegistryValueKind.String);
                key.SetValue("QuietUninstallString", "\"" + InstalledUninstallerPath + "\" --silent", RegistryValueKind.String);
                key.SetValue("EstimatedSize", estimatedSizeKb, RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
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
                        p.WaitForExit(10000);
                }
            }
            catch { }
        }

        private static int RunHiddenWithExitCode(string fileName, string arguments, string workingDir)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = arguments;
            psi.WorkingDirectory = workingDir;
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            using (Process p = Process.Start(psi))
            {
                if (p == null)
                    return -1;
                p.WaitForExit(15000);
                return p.ExitCode;
            }
        }
    }

    /// <summary>
    /// Minimalist Windows 11 dark-themed interactive installer dialog when double-clicked.
    /// </summary>
    internal sealed class SetupDialog : Form
    {
        public int ExitCode { get; private set; }

        private readonly Button _installBtn;
        private readonly Button _cancelBtn;
        private readonly Label _statusLbl;

        public SetupDialog()
        {
            ExitCode = 0;
            Text = "ASUS ExpertBook OSD Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(255, 26, 27, 32);
            ForeColor = Color.FromArgb(255, 244, 245, 248);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            ClientSize = new Size(470, 255);

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            Label titleLbl = new Label();
            titleLbl.Text = "ASUS ExpertBook OSD  v" + SetupInstaller.DisplayVersion;
            titleLbl.Font = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            titleLbl.ForeColor = Color.FromArgb(255, 250, 251, 255);
            titleLbl.AutoSize = true;
            titleLbl.Location = new Point(22, 18);

            Label descLbl = new Label();
            descLbl.Text =
                "Native background tray & translucent hardware OSD for ASUS ExpertBook B1402CBA.\r\n\r\n" +
                "\u2022  Program folder :  " + SetupInstaller.InstallDir + "\r\n" +
                "\u2022  Shared config   :  " + SetupInstaller.SharedConfigPath + "\r\n" +
                "\u2022  Integration       :  Start Menu + Pre-Login Boot & All-Users Startup Tasks\r\n" +
                "\u2022  Uninstaller       :  Windows Settings \u2192 Apps \u2192 Installed apps";
            descLbl.ForeColor = Color.FromArgb(255, 200, 206, 220);
            descLbl.Location = new Point(24, 56);
            descLbl.Size = new Size(426, 128);

            _statusLbl = new Label();
            _statusLbl.Text = "Ready to install.";
            _statusLbl.ForeColor = Color.FromArgb(255, 130, 208, 255);
            _statusLbl.Location = new Point(24, 210);
            _statusLbl.Size = new Size(240, 24);

            _installBtn = new Button();
            _installBtn.Text = "Install";
            _installBtn.FlatStyle = FlatStyle.Flat;
            _installBtn.BackColor = Color.FromArgb(255, 56, 146, 224);
            _installBtn.ForeColor = Color.White;
            _installBtn.FlatAppearance.BorderSize = 0;
            _installBtn.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _installBtn.Size = new Size(98, 32);
            _installBtn.Location = new Point(244, 203);
            _installBtn.Click += OnInstallClick;

            _cancelBtn = new Button();
            _cancelBtn.Text = "Cancel";
            _cancelBtn.FlatStyle = FlatStyle.Flat;
            _cancelBtn.BackColor = Color.FromArgb(255, 46, 48, 56);
            _cancelBtn.ForeColor = Color.FromArgb(255, 232, 235, 242);
            _cancelBtn.FlatAppearance.BorderColor = Color.FromArgb(255, 72, 75, 86);
            _cancelBtn.Size = new Size(98, 32);
            _cancelBtn.Location = new Point(350, 203);
            _cancelBtn.Click += (s, e) => { ExitCode = 0; Close(); };

            Controls.Add(titleLbl);
            Controls.Add(descLbl);
            Controls.Add(_statusLbl);
            Controls.Add(_installBtn);
            Controls.Add(_cancelBtn);

            AcceptButton = _installBtn;
            CancelButton = _cancelBtn;
        }

        private void OnInstallClick(object sender, EventArgs e)
        {
            _installBtn.Enabled = false;
            _cancelBtn.Enabled = false;
            _statusLbl.Text = "Installing ASUS ExpertBook OSD...";
            Refresh();

            string err;
            if (SetupInstaller.PerformInstall(false, out err))
            {
                _statusLbl.ForeColor = Color.FromArgb(255, 92, 218, 144);
                _statusLbl.Text = "Installed & running in system tray!";
                MessageBox.Show(
                    "ASUS ExpertBook OSD has been installed to:\r\n" +
                    SetupInstaller.InstallDir + "\r\n\r\n" +
                    "It is now running in your Windows system tray and registered in Settings -> Apps -> Installed apps.",
                    "ASUS ExpertBook OSD Setup",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                ExitCode = 0;
                Close();
            }
            else
            {
                _statusLbl.ForeColor = Color.FromArgb(255, 255, 120, 120);
                _statusLbl.Text = "Installation failed.";
                MessageBox.Show(
                    "Installation failed:\r\n" + err,
                    "ASUS ExpertBook OSD Setup",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                _installBtn.Enabled = true;
                _cancelBtn.Enabled = true;
                ExitCode = 1;
            }
        }
    }
}
