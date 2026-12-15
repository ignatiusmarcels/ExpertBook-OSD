using System;
using System.Management;
using System.Threading;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    public sealed class ThermalModeChangedEventArgs : EventArgs
    {
        public ThermalMode Mode { get; private set; }
        public bool TriggeredExternally { get; private set; }

        public ThermalModeChangedEventArgs(ThermalMode mode, bool triggeredExternally)
        {
            Mode = mode;
            TriggeredExternally = triggeredExternally;
        }
    }

    /// <summary>
    /// Interfaces directly with stock ASUS System Control Interface WMI:
    ///   Namespace: root\wmi
    ///   Class:     AsusAtkWmi_WMNB
    ///   Devices:
    ///     - 0x00110019 : Thermal / Fan Policy (0 = Balanced, 1 = Whisper, 2 = Performance)
    ///     - 0x00120057 : Battery Care Charge Limit (80 or 100)
    ///     - 0x00050021 : Keyboard Backlight On/Off (0 = Off, >0 = On, presence bit 0x00010000)
    ///     - 0x00100021 : Touchpad / Alt Backlight Status (SKU-dependent)
    ///     - 0x00100023 : Fn Lock Status (SKU-dependent)
    /// Purely event-driven via AsusAtkWmiEvent + external file/registry notifications:
    /// runs zero background polling timers while idle (0% idle CPU).
    /// </summary>
    public sealed class AsusWmiController : IDisposable
    {
        public const string WmiNamespace = @"root\wmi";
        public const string WmiClassName = "AsusAtkWmi_WMNB";
        public const string WmiEventClassName = "AsusAtkWmiEvent";

        public const uint ThermalDeviceId = 0x00110019u;
        public const uint BatteryCareDeviceId = 0x00120057u;
        public const uint KeyboardBacklightDeviceId = 0x00050021u;
        public const uint TouchpadOrAltKbdDeviceId = 0x00100021u;
        public const uint FnLockDeviceId = 0x00100023u;

        private const uint PresenceBitMask = 0x00010000u;
        private const int FallbackPollIntervalMs = 2000;

        private readonly object _wmiLock = new object();
        private ManagementObject _atkInstance;
        private ManagementBaseObject _dstsInParams;
        private ManagementEventWatcher _eventWatcher;
        private Timer _burstTimer;

        private volatile bool _disposed;
        private volatile bool _isPaused;
        private volatile bool _hasExternalWatcher;
        private bool _wmiEventsActive;
        private int _burstChecksRemaining;
        private int _lastKnownMode = -1;

        // Cached capability flags so unsupported ACPI device IDs never throw or waste WMI calls repeatedly
        private int _kbdPrimarySupport;   // 0 = unknown, 1 = supported, -1 = unsupported
        private int _kbdAltSupport;       // 0 = unknown, 1 = supported, -1 = unsupported
        private int _touchpadWmiSupport;  // 0 = unknown, 1 = supported, -1 = unsupported
        private int _fnLockWmiSupport;    // 0 = unknown, 1 = supported, -1 = unsupported

        public event EventHandler<ThermalModeChangedEventArgs> ModeChanged;
        public event EventHandler WmiBurstCheck;

        public bool HasExternalWatcher
        {
            get { return _hasExternalWatcher; }
            set { _hasExternalWatcher = value; }
        }

        public bool IsConnected
        {
            get
            {
                lock (_wmiLock)
                {
                    return _atkInstance != null;
                }
            }
        }

        public ThermalMode CurrentMode
        {
            get
            {
                int m = _lastKnownMode;
                return ThermalModeInfo.IsValidValue(m) ? (ThermalMode)m : ThermalMode.Balanced;
            }
        }

        public AsusWmiController()
        {
            lock (_wmiLock)
            {
                EnsureConnectedLocked();
            }

            int initial;
            if (TryReadModeRaw(out initial))
            {
                _lastKnownMode = initial;
            }
        }

        public void StartMonitoring()
        {
            if (_disposed)
                return;

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            _wmiEventsActive = StartWmiEventWatcher();

            // Only run a fallback timer if neither AsusAtkWmiEvent nor FileSystemWatcher is available;
            // otherwise stay parked at Timeout.Infinite for literal 0.00% idle CPU.
            int idlePeriod = (_wmiEventsActive || _hasExternalWatcher) ? Timeout.Infinite : FallbackPollIntervalMs;
            _burstTimer = new Timer(OnBurstTimerTick, null, idlePeriod, idlePeriod);
        }

        public void TriggerBurstCheck()
        {
            if (_disposed || _isPaused)
                return;

            Interlocked.Exchange(ref _burstChecksRemaining, 5);
            ScheduleTimerSafe(20, 55);
        }

        private bool StartWmiEventWatcher()
        {
            try
            {
                WqlEventQuery query = new WqlEventQuery("SELECT * FROM " + WmiEventClassName);
                _eventWatcher = new ManagementEventWatcher(new ManagementScope(WmiNamespace), query);
                _eventWatcher.EventArrived += OnAsusWmiEventArrived;
                _eventWatcher.Start();
                return true;
            }
            catch
            {
                DisposeEventWatcher();
                return false;
            }
        }

        private void OnAsusWmiEventArrived(object sender, EventArrivedEventArgs e)
        {
            if (_disposed || _isPaused)
                return;

            // ASUS Optimization updates EC registers within ~15-150ms of an ACPI Fn+key event.
            // Run a short 5-sample burst (20ms..240ms) and then park the timer back at Timeout.Infinite.
            TriggerBurstCheck();
        }

        private void OnBurstTimerTick(object state)
        {
            if (_disposed || _isPaused)
                return;

            CheckForExternalModeChange();

            EventHandler burstHandler = WmiBurstCheck;
            if (burstHandler != null)
            {
                try { burstHandler(this, EventArgs.Empty); } catch { }
            }

            int remaining = Interlocked.Decrement(ref _burstChecksRemaining);
            if (remaining <= 0)
            {
                Interlocked.Exchange(ref _burstChecksRemaining, 0);
                int idlePeriod = (_wmiEventsActive || _hasExternalWatcher) ? Timeout.Infinite : FallbackPollIntervalMs;
                ScheduleTimerSafe(idlePeriod, idlePeriod);
            }
        }

        private void ScheduleTimerSafe(int dueTimeMs, int periodMs)
        {
            Timer t = _burstTimer;
            if (t == null || _disposed)
                return;

            try
            {
                t.Change(dueTimeMs, periodMs);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void CheckForExternalModeChange()
        {
            int modeVal;
            if (!TryReadModeRaw(out modeVal))
                return;

            int previous = Interlocked.Exchange(ref _lastKnownMode, modeVal);
            if (previous != -1 && previous != modeVal)
            {
                RaiseModeChanged((ThermalMode)modeVal, true);
            }
        }

        /// <summary>
        /// Reads DSTS(0x00110019) and masks device_status &amp; 0xFF.
        /// </summary>
        public bool TryReadMode(out ThermalMode mode)
        {
            int val;
            if (TryReadModeRaw(out val))
            {
                _lastKnownMode = val;
                mode = (ThermalMode)val;
                return true;
            }

            mode = CurrentMode;
            return false;
        }

        /// <summary>
        /// Writes DEVS(0x00110019, (uint)targetMode) and confirms state update.
        /// </summary>
        public bool TrySetMode(ThermalMode targetMode, bool raiseNotification)
        {
            uint desired = (uint)targetMode;
            if (!TryInvokeDevs(ThermalDeviceId, desired))
                return false;

            int verifiedVal;
            if (TryReadModeRaw(out verifiedVal))
            {
                Interlocked.Exchange(ref _lastKnownMode, verifiedVal);
                if (raiseNotification)
                {
                    RaiseModeChanged((ThermalMode)verifiedVal, false);
                }
                return verifiedVal == (int)targetMode;
            }

            Interlocked.Exchange(ref _lastKnownMode, (int)targetMode);
            if (raiseNotification)
            {
                RaiseModeChanged(targetMode, false);
            }
            return true;
        }

        /// <summary>
        /// Writes DEVS(0x00120057, 80 or 100) to configure ASUS Battery Care charge threshold.
        /// </summary>
        public bool TrySetBatteryCareLimit(int limitPercent)
        {
            if (!AppConfig.IsValidBatteryLimit(limitPercent))
                return false;

            return TryInvokeDevs(BatteryCareDeviceId, (uint)limitPercent);
        }

        /// <summary>
        /// Queries binary keyboard backlight state (false = Off, true = On) via DSTS(0x00050021)
        /// or fallback DSTS(0x00100021). Any non-zero low-7-bit value (&gt; 0) is treated as On.
        /// Returns false if hardware backlight is unsupported on this SKU.
        /// </summary>
        public bool TryReadKeyboardBacklightState(out bool enabled)
        {
            enabled = false;

            if (_kbdPrimarySupport >= 0)
            {
                uint raw;
                if (TryReadDeviceStatus(KeyboardBacklightDeviceId, false, out raw))
                {
                    if ((raw & PresenceBitMask) != 0)
                    {
                        _kbdPrimarySupport = 1;
                        enabled = ((raw & 0x7Fu) > 0u);
                        return true;
                    }
                }
                _kbdPrimarySupport = -1;
            }

            if (_kbdAltSupport >= 0)
            {
                uint rawAlt;
                if (TryReadDeviceStatus(TouchpadOrAltKbdDeviceId, false, out rawAlt))
                {
                    if ((rawAlt & PresenceBitMask) != 0)
                    {
                        _kbdAltSupport = 1;
                        enabled = ((rawAlt & 0x7Fu) > 0u);
                        return true;
                    }
                }
                _kbdAltSupport = -1;
            }

            return false;
        }

        /// <summary>
        /// Queries Touchpad state via DSTS(0x00100021) when supported by firmware.
        /// Returns false if 0x00100021 returns sentinel 0xFFFFFFFE (handled via Customization.ini / PrecisionTouchPad instead).
        /// </summary>
        public bool TryReadTouchpadState(out bool enabled)
        {
            enabled = true;
            if (_touchpadWmiSupport < 0)
                return false;

            uint raw;
            if (TryReadDeviceStatus(TouchpadOrAltKbdDeviceId, false, out raw))
            {
                int low = (int)(raw & 0xFFu);
                if ((raw & PresenceBitMask) != 0 && (low == 0 || low == 1))
                {
                    _touchpadWmiSupport = 1;
                    enabled = (low != 0);
                    return true;
                }
            }

            _touchpadWmiSupport = -1;
            return false;
        }

        /// <summary>
        /// Queries Fn Lock state via DSTS(0x00100023) when supported by firmware.
        /// Caches unsupported status if the ACPI method throws or returns an unsupported sentinel.
        /// </summary>
        public bool TryReadFnLockState(out bool standardFKeysOn)
        {
            standardFKeysOn = false;
            if (_fnLockWmiSupport < 0)
                return false;

            uint raw;
            if (TryReadDeviceStatus(FnLockDeviceId, false, out raw))
            {
                int low = (int)(raw & 0xFFu);
                if (low == 0 || low == 1)
                {
                    _fnLockWmiSupport = 1;
                    standardFKeysOn = (low == 1);
                    return true;
                }
            }

            _fnLockWmiSupport = -1;
            return false;
        }

        public bool TryReadDeviceStatus(uint deviceId, bool resetOnException, out uint rawStatus)
        {
            rawStatus = 0xFFFFFFFFu;

            lock (_wmiLock)
            {
                if (!EnsureConnectedLocked())
                    return false;

                try
                {
                    _dstsInParams["Device_ID"] = deviceId;
                    using (ManagementBaseObject outParams = _atkInstance.InvokeMethod("DSTS", _dstsInParams, null))
                    {
                        if (outParams == null)
                            return false;

                        object rawObj = outParams["device_status"];
                        if (rawObj == null)
                            return false;

                        uint raw = Convert.ToUInt32(rawObj);
                        if (raw == 0xFFFFFFFFu || raw == 0xFFFFFFFEu)
                            return false;

                        rawStatus = raw;
                        return true;
                    }
                }
                catch
                {
                    if (resetOnException)
                    {
                        ResetConnectionLocked();
                    }
                    return false;
                }
            }
        }

        private bool TryInvokeDevs(uint deviceId, uint controlStatus)
        {
            lock (_wmiLock)
            {
                if (!EnsureConnectedLocked())
                    return false;

                try
                {
                    using (ManagementBaseObject inParams = _atkInstance.GetMethodParameters("DEVS"))
                    {
                        inParams["Device_ID"] = deviceId;
                        inParams["Control_status"] = controlStatus;

                        using (ManagementBaseObject outParams = _atkInstance.InvokeMethod("DEVS", inParams, null))
                        {
                            if (outParams == null)
                                return false;

                            object resObj = outParams["result"];
                            if (resObj != null)
                            {
                                uint res = Convert.ToUInt32(resObj);
                                if (res == 0xFFFFFFFFu || res == 0xFFFFFFFEu)
                                    return false;
                            }
                            return true;
                        }
                    }
                }
                catch
                {
                    ResetConnectionLocked();
                    return false;
                }
            }
        }

        private bool TryReadModeRaw(out int modeValue)
        {
            modeValue = -1;
            uint raw;
            if (!TryReadDeviceStatus(ThermalDeviceId, true, out raw))
                return false;

            int masked = (int)(raw & 0xFFu);
            if (!ThermalModeInfo.IsValidValue(masked))
                return false;

            modeValue = masked;
            return true;
        }

        private bool EnsureConnectedLocked()
        {
            if (_atkInstance != null && _dstsInParams != null)
                return true;

            ResetConnectionLocked();

            try
            {
                ManagementScope scope = new ManagementScope(WmiNamespace);
                scope.Connect();

                using (ManagementClass mc = new ManagementClass(scope, new ManagementPath(WmiClassName), null))
                using (ManagementObjectCollection instances = mc.GetInstances())
                {
                    foreach (ManagementObject obj in instances)
                    {
                        _atkInstance = obj;
                        _dstsInParams = _atkInstance.GetMethodParameters("DSTS");
                        _dstsInParams["Device_ID"] = ThermalDeviceId;
                        return true;
                    }
                }
            }
            catch
            {
                ResetConnectionLocked();
            }

            return false;
        }

        private void ResetConnectionLocked()
        {
            if (_dstsInParams != null)
            {
                try { _dstsInParams.Dispose(); } catch { }
                _dstsInParams = null;
            }

            if (_atkInstance != null)
            {
                try { _atkInstance.Dispose(); } catch { }
                _atkInstance = null;
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _isPaused = true;
                ScheduleTimerSafe(Timeout.Infinite, Timeout.Infinite);
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                _isPaused = false;
                int modeVal;
                if (TryReadModeRaw(out modeVal))
                {
                    Interlocked.Exchange(ref _lastKnownMode, modeVal);
                }
                int idlePeriod = (_wmiEventsActive || _hasExternalWatcher) ? Timeout.Infinite : FallbackPollIntervalMs;
                ScheduleTimerSafe(idlePeriod, idlePeriod);
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _isPaused = true;
                ScheduleTimerSafe(Timeout.Infinite, Timeout.Infinite);
            }
            else if (e.Mode == PowerModes.Resume)
            {
                _isPaused = false;
                int idlePeriod = (_wmiEventsActive || _hasExternalWatcher) ? Timeout.Infinite : FallbackPollIntervalMs;
                ScheduleTimerSafe(1200, idlePeriod);
            }
        }

        private void RaiseModeChanged(ThermalMode mode, bool external)
        {
            EventHandler<ThermalModeChangedEventArgs> handler = ModeChanged;
            if (handler != null)
            {
                handler(this, new ThermalModeChangedEventArgs(mode, external));
            }
        }

        private void DisposeEventWatcher()
        {
            if (_eventWatcher != null)
            {
                try { _eventWatcher.EventArrived -= OnAsusWmiEventArrived; } catch { }
                try { _eventWatcher.Stop(); } catch { }
                try { _eventWatcher.Dispose(); } catch { }
                _eventWatcher = null;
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

            if (_burstTimer != null)
            {
                try { _burstTimer.Dispose(); } catch { }
                _burstTimer = null;
            }

            DisposeEventWatcher();

            lock (_wmiLock)
            {
                ResetConnectionLocked();
            }
        }
    }
}
