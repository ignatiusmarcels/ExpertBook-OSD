using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    /// <summary>
    /// Event-driven hardware state monitor for:
    ///   - Touchpad On/Off (Fn + F6): Customization.ini [Touchpad], HKCU PrecisionTouchPad\Status, WMI 0x00100021
    ///   - Keyboard Backlight On/Off (Fn + F7): WMI DSTS(0x00050021 / 0x00100021), HKLM KeybdLightLevel, Customization.ini
    ///   - Fn Lock On/Off (Fn + Esc): Customization.ini [FunctionKeyLock], HKLM FnSwitch, WMI DSTS(0x00100023)
    ///   - FanProfile sync (Fn + F): Customization.ini [FanProfile] -> triggers immediate WMI thermal check
    /// Uses FileSystemWatcher (NotifyFilters.LastWrite) + Win32 RegNotifyChangeKeyValue (ThreadPool wait handles)
    /// + AsusAtkWmiEvent burst notifications so idle CPU is 0.00% with zero continuous polling.
    /// </summary>
    public sealed class AsusStateMonitor : IDisposable
    {
        private const string PrecisionTouchpadStatusSubKey =
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status";

        private readonly SynchronizationContext _uiSync;
        private readonly AsusWmiController _wmi;
        private readonly object _evalLock = new object();

        private FileSystemWatcher _iniWatcher;
        private Timer _iniDebounceTimer;
        private RegistryKeyChangeWatcher _ptpRegWatcher;
        private RegistryKeyChangeWatcher _asusHkRegWatcher;

        // Per-source last-seen states to prevent multi-source race bounce-backs
        private int _lastWmiTouchpad = -1;
        private int _lastIniTouchpad = -1;
        private int _lastRegTouchpad = -1;
        private int _effectiveTouchpad = -1;

        private bool _backlightHardwareSupported;
        private int _lastWmiBacklight = -1;
        private int _lastIniBacklight = -1;
        private int _lastRegBacklight = -1;
        private int _effectiveBacklight = -1;

        private int _lastWmiFnLock = -1;
        private int _lastIniFnLock = -1;
        private int _lastRegFnLock = -1;
        private int _effectiveFnLock = -1;

        private int _lastIniFanProfile = -1;

        private volatile bool _isPaused;
        private volatile bool _disposed;

        public event EventHandler<BoolToggleEventArgs> TouchpadChanged;
        public event EventHandler<BoolToggleEventArgs> KeyboardBacklightChanged;
        public event EventHandler<BoolToggleEventArgs> FnLockChanged;

        public AsusStateMonitor(SynchronizationContext uiSync, AsusWmiController wmi)
        {
            _uiSync = uiSync ?? SynchronizationContext.Current ?? new SynchronizationContext();
            _wmi = wmi;
        }

        public void Start()
        {
            if (_disposed)
                return;

            // Capture initial hardware & INI/Registry baseline silently so startup emits zero spurious OSDs
            EvaluateAllSources(true, true);

            _iniDebounceTimer = new Timer(OnIniDebouncedTick, null, Timeout.Infinite, Timeout.Infinite);
            StartIniWatcher();

            // Zero-polling kernel registry notifications via ThreadPool.RegisterWaitForSingleObject
            _ptpRegWatcher = RegistryKeyChangeWatcher.TryCreate(
                RegistryKeyChangeWatcher.HKEY_CURRENT_USER,
                PrecisionTouchpadStatusSubKey,
                false,
                OnRegistryChanged);

            _asusHkRegWatcher = RegistryKeyChangeWatcher.TryCreate(
                RegistryKeyChangeWatcher.HKEY_LOCAL_MACHINE,
                BatteryCareStore.AsusHotkeyRegSubKey,
                true,
                OnRegistryChanged);

            if (_wmi != null)
            {
                _wmi.HasExternalWatcher = (_iniWatcher != null || _asusHkRegWatcher != null);
                _wmi.WmiBurstCheck += OnWmiBurstCheck;
            }

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        private void StartIniWatcher()
        {
            try
            {
                string iniPath = BatteryCareStore.AsusCustomizationIniPath;
                string dir = Path.GetDirectoryName(iniPath);
                string file = Path.GetFileName(iniPath);

                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir))
                    return;

                _iniWatcher = new FileSystemWatcher(dir, file);
                _iniWatcher.InternalBufferSize = 4096; // Minimum 4 KB unmanaged buffer for lean RAM footprint
                _iniWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                _iniWatcher.Changed += OnIniFileEvent;
                _iniWatcher.Created += OnIniFileEvent;
                _iniWatcher.Renamed += OnIniFileRenamed;
                _iniWatcher.EnableRaisingEvents = true;
            }
            catch
            {
                DisposeIniWatcher();
            }
        }

        private void OnIniFileEvent(object sender, FileSystemEventArgs e)
        {
            ScheduleIniEvaluation();
        }

        private void OnIniFileRenamed(object sender, RenamedEventArgs e)
        {
            ScheduleIniEvaluation();
        }

        private void ScheduleIniEvaluation()
        {
            if (_disposed || _isPaused)
                return;

            Timer t = _iniDebounceTimer;
            if (t != null)
            {
                try { t.Change(25, Timeout.Infinite); } catch { }
            }
        }

        private void OnIniDebouncedTick(object state)
        {
            if (_disposed || _isPaused)
                return;

            EvaluateAllSources(false, false);
        }

        private void OnRegistryChanged()
        {
            if (_disposed || _isPaused)
                return;

            // Coalesce with 20ms settle so multi-value writes by ASUSOptimization finish atomically
            ScheduleIniEvaluation();
        }

        private void OnWmiBurstCheck(object sender, EventArgs e)
        {
            if (_disposed || _isPaused)
                return;

            EvaluateAllSources(false, true);
        }

        private void EvaluateAllSources(bool silentBaseline, bool includeWmiQueries)
        {
            lock (_evalLock)
            {
                if (_disposed)
                    return;

                IniSnapshot ini = ReadCustomizationIniSnapshot();
                int regTouchpad = ReadPrecisionTouchpadRegistry();
                int regBacklight;
                int regFnSwitch;
                ReadAsusHotkeyRegistry(out regBacklight, out regFnSwitch);

                // 0. FanProfile change in Customization.ini -> immediately check WMI 0x00110019
                if (ini.FanProfile >= 0)
                {
                    if (!silentBaseline && _lastIniFanProfile != -1 && ini.FanProfile != _lastIniFanProfile)
                    {
                        if (_wmi != null)
                        {
                            _wmi.CheckForExternalModeChange();
                            _wmi.TriggerBurstCheck();
                        }
                    }
                    _lastIniFanProfile = ini.FanProfile;
                }

                // 1. Touchpad (Fn + F6 / Windows Precision Touchpad)
                int wmiTouchpad = -1;
                if (includeWmiQueries && _wmi != null)
                {
                    bool tpWmi;
                    if (_wmi.TryReadTouchpadState(out tpWmi))
                    {
                        wmiTouchpad = tpWmi ? 1 : 0;
                    }
                }

                if (silentBaseline)
                {
                    _lastWmiTouchpad = wmiTouchpad;
                    _lastIniTouchpad = ini.Touchpad;
                    _lastRegTouchpad = regTouchpad;

                    if (regTouchpad >= 0) _effectiveTouchpad = regTouchpad;
                    else if (ini.Touchpad >= 0) _effectiveTouchpad = ini.Touchpad;
                    else if (wmiTouchpad >= 0) _effectiveTouchpad = wmiTouchpad;
                }
                else
                {
                    int nextTouchpad = -1;
                    if (wmiTouchpad >= 0 && wmiTouchpad != _lastWmiTouchpad)
                    {
                        nextTouchpad = wmiTouchpad;
                    }
                    if (regTouchpad >= 0 && regTouchpad != _lastRegTouchpad)
                    {
                        nextTouchpad = regTouchpad;
                    }
                    if (ini.Touchpad >= 0 && ini.Touchpad != _lastIniTouchpad)
                    {
                        nextTouchpad = ini.Touchpad;
                    }

                    if (wmiTouchpad >= 0) _lastWmiTouchpad = wmiTouchpad;
                    if (regTouchpad >= 0) _lastRegTouchpad = regTouchpad;
                    if (ini.Touchpad >= 0) _lastIniTouchpad = ini.Touchpad;

                    if (nextTouchpad >= 0 && nextTouchpad != _effectiveTouchpad)
                    {
                        bool hadBaseline = (_effectiveTouchpad != -1);
                        _effectiveTouchpad = nextTouchpad;
                        if (hadBaseline)
                        {
                            PostTouchpadChanged(nextTouchpad == 1);
                        }
                    }
                }

                // 2. Keyboard Backlight (Fn + F7: binary 0 = Off, 1 = On; any non-zero WMI state > 0 is On)
                int wmiBacklight = -1;
                if (includeWmiQueries && _wmi != null)
                {
                    bool kbdOn;
                    if (_wmi.TryReadKeyboardBacklightState(out kbdOn))
                    {
                        _backlightHardwareSupported = true;
                        wmiBacklight = kbdOn ? 1 : 0;
                    }
                }
                else if (_backlightHardwareSupported && _wmi != null &&
                         ((regBacklight >= 0 && regBacklight != _lastRegBacklight) ||
                          (ini.KeyboardBacklight >= 0 && ini.KeyboardBacklight != _lastIniBacklight)))
                {
                    bool kbdOn;
                    if (_wmi.TryReadKeyboardBacklightState(out kbdOn))
                    {
                        wmiBacklight = kbdOn ? 1 : 0;
                    }
                }

                if (ini.KeyboardBacklight >= 0)
                {
                    _backlightHardwareSupported = true;
                }

                if (silentBaseline)
                {
                    _lastWmiBacklight = wmiBacklight;
                    _lastIniBacklight = ini.KeyboardBacklight;
                    _lastRegBacklight = regBacklight;

                    if (wmiBacklight >= 0) _effectiveBacklight = wmiBacklight;
                    else if (ini.KeyboardBacklight >= 0) _effectiveBacklight = ini.KeyboardBacklight;
                    else if (_backlightHardwareSupported && regBacklight >= 0) _effectiveBacklight = regBacklight;
                }
                else if (_backlightHardwareSupported)
                {
                    int nextBacklight = -1;
                    if (regBacklight >= 0 && regBacklight != _lastRegBacklight)
                    {
                        nextBacklight = regBacklight;
                    }
                    if (ini.KeyboardBacklight >= 0 && ini.KeyboardBacklight != _lastIniBacklight)
                    {
                        nextBacklight = ini.KeyboardBacklight;
                    }
                    if (wmiBacklight >= 0 && wmiBacklight != _lastWmiBacklight)
                    {
                        nextBacklight = wmiBacklight;
                    }

                    if (wmiBacklight >= 0) _lastWmiBacklight = wmiBacklight;
                    if (ini.KeyboardBacklight >= 0) _lastIniBacklight = ini.KeyboardBacklight;
                    if (regBacklight >= 0) _lastRegBacklight = regBacklight;

                    if ((nextBacklight == 0 || nextBacklight == 1) && nextBacklight != _effectiveBacklight)
                    {
                        bool hadBaseline = (_effectiveBacklight != -1);
                        _effectiveBacklight = nextBacklight;
                        if (hadBaseline)
                        {
                            PostBacklightChanged(nextBacklight == 1);
                        }
                    }
                }

                // 3. Fn Lock (Fn + Esc: 1 = Standard F1-F12 On, 0 = Hotkeys Off)
                int wmiFnLock = -1;
                if (includeWmiQueries && _wmi != null)
                {
                    bool fnWmi;
                    if (_wmi.TryReadFnLockState(out fnWmi))
                    {
                        wmiFnLock = fnWmi ? 1 : 0;
                    }
                }

                if (silentBaseline)
                {
                    _lastWmiFnLock = wmiFnLock;
                    _lastIniFnLock = ini.FunctionKeyLock;
                    _lastRegFnLock = regFnSwitch;

                    if (ini.FunctionKeyLock >= 0) _effectiveFnLock = ini.FunctionKeyLock;
                    else if (wmiFnLock >= 0) _effectiveFnLock = wmiFnLock;
                    else if (regFnSwitch >= 0) _effectiveFnLock = regFnSwitch;
                }
                else
                {
                    int nextFnLock = -1;
                    if (regFnSwitch >= 0 && regFnSwitch != _lastRegFnLock)
                    {
                        nextFnLock = regFnSwitch;
                    }
                    if (wmiFnLock >= 0 && wmiFnLock != _lastWmiFnLock)
                    {
                        nextFnLock = wmiFnLock;
                    }
                    if (ini.FunctionKeyLock >= 0 && ini.FunctionKeyLock != _lastIniFnLock)
                    {
                        nextFnLock = ini.FunctionKeyLock;
                    }

                    if (wmiFnLock >= 0) _lastWmiFnLock = wmiFnLock;
                    if (regFnSwitch >= 0) _lastRegFnLock = regFnSwitch;
                    if (ini.FunctionKeyLock >= 0) _lastIniFnLock = ini.FunctionKeyLock;

                    if (nextFnLock >= 0 && nextFnLock != _effectiveFnLock)
                    {
                        bool hadBaseline = (_effectiveFnLock != -1);
                        _effectiveFnLock = nextFnLock;
                        if (hadBaseline)
                        {
                            PostFnLockChanged(nextFnLock == 1);
                        }
                    }
                }
            }
        }

        private void PostTouchpadChanged(bool enabled)
        {
            _uiSync.Post(s =>
            {
                if (_disposed || _isPaused)
                    return;
                EventHandler<BoolToggleEventArgs> h = TouchpadChanged;
                if (h != null) h(this, new BoolToggleEventArgs((bool)s));
            }, enabled);
        }

        private void PostBacklightChanged(bool enabled)
        {
            _uiSync.Post(s =>
            {
                if (_disposed || _isPaused)
                    return;
                EventHandler<BoolToggleEventArgs> h = KeyboardBacklightChanged;
                if (h != null) h(this, new BoolToggleEventArgs((bool)s));
            }, enabled);
        }

        private void PostFnLockChanged(bool standardFKeysOn)
        {
            _uiSync.Post(s =>
            {
                if (_disposed || _isPaused)
                    return;
                EventHandler<BoolToggleEventArgs> h = FnLockChanged;
                if (h != null) h(this, new BoolToggleEventArgs((bool)s));
            }, standardFKeysOn);
        }

        private struct IniSnapshot
        {
            public int Touchpad;
            public int FanProfile;
            public int FunctionKeyLock;
            public int KeyboardBacklight;
        }

        private static IniSnapshot ReadCustomizationIniSnapshot()
        {
            IniSnapshot snap = new IniSnapshot();
            snap.Touchpad = -1;
            snap.FanProfile = -1;
            snap.FunctionKeyLock = -1;
            snap.KeyboardBacklight = -1;

            try
            {
                string path = BatteryCareStore.AsusCustomizationIniPath;
                if (!File.Exists(path))
                    return snap;

                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true, 512))
                {
                    string section = string.Empty;
                    string raw;
                    while ((raw = sr.ReadLine()) != null)
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line[0] == ';' || line[0] == '#')
                            continue;

                        if (line[0] == '[' && line[line.Length - 1] == ']')
                        {
                            section = line.Substring(1, line.Length - 2).Trim();
                            continue;
                        }

                        if (line.StartsWith("value=", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsed;
                            if (!int.TryParse(line.Substring(6).Trim(), out parsed))
                                continue;

                            if (string.Equals(section, "Touchpad", StringComparison.OrdinalIgnoreCase))
                            {
                                if (parsed == 0 || parsed == 1) snap.Touchpad = parsed;
                            }
                            else if (string.Equals(section, "FanProfile", StringComparison.OrdinalIgnoreCase))
                            {
                                if (parsed >= 0 && parsed <= 2) snap.FanProfile = parsed;
                            }
                            else if (string.Equals(section, "FunctionKeyLock", StringComparison.OrdinalIgnoreCase))
                            {
                                if (parsed == 0 || parsed == 1) snap.FunctionKeyLock = parsed;
                            }
                            else if (string.Equals(section, "KeyboardBacklight", StringComparison.OrdinalIgnoreCase))
                            {
                                int lvl = parsed & 0x7F;
                                if (lvl >= 0) snap.KeyboardBacklight = (lvl > 0) ? 1 : 0;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return snap;
        }

        private static int ReadPrecisionTouchpadRegistry()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PrecisionTouchpadStatusSubKey, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("Enabled");
                        if (val != null)
                        {
                            int n = Convert.ToInt32(val);
                            if (n == 0 || n == 1)
                                return n;
                        }
                    }
                }
            }
            catch
            {
            }
            return -1;
        }

        private static void ReadAsusHotkeyRegistry(out int backlightLevel, out int fnSwitch)
        {
            backlightLevel = -1;
            fnSwitch = -1;

            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(BatteryCareStore.AsusHotkeyRegSubKey, false))
                {
                    if (key == null)
                        return;

                    object rawKbd = key.GetValue("KeybdLightLevel");
                    if (rawKbd != null)
                    {
                        int kVal = Convert.ToInt32(rawKbd);
                        int masked = kVal & 0x7F;
                        if (masked >= 0)
                        {
                            backlightLevel = (masked > 0) ? 1 : 0;
                        }
                    }

                    object rawFn = key.GetValue("FnSwitch");
                    if (rawFn != null)
                    {
                        int fVal = Convert.ToInt32(rawFn);
                        if (fVal == 0 || fVal == 1)
                        {
                            fnSwitch = fVal;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _isPaused = true;
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock ||
                     e.Reason == SessionSwitchReason.ConsoleConnect)
            {
                EvaluateAllSources(true, true);
                _isPaused = false;
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _isPaused = true;
            }
            else if (e.Mode == PowerModes.Resume)
            {
                EvaluateAllSources(true, true);
                _isPaused = false;
            }
        }

        private void DisposeIniWatcher()
        {
            if (_iniWatcher != null)
            {
                try { _iniWatcher.EnableRaisingEvents = false; } catch { }
                try { _iniWatcher.Changed -= OnIniFileEvent; } catch { }
                try { _iniWatcher.Created -= OnIniFileEvent; } catch { }
                try { _iniWatcher.Renamed -= OnIniFileRenamed; } catch { }
                try { _iniWatcher.Dispose(); } catch { }
                _iniWatcher = null;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _isPaused = true;

            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }

            if (_wmi != null)
            {
                try { _wmi.WmiBurstCheck -= OnWmiBurstCheck; } catch { }
            }

            DisposeIniWatcher();

            if (_iniDebounceTimer != null)
            {
                try { _iniDebounceTimer.Dispose(); } catch { }
                _iniDebounceTimer = null;
            }

            if (_ptpRegWatcher != null)
            {
                _ptpRegWatcher.Dispose();
                _ptpRegWatcher = null;
            }

            if (_asusHkRegWatcher != null)
            {
                _asusHkRegWatcher.Dispose();
                _asusHkRegWatcher = null;
            }
        }

        /// <summary>
        /// Zero-thread, zero-polling Win32 RegNotifyChangeKeyValue listener backed by ThreadPool.RegisterWaitForSingleObject.
        /// </summary>
        private sealed class RegistryKeyChangeWatcher : IDisposable
        {
            public static readonly IntPtr HKEY_CURRENT_USER = new IntPtr(unchecked((int)0x80000001));
            public static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));

            private const int KEY_NOTIFY = 0x0010;
            private const int KEY_WOW64_64KEY = 0x0100;
            private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004u;

            private IntPtr _hKey;
            private AutoResetEvent _waitEvent;
            private RegisteredWaitHandle _regWait;
            private readonly Action _callback;
            private volatile bool _disposed;

            private RegistryKeyChangeWatcher(IntPtr hKey, Action callback)
            {
                _hKey = hKey;
                _callback = callback;
                _waitEvent = new AutoResetEvent(false);
            }

            public static RegistryKeyChangeWatcher TryCreate(IntPtr hive, string subKey, bool use64View, Action callback)
            {
                try
                {
                    IntPtr hKey;
                    int access = KEY_NOTIFY | (use64View ? KEY_WOW64_64KEY : 0);
                    int rc = RegOpenKeyEx(hive, subKey, 0, access, out hKey);
                    if (rc != 0 || hKey == IntPtr.Zero)
                        return null;

                    RegistryKeyChangeWatcher watcher = new RegistryKeyChangeWatcher(hKey, callback);
                    if (!watcher.ArmNotification())
                    {
                        watcher.Dispose();
                        return null;
                    }
                    return watcher;
                }
                catch
                {
                    return null;
                }
            }

            private bool ArmNotification()
            {
                if (_disposed || _hKey == IntPtr.Zero || _waitEvent == null)
                    return false;

                int rc = RegNotifyChangeKeyValue(
                    _hKey,
                    false,
                    REG_NOTIFY_CHANGE_LAST_SET,
                    _waitEvent.SafeWaitHandle.DangerousGetHandle(),
                    true);

                if (rc != 0)
                    return false;

                _regWait = ThreadPool.RegisterWaitForSingleObject(
                    _waitEvent,
                    OnWaitSignaled,
                    null,
                    -1,
                    true);

                return true;
            }

            private void OnWaitSignaled(object state, bool timedOut)
            {
                if (_disposed)
                    return;

                RegisteredWaitHandle oldWait = _regWait;
                if (oldWait != null)
                {
                    try { oldWait.Unregister(null); } catch { }
                    _regWait = null;
                }

                if (!_disposed)
                {
                    ArmNotification();
                    try
                    {
                        if (_callback != null)
                            _callback();
                    }
                    catch { }
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;

                if (_regWait != null)
                {
                    try { _regWait.Unregister(null); } catch { }
                    _regWait = null;
                }

                if (_hKey != IntPtr.Zero)
                {
                    try { RegCloseKey(_hKey); } catch { }
                    _hKey = IntPtr.Zero;
                }

                if (_waitEvent != null)
                {
                    try { _waitEvent.Dispose(); } catch { }
                    _waitEvent = null;
                }
            }

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern int RegOpenKeyEx(
                IntPtr hKey,
                string lpSubKey,
                int ulOptions,
                int samDesired,
                out IntPtr phkResult);

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern int RegNotifyChangeKeyValue(
                IntPtr hKey,
                [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
                uint dwNotifyFilter,
                IntPtr hEvent,
                [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

            [DllImport("advapi32.dll", SetLastError = true)]
            private static extern int RegCloseKey(IntPtr hKey);
        }
    }
}
