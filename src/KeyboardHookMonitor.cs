using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    public sealed class BoolToggleEventArgs : EventArgs
    {
        public bool IsEnabled { get; private set; }

        public BoolToggleEventArgs(bool isEnabled)
        {
            IsEnabled = isEnabled;
        }
    }

    /// <summary>
    /// Zero-polling WH_KEYBOARD_LL hook on the STA UI thread for instantaneous
    /// Caps Lock (VK_CAPITAL = 0x14) and Insert Mode (VK_INSERT = 0x2D) detection.
    /// - Fast-path returns CallNextHookEx immediately in 2 integer checks for all other keys.
    /// - Ignores modified Insert shortcuts (Ctrl+Insert, Shift+Insert, Alt+Insert, Win+Insert)
    ///   and typematic key auto-repeat while held.
    /// </summary>
    public sealed class KeyboardHookMonitor : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_CAPITAL = 0x14;
        private const int VK_INSERT = 0x2D;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;

        private const int LLKHF_ALTDOWN = 0x20;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        // Pinned instance delegate so GC never collects the unmanaged callback pointer
        private readonly LowLevelKeyboardProc _hookProc;
        private readonly Timer _settleTimer;

        private IntPtr _hookHandle = IntPtr.Zero;
        private bool _capsLockOn;
        private bool _insertOvertype;
        private bool _insertPhysicallyDown;
        private bool _pendingCapsCheck;
        private bool _pendingInsertToggle;
        private bool _isPaused;
        private bool _disposed;

        public event EventHandler<BoolToggleEventArgs> CapsLockChanged;
        public event EventHandler<BoolToggleEventArgs> InsertModeChanged;

        public KeyboardHookMonitor()
        {
            _hookProc = HookCallback;

            _capsLockOn = IsKeyToggled(VK_CAPITAL);
            _insertOvertype = IsKeyToggled(VK_INSERT);

            _settleTimer = new Timer();
            _settleTimer.Interval = 18;
            _settleTimer.Tick += OnSettleTimerTick;
        }

        public void Start()
        {
            if (_disposed || _hookHandle != IntPtr.Zero)
                return;

            _capsLockOn = IsKeyToggled(VK_CAPITAL);
            _insertOvertype = IsKeyToggled(VK_INSERT);

            using (Process curProcess = Process.GetCurrentProcess())
            using (ProcessModule curModule = curProcess.MainModule)
            {
                IntPtr hMod = curModule != null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
                _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, hMod, 0);
            }

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && !_isPaused && !_disposed)
                {
                    int vkCode = Marshal.ReadInt32(lParam);

                    if (vkCode == VK_CAPITAL)
                    {
                        int msg = wParam.ToInt32();
                        if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYUP)
                        {
                            _pendingCapsCheck = true;
                            if (!_settleTimer.Enabled)
                            {
                                _settleTimer.Start();
                            }
                        }
                    }
                    else if (vkCode == VK_INSERT)
                    {
                        int msg = wParam.ToInt32();
                        if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                        {
                            if (!_insertPhysicallyDown)
                            {
                                _insertPhysicallyDown = true;
                                int flags = Marshal.ReadInt32(lParam, 8);
                                if (!AreModifiersPressed(flags))
                                {
                                    _pendingInsertToggle = true;
                                    if (!_settleTimer.Enabled)
                                    {
                                        _settleTimer.Start();
                                    }
                                }
                            }
                        }
                        else if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
                        {
                            _insertPhysicallyDown = false;
                        }
                    }
                    else if (_capsLockOn && (vkCode == VK_SHIFT || vkCode == VK_LSHIFT || vkCode == VK_RSHIFT))
                    {
                        // Support Windows "Press the SHIFT key to turn off Caps Lock" option
                        int msg = wParam.ToInt32();
                        if (msg == WM_KEYDOWN || msg == WM_KEYUP)
                        {
                            _pendingCapsCheck = true;
                            if (!_settleTimer.Enabled)
                            {
                                _settleTimer.Start();
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private void OnSettleTimerTick(object sender, EventArgs e)
        {
            try { _settleTimer.Stop(); } catch { }

            try
            {
                if (_disposed || _isPaused)
                {
                    _pendingCapsCheck = false;
                    _pendingInsertToggle = false;
                    return;
                }

                if (_pendingCapsCheck)
                {
                    _pendingCapsCheck = false;
                    bool currentCaps = IsKeyToggled(VK_CAPITAL);
                    if (currentCaps != _capsLockOn)
                    {
                        _capsLockOn = currentCaps;
                        EventHandler<BoolToggleEventArgs> handler = CapsLockChanged;
                        if (handler != null)
                        {
                            handler(this, new BoolToggleEventArgs(currentCaps));
                        }
                    }
                }

                if (_pendingInsertToggle)
                {
                    _pendingInsertToggle = false;

                    // Read GetKeyState(VK_INSERT) & 0x0001; if the foreground app owns its own Win32 thread
                    // input queue (where background GetKeyState(0x2D) doesn't flip), advance logical toggle state.
                    bool osToggle = IsKeyToggled(VK_INSERT);
                    if (osToggle != _insertOvertype)
                    {
                        _insertOvertype = osToggle;
                    }
                    else
                    {
                        _insertOvertype = !_insertOvertype;
                    }

                    EventHandler<BoolToggleEventArgs> handler = InsertModeChanged;
                    if (handler != null)
                    {
                        handler(this, new BoolToggleEventArgs(_insertOvertype));
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IsKeyToggled(int vk)
        {
            return (GetKeyState(vk) & 0x0001) != 0;
        }

        private static bool IsKeyDownAsync(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static bool AreModifiersPressed(int llFlags)
        {
            if ((llFlags & LLKHF_ALTDOWN) != 0)
                return true;

            if (IsKeyDownAsync(VK_CONTROL) || IsKeyDownAsync(VK_LCONTROL) || IsKeyDownAsync(VK_RCONTROL))
                return true;

            if (IsKeyDownAsync(VK_SHIFT) || IsKeyDownAsync(VK_LSHIFT) || IsKeyDownAsync(VK_RSHIFT))
                return true;

            if (IsKeyDownAsync(VK_MENU) || IsKeyDownAsync(VK_LMENU) || IsKeyDownAsync(VK_RMENU))
                return true;

            if (IsKeyDownAsync(VK_LWIN) || IsKeyDownAsync(VK_RWIN))
                return true;

            return false;
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _isPaused = true;
                _insertPhysicallyDown = false;
                _pendingCapsCheck = false;
                _pendingInsertToggle = false;
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock ||
                     e.Reason == SessionSwitchReason.ConsoleConnect)
            {
                _capsLockOn = IsKeyToggled(VK_CAPITAL);
                _insertPhysicallyDown = false;
                _isPaused = false;
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _isPaused = true;
                _insertPhysicallyDown = false;
            }
            else if (e.Mode == PowerModes.Resume)
            {
                _capsLockOn = IsKeyToggled(VK_CAPITAL);
                _insertPhysicallyDown = false;
                _isPaused = false;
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

            _settleTimer.Stop();
            _settleTimer.Dispose();

            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookHandle); } catch { }
                _hookHandle = IntPtr.Zero;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(
            int idHook,
            LowLevelKeyboardProc lpfn,
            IntPtr hMod,
            uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}
