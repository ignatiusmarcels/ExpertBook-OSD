using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    public sealed class PowerStatusChangedEventArgs : EventArgs
    {
        public bool IsPluggedIn { get; private set; }
        public int BatteryPercent { get; private set; }

        public PowerStatusChangedEventArgs(bool isPluggedIn, int batteryPercent)
        {
            IsPluggedIn = isPluggedIn;
            BatteryPercent = batteryPercent;
        }
    }

    public sealed class BatteryChargeObservationEventArgs : EventArgs
    {
        public bool IsOnline { get; private set; }
        public bool IsCharging { get; private set; }
        public int BatteryPercent { get; private set; }

        public BatteryChargeObservationEventArgs(bool isOnline, bool isCharging, int batteryPercent)
        {
            IsOnline = isOnline;
            IsCharging = isCharging;
            BatteryPercent = batteryPercent;
        }
    }

    /// <summary>
    /// Zero-polling, event-driven AC Power / Battery status monitor:
    /// - Listens to Windows power broadcasts (SystemEvents.PowerModeChanged + Win32 RegisterPowerSettingNotification
    ///   for GUID_ACDC_POWER_SOURCE and GUID_CONSOLE_DISPLAY_STATE on the hidden overlay window).
    /// - Tracks the last known PowerLineStatus (Online vs Offline) so the OSD fires ONLY on actual
    ///   charger connect/disconnect transitions — never on boot, sleep/hibernate resume, or battery % ticks.
    /// - Exposes silent self-healing signals for Battery Care 80% persistence:
    ///     * BatteryChargeObserved (when Online &amp; Charging &amp; >= 80%, even while locked)
    ///     * SystemSuspending (PBT_APMSUSPEND / PowerModes.Suspend)
    ///     * ModernStandbyExited (display turning back on 0 -> 1, debounced 5s)
    /// </summary>
    public sealed class PowerStatusMonitor : IDisposable
    {
        public const int WM_POWERBROADCAST = 0x0218;
        public const int PBT_APMPOWERSTATUSCHANGE = 0x000A;
        public const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        public const int PBT_APMRESUMESUSPEND = 0x0007;
        public const int PBT_APMSUSPEND = 0x0004;
        public const int PBT_POWERSETTINGCHANGE = 0x8013;

        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private const long ModernStandbyExitCooldownTicks = TimeSpan.TicksPerSecond * 5;

        // GUID_ACDC_POWER_SOURCE = {5D3E9A59-E9D5-4B00-A6BD-FF34FF516548}
        private static readonly Guid GuidAcDcPowerSource =
            new Guid(0x5d3e9a59, 0xe9d5, 0x4b00, 0xa6, 0xbd, 0xff, 0x34, 0xff, 0x51, 0x65, 0x48);

        // GUID_CONSOLE_DISPLAY_STATE = {6FE69556-704A-47A0-8F24-C28D936FDA47}
        private static readonly Guid GuidConsoleDisplayState =
            new Guid(0x6fe69556, 0x704a, 0x47a0, 0x8f, 0x24, 0xc2, 0x8d, 0x93, 0x6f, 0xda, 0x47);

        private readonly SynchronizationContext _uiSync;
        private readonly object _stateLock = new object();
        private IntPtr _powerNotifyHandle;
        private IntPtr _displayNotifyHandle;

        // -1 = uninitialized, 0 = Offline (On Battery), 1 = Online (Plugged In)
        private int _lastLineState = -1;
        // -1 = uninitialized, 0 = Off, 1 = On, 2 = Dimmed
        private int _lastDisplayState = -1;
        private long _suppressUntilUtcTicks;
        private long _lastModernStandbyExitUtcTicks;
        private volatile bool _isPaused;
        private volatile bool _isSuspended;
        private volatile bool _disposed;

        public event EventHandler<PowerStatusChangedEventArgs> PowerStatusChanged;
        public event EventHandler<BatteryChargeObservationEventArgs> BatteryChargeObserved;
        public event EventHandler SystemSuspending;
        public event EventHandler ModernStandbyExited;

        public PowerStatusMonitor(SynchronizationContext uiSync)
        {
            _uiSync = uiSync ?? SynchronizationContext.Current ?? new SynchronizationContext();
        }

        public void Start(IntPtr targetWindowHandle)
        {
            if (_disposed)
                return;

            // Capture initial AC/DC baseline silently so boot/startup never triggers an OSD
            CaptureBaselineSilent();

            if (targetWindowHandle != IntPtr.Zero)
            {
                try
                {
                    Guid acdcGuid = GuidAcDcPowerSource;
                    _powerNotifyHandle = RegisterPowerSettingNotification(
                        targetWindowHandle,
                        ref acdcGuid,
                        DEVICE_NOTIFY_WINDOW_HANDLE);
                }
                catch
                {
                    _powerNotifyHandle = IntPtr.Zero;
                }

                try
                {
                    Guid displayGuid = GuidConsoleDisplayState;
                    _displayNotifyHandle = RegisterPowerSettingNotification(
                        targetWindowHandle,
                        ref displayGuid,
                        DEVICE_NOTIFY_WINDOW_HANDLE);
                }
                catch
                {
                    _displayNotifyHandle = IntPtr.Zero;
                }
            }

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }

        /// <summary>
        /// Called directly from OsdOverlayForm.WndProc when WM_POWERBROADCAST arrives.
        /// </summary>
        public void HandlePowerBroadcast(int wParam, IntPtr lParam)
        {
            if (_disposed)
                return;

            if (wParam == PBT_APMSUSPEND)
            {
                PauseAndSuppressForSleep();
                RaiseSystemSuspendingSync();
                return;
            }

            if (wParam == PBT_APMRESUMEAUTOMATIC || wParam == PBT_APMRESUMESUSPEND)
            {
                ResumeWithSilentBaseline();
                return;
            }

            if (wParam == PBT_POWERSETTINGCHANGE)
            {
                if (lParam != IntPtr.Zero)
                {
                    try
                    {
                        byte[] guidBytes = new byte[16];
                        Marshal.Copy(lParam, guidBytes, 0, 16);
                        Guid settingGuid = new Guid(guidBytes);
                        uint dataLen = unchecked((uint)Marshal.ReadInt32(lParam, 16));

                        if (settingGuid == GuidConsoleDisplayState && dataLen >= 1)
                        {
                            int displayState = Marshal.ReadByte(lParam, 20);
                            HandleConsoleDisplayStateChanged(displayState);
                            return;
                        }
                    }
                    catch
                    {
                    }
                }

                EvaluatePowerStatus(true);
                return;
            }

            if (wParam == PBT_APMPOWERSTATUSCHANGE)
            {
                EvaluatePowerStatus(true);
            }
        }

        private void HandleConsoleDisplayStateChanged(int displayState)
        {
            bool exitedOff = false;
            lock (_stateLock)
            {
                if (_disposed)
                    return;

                int prev = _lastDisplayState;
                _lastDisplayState = displayState;

                if (prev == 0 && displayState == 1)
                {
                    long now = DateTime.UtcNow.Ticks;
                    if (now - _lastModernStandbyExitUtcTicks >= ModernStandbyExitCooldownTicks)
                    {
                        _lastModernStandbyExitUtcTicks = now;
                        exitedOff = true;
                    }
                }
            }

            if (exitedOff)
            {
                _uiSync.Post(s =>
                {
                    if (_disposed)
                        return;

                    EventHandler handler = ModernStandbyExited;
                    if (handler != null)
                    {
                        handler(this, EventArgs.Empty);
                    }
                }, null);
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (_disposed)
                return;

            if (e.Mode == PowerModes.Suspend)
            {
                PauseAndSuppressForSleep();
                RaiseSystemSuspendingSync();
            }
            else if (e.Mode == PowerModes.Resume)
            {
                ResumeWithSilentBaseline();
            }
            else if (e.Mode == PowerModes.StatusChange)
            {
                EvaluatePowerStatus(true);
            }
        }

        private void RaiseSystemSuspendingSync()
        {
            EventHandler handler = SystemSuspending;
            if (handler != null)
            {
                try { handler(this, EventArgs.Empty); } catch { }
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (_disposed)
                return;

            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _isPaused = true;
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock ||
                     e.Reason == SessionSwitchReason.ConsoleConnect)
            {
                CaptureBaselineSilent();
                _isPaused = false;
            }
        }

        private void PauseAndSuppressForSleep()
        {
            lock (_stateLock)
            {
                _isSuspended = true;
                _isPaused = true;
                _suppressUntilUtcTicks = DateTime.UtcNow.AddSeconds(3).Ticks;
            }
        }

        private void ResumeWithSilentBaseline()
        {
            lock (_stateLock)
            {
                // Suppress redundant post-wake power broadcasts for 2.2s and refresh baseline silently
                _isSuspended = false;
                _suppressUntilUtcTicks = DateTime.UtcNow.AddMilliseconds(2200).Ticks;
                int state;
                int pct;
                bool isCharging;
                if (TryReadPowerStatus(out state, out pct, out isCharging))
                {
                    _lastLineState = state;
                }
                _isPaused = false;
            }
        }

        private void CaptureBaselineSilent()
        {
            lock (_stateLock)
            {
                int state;
                int pct;
                bool isCharging;
                if (TryReadPowerStatus(out state, out pct, out isCharging))
                {
                    _lastLineState = state;
                }
            }
        }

        private void EvaluatePowerStatus(bool checkChargingGuard)
        {
            bool shouldNotifyOsd = false;
            bool isPluggedIn = false;
            bool shouldNotifyGuard = false;
            bool isCharging = false;
            int batteryPct = -1;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                int currentState;
                int currentPct;
                bool currentCharging;
                if (!TryReadPowerStatus(out currentState, out currentPct, out currentCharging))
                    return;

                batteryPct = currentPct;
                isCharging = currentCharging;

                // Self-healing guard runs even while the workstation is locked at the lock screen,
                // as long as the system is not currently suspended.
                if (checkChargingGuard && !_isSuspended &&
                    currentState == 1 && currentCharging && currentPct >= 80)
                {
                    shouldNotifyGuard = true;
                }

                // During sleep/resume suppression window or while locked, silently keep OSD baseline synced
                if (_isPaused || DateTime.UtcNow.Ticks < _suppressUntilUtcTicks)
                {
                    _lastLineState = currentState;
                }
                else if (_lastLineState == -1)
                {
                    _lastLineState = currentState;
                }
                else if (currentState != _lastLineState)
                {
                    _lastLineState = currentState;
                    isPluggedIn = (currentState == 1);
                    shouldNotifyOsd = true;
                }
            }

            if (shouldNotifyGuard)
            {
                _uiSync.Post(s =>
                {
                    if (_disposed)
                        return;

                    EventHandler<BatteryChargeObservationEventArgs> handler = BatteryChargeObserved;
                    if (handler != null)
                    {
                        handler(this, (BatteryChargeObservationEventArgs)s);
                    }
                }, new BatteryChargeObservationEventArgs(true, isCharging, batteryPct));
            }

            if (shouldNotifyOsd)
            {
                _uiSync.Post(s =>
                {
                    if (_disposed || _isPaused)
                        return;

                    EventHandler<PowerStatusChangedEventArgs> handler = PowerStatusChanged;
                    if (handler != null)
                    {
                        handler(this, (PowerStatusChangedEventArgs)s);
                    }
                }, new PowerStatusChangedEventArgs(isPluggedIn, batteryPct));
            }
        }

        /// <summary>
        /// Reads Win32 SYSTEM_POWER_STATUS via SystemInformation.PowerStatus.
        /// Returns false if ACLineStatus is Unknown (255) during transient EC handshake.
        /// </summary>
        private static bool TryReadPowerStatus(out int lineState, out int batteryPercent, out bool isCharging)
        {
            lineState = -1;
            batteryPercent = -1;
            isCharging = false;

            try
            {
                PowerStatus ps = SystemInformation.PowerStatus;
                PowerLineStatus pls = ps.PowerLineStatus;

                if (pls == PowerLineStatus.Online)
                {
                    lineState = 1;
                }
                else if (pls == PowerLineStatus.Offline)
                {
                    lineState = 0;
                }
                else
                {
                    return false;
                }

                isCharging = (ps.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;

                float life = ps.BatteryLifePercent;
                if (life >= 0.0f && life <= 1.0f)
                {
                    int pct = (int)Math.Round(life * 100.0f);
                    if (pct < 0) pct = 0;
                    if (pct > 100) pct = 100;
                    batteryPercent = pct;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _isPaused = true;
            _isSuspended = true;

            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }

            IntPtr hNotify = Interlocked.Exchange(ref _powerNotifyHandle, IntPtr.Zero);
            if (hNotify != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(hNotify); } catch { }
            }

            IntPtr hDisplay = Interlocked.Exchange(ref _displayNotifyHandle, IntPtr.Zero);
            if (hDisplay != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(hDisplay); } catch { }
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(
            IntPtr hRecipient,
            ref Guid PowerSettingGuid,
            int Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);
    }
}
