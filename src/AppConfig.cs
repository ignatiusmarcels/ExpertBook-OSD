using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace ExpertBookOSD
{
    /// <summary>
    /// Zero-registry, human-readable INI configuration stored in shared system-wide ProgramData:
    ///   C:\ProgramData\ExpertBookOSD\ExpertBookOSD.ini
    /// - Grants BUILTIN\Users Modify permissions when created by Admin/SYSTEM so standard/admin user
    ///   sessions and the SYSTEM boot task (ExpertBookBatteryBoot) share the exact same INI file without
    ///   needing write access inside C:\Program Files\ExpertBook OSD.
    /// - Automatically migrates any existing legacy ExpertBookOSD.ini on first run.
    /// </summary>
    public sealed class AppConfig
    {
        public bool RememberLastMode { get; set; }
        public ThermalMode LastMode { get; set; }
        public bool ShowOsdOnManualSwitch { get; set; }
        public int BatteryCareLimit { get; set; }
        public bool BatteryCareConfigured { get; set; }

        // Individual OSD notification toggles (all enabled by default)
        public bool OsdThermalMode { get; set; }
        public bool OsdBatteryCare { get; set; }
        public bool OsdTouchpad { get; set; }
        public bool OsdKeyboardBacklight { get; set; }
        public bool OsdMicrophone { get; set; }
        public bool OsdFnLock { get; set; }
        public bool OsdCapsLock { get; set; }
        public bool OsdInsertMode { get; set; }
        public bool OsdPowerStatus { get; set; }

        public bool IsBatteryCareEnabled
        {
            get { return BatteryCareLimit == 80; }
        }

        public static string SharedConfigDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "ExpertBookOSD");
            }
        }

        public static string ConfigFilePath
        {
            get
            {
                return Path.Combine(SharedConfigDirectory, "ExpertBookOSD.ini");
            }
        }

        public AppConfig()
        {
            RememberLastMode = false; // Default: preserve current EC state
            LastMode = ThermalMode.Balanced;
            ShowOsdOnManualSwitch = true;
            BatteryCareLimit = 100;   // Default: 100% full capacity on first run
            BatteryCareConfigured = false;

            OsdThermalMode = true;
            OsdBatteryCare = true;
            OsdTouchpad = true;
            OsdKeyboardBacklight = true;
            OsdMicrophone = true;
            OsdFnLock = true;
            OsdCapsLock = true;
            OsdInsertMode = true;
            OsdPowerStatus = true;
        }

        public static int NormalizeBatteryLimit(int value)
        {
            return value == 80 ? 80 : 100;
        }

        public static bool IsValidBatteryLimit(int value)
        {
            return value == 80 || value == 100;
        }

        /// <summary>
        /// Ensures C:\ProgramData\ExpertBookOSD exists and grants BUILTIN\Users Modify access
        /// so all interactive user accounts and NT AUTHORITY\SYSTEM can read/write ExpertBookOSD.ini.
        /// </summary>
        public static void EnsureSharedDirectoryWithUsersModifyAcl()
        {
            string dir = SharedConfigDirectory;
            try
            {
                bool existed = Directory.Exists(dir);
                if (!existed)
                {
                    Directory.CreateDirectory(dir);
                }

                DirectoryInfo di = new DirectoryInfo(dir);
                DirectorySecurity security = di.GetAccessControl();
                SecurityIdentifier usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

                FileSystemAccessRule usersModifyRule = new FileSystemAccessRule(
                    usersSid,
                    FileSystemRights.Modify | FileSystemRights.Synchronize,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow);

                bool modified;
                security.ModifyAccessRule(AccessControlModification.Add, usersModifyRule, out modified);
                if (!existed || modified)
                {
                    di.SetAccessControl(security);
                }
            }
            catch
            {
                // Standard non-elevated users cannot alter directory ACLs if already set by Setup/Admin
            }
        }

        private static void TryMigrateLegacyConfigIfNeeded(string targetPath)
        {
            if (File.Exists(targetPath))
                return;

            string[] legacyCandidates = new string[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ExpertBookOSD.ini"),
                @"C:\expertbook-osd\ExpertBookOSD.ini"
            };

            foreach (string candidate in legacyCandidates)
            {
                try
                {
                    if (!string.IsNullOrEmpty(candidate) &&
                        !string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(candidate))
                    {
                        EnsureSharedDirectoryWithUsersModifyAcl();
                        File.Copy(candidate, targetPath, false);
                        return;
                    }
                }
                catch
                {
                }
            }
        }

        public static AppConfig Load()
        {
            AppConfig cfg = new AppConfig();
            try
            {
                string path = ConfigFilePath;
                TryMigrateLegacyConfigIfNeeded(path);

                if (!File.Exists(path))
                {
                    EnsureSharedDirectoryWithUsersModifyAcl();
                    cfg.BatteryCareLimit = BatteryCareStore.ReadSystemLimit(null);
                    cfg.BatteryCareConfigured = BatteryCareStore.HasSystemWideSetting();
                    cfg.Save();
                    return cfg;
                }

                bool hasOsdKeys = false;
                bool hasPowerStatusKey = false;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                foreach (string rawLine in lines)
                {
                    if (string.IsNullOrWhiteSpace(rawLine))
                        continue;

                    string line = rawLine.Trim();
                    if (line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("["))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (key.StartsWith("Osd", StringComparison.OrdinalIgnoreCase))
                    {
                        hasOsdKeys = true;
                    }

                    if (string.Equals(key, "RememberLastMode", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.RememberLastMode = b;
                    }
                    else if (string.Equals(key, "LastMode", StringComparison.OrdinalIgnoreCase))
                    {
                        int m;
                        if (int.TryParse(val, out m) && ThermalModeInfo.IsValidValue(m))
                            cfg.LastMode = (ThermalMode)m;
                    }
                    else if (string.Equals(key, "ShowOsdOnManualSwitch", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.ShowOsdOnManualSwitch = b;
                    }
                    else if (string.Equals(key, "BatteryCareLimit", StringComparison.OrdinalIgnoreCase))
                    {
                        int limit;
                        if (int.TryParse(val, out limit) && IsValidBatteryLimit(limit))
                        {
                            cfg.BatteryCareLimit = limit;
                        }
                    }
                    else if (string.Equals(key, "BatteryCareConfigured", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.BatteryCareConfigured = b;
                    }
                    else if (string.Equals(key, "OsdThermalMode", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdThermalMode = b;
                    }
                    else if (string.Equals(key, "OsdBatteryCare", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdBatteryCare = b;
                    }
                    else if (string.Equals(key, "OsdTouchpad", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdTouchpad = b;
                    }
                    else if (string.Equals(key, "OsdKeyboardBacklight", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdKeyboardBacklight = b;
                    }
                    else if (string.Equals(key, "OsdMicrophone", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdMicrophone = b;
                    }
                    else if (string.Equals(key, "OsdFnLock", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdFnLock = b;
                    }
                    else if (string.Equals(key, "OsdCapsLock", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdCapsLock = b;
                    }
                    else if (string.Equals(key, "OsdInsertMode", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdInsertMode = b;
                    }
                    else if (string.Equals(key, "OsdPowerStatus", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPowerStatusKey = true;
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.OsdPowerStatus = b;
                    }
                }

                if (!hasOsdKeys || !hasPowerStatusKey)
                {
                    cfg.Save();
                }
            }
            catch
            {
                // Non-fatal: fall back to clean defaults
            }
            return cfg;
        }

        public void Save()
        {
            try
            {
                EnsureSharedDirectoryWithUsersModifyAcl();
                BatteryCareLimit = NormalizeBatteryLimit(BatteryCareLimit);

                StringBuilder sb = new StringBuilder();
                sb.AppendLine("; ASUS ExpertBook OSD — Shared System Configuration (C:\\ProgramData\\ExpertBookOSD\\ExpertBookOSD.ini)");
                sb.AppendLine("; Thermal Modes: 0 = Balanced (15W), 1 = Whisper (12W), 2 = Performance (23W)");
                sb.AppendLine("; Battery Care : 80 = 80% Charge Cap, 100 = 100% Full Capacity");
                sb.AppendLine("[General]");
                sb.AppendLine("RememberLastMode=" + (RememberLastMode ? "true" : "false"));
                sb.AppendLine("LastMode=" + (int)LastMode);
                sb.AppendLine("ShowOsdOnManualSwitch=" + (ShowOsdOnManualSwitch ? "true" : "false"));
                sb.AppendLine("BatteryCareLimit=" + BatteryCareLimit);
                sb.AppendLine("BatteryCareConfigured=" + (BatteryCareConfigured ? "true" : "false"));
                sb.AppendLine();
                sb.AppendLine("[OsdNotifications]");
                sb.AppendLine("OsdThermalMode=" + (OsdThermalMode ? "true" : "false"));
                sb.AppendLine("OsdBatteryCare=" + (OsdBatteryCare ? "true" : "false"));
                sb.AppendLine("OsdTouchpad=" + (OsdTouchpad ? "true" : "false"));
                sb.AppendLine("OsdKeyboardBacklight=" + (OsdKeyboardBacklight ? "true" : "false"));
                sb.AppendLine("OsdMicrophone=" + (OsdMicrophone ? "true" : "false"));
                sb.AppendLine("OsdFnLock=" + (OsdFnLock ? "true" : "false"));
                sb.AppendLine("OsdCapsLock=" + (OsdCapsLock ? "true" : "false"));
                sb.AppendLine("OsdInsertMode=" + (OsdInsertMode ? "true" : "false"));
                sb.AppendLine("OsdPowerStatus=" + (OsdPowerStatus ? "true" : "false"));

                File.WriteAllText(ConfigFilePath, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Ignore write errors on read-only media
            }
        }
    }
}
