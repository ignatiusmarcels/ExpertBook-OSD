using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    /// <summary>
    /// Zero-polling Windows Core Audio capture endpoint mute monitor for Fn + F9 and app/OS mic mute toggles.
    /// Uses IMMDeviceEnumerator -> eCapture (eConsole &amp; eCommunications) -> IAudioEndpointVolume
    /// + RegisterControlChangeNotify callback, automatically rebinding if the default microphone changes.
    /// </summary>
    public sealed class MicrophoneMuteMonitor : IDisposable,
        IAudioEndpointVolumeCallback,
        IMMNotificationClient
    {
        private const int EDataFlow_eCapture = 1;
        private const int ERole_eConsole = 0;
        private const int ERole_eCommunications = 2;
        private const uint CLSCTX_INPROC_SERVER = 0x1;

        private static Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        private readonly SynchronizationContext _uiSync;
        private IMMDeviceEnumerator _enumerator;
        private IAudioEndpointVolume _primaryVolume;
        private IAudioEndpointVolume _commVolume;
        private string _primaryDeviceId;
        private bool? _lastMuted;
        private int _rebindQueued;
        private volatile bool _isPaused;
        private volatile bool _disposed;

        public event EventHandler<BoolToggleEventArgs> MuteChanged;

        public MicrophoneMuteMonitor(SynchronizationContext uiSync)
        {
            _uiSync = uiSync ?? SynchronizationContext.Current ?? new SynchronizationContext();
        }

        public void Start()
        {
            if (_disposed)
                return;

            try
            {
                _enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
                _enumerator.RegisterEndpointNotificationCallback(this);
                BindDefaultCaptureEndpoints(true);
            }
            catch
            {
                // Graceful no-op if Windows Audio service or capture hardware is unavailable
            }

            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        private void BindDefaultCaptureEndpoints(bool silentBaseline)
        {
            UnbindEndpoints();

            if (_enumerator == null || _disposed)
                return;

            try
            {
                IMMDevice consoleDev;
                int hrConsole = _enumerator.GetDefaultAudioEndpoint(EDataFlow_eCapture, ERole_eConsole, out consoleDev);
                if (hrConsole == 0 && consoleDev != null)
                {
                    try
                    {
                        string devId;
                        if (consoleDev.GetId(out devId) == 0)
                        {
                            _primaryDeviceId = devId;
                        }

                        object volObj;
                        if (consoleDev.Activate(ref IID_IAudioEndpointVolume, CLSCTX_INPROC_SERVER, IntPtr.Zero, out volObj) == 0 &&
                            volObj != null)
                        {
                            _primaryVolume = (IAudioEndpointVolume)volObj;
                            _primaryVolume.RegisterControlChangeNotify(this);

                            bool muted;
                            if (_primaryVolume.GetMute(out muted) == 0)
                            {
                                if (silentBaseline || !_lastMuted.HasValue)
                                {
                                    _lastMuted = muted;
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(consoleDev);
                    }
                }

                // Also subscribe to eCommunications if it points to a distinct physical endpoint
                IMMDevice commDev;
                int hrComm = _enumerator.GetDefaultAudioEndpoint(EDataFlow_eCapture, ERole_eCommunications, out commDev);
                if (hrComm == 0 && commDev != null)
                {
                    try
                    {
                        string commId;
                        if (commDev.GetId(out commId) == 0 &&
                            !string.IsNullOrEmpty(commId) &&
                            !string.Equals(commId, _primaryDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            object commVolObj;
                            if (commDev.Activate(ref IID_IAudioEndpointVolume, CLSCTX_INPROC_SERVER, IntPtr.Zero, out commVolObj) == 0 &&
                                commVolObj != null)
                            {
                                _commVolume = (IAudioEndpointVolume)commVolObj;
                                _commVolume.RegisterControlChangeNotify(this);

                                if (!_lastMuted.HasValue)
                                {
                                    bool commMuted;
                                    if (_commVolume.GetMute(out commMuted) == 0)
                                    {
                                        _lastMuted = commMuted;
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(commDev);
                    }
                }
            }
            catch
            {
            }
        }

        private void UnbindEndpoints()
        {
            _primaryDeviceId = null;

            if (_primaryVolume != null)
            {
                try { _primaryVolume.UnregisterControlChangeNotify(this); } catch { }
                try { Marshal.ReleaseComObject(_primaryVolume); } catch { }
                _primaryVolume = null;
            }

            if (_commVolume != null)
            {
                try { _commVolume.UnregisterControlChangeNotify(this); } catch { }
                try { Marshal.ReleaseComObject(_commVolume); } catch { }
                _commVolume = null;
            }
        }

        int IAudioEndpointVolumeCallback.OnNotify(IntPtr pNotify)
        {
            if (_disposed || _isPaused || pNotify == IntPtr.Zero)
                return 0;

            // AUDIO_VOLUME_NOTIFICATION_DATA layout:
            //   offset 0 : Guid guidEventContext (16 bytes)
            //   offset 16: BOOL bMuted           (4 bytes)
            bool isMuted = Marshal.ReadInt32(pNotify, 16) != 0;

            _uiSync.Post(state =>
            {
                if (_disposed || _isPaused)
                    return;

                bool mutedState = (bool)state;
                if (!_lastMuted.HasValue || _lastMuted.Value != mutedState)
                {
                    _lastMuted = mutedState;
                    EventHandler<BoolToggleEventArgs> handler = MuteChanged;
                    if (handler != null)
                    {
                        handler(this, new BoolToggleEventArgs(mutedState));
                    }
                }
            }, isMuted);

            return 0;
        }

        private void ScheduleRebindOnUiThread()
        {
            if (_disposed)
                return;

            if (Interlocked.Exchange(ref _rebindQueued, 1) == 0)
            {
                _uiSync.Post(_ =>
                {
                    Interlocked.Exchange(ref _rebindQueued, 0);
                    if (!_disposed)
                    {
                        BindDefaultCaptureEndpoints(true);
                    }
                }, null);
            }
        }

        int IMMNotificationClient.OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
        {
            if (flow == EDataFlow_eCapture && (role == ERole_eConsole || role == ERole_eCommunications))
            {
                ScheduleRebindOnUiThread();
            }
            return 0;
        }

        int IMMNotificationClient.OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            if (!string.IsNullOrEmpty(_primaryDeviceId) &&
                string.Equals(pwstrDeviceId, _primaryDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                ScheduleRebindOnUiThread();
            }
            return 0;
        }

        int IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId) { return 0; }
        int IMMNotificationClient.OnDeviceRemoved(string pwstrDeviceId) { return 0; }
        int IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) { return 0; }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _isPaused = true;
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock ||
                     e.Reason == SessionSwitchReason.ConsoleConnect)
            {
                BindDefaultCaptureEndpoints(true);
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
                BindDefaultCaptureEndpoints(true);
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

            UnbindEndpoints();

            if (_enumerator != null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
                try { Marshal.ReleaseComObject(_enumerator); } catch { }
                _enumerator = null;
            }
        }
    }

    #region Core Audio COM Interop

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorComObject
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(
            int flow,
            int role,
            [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDB);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);

        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport]
    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolumeCallback
    {
        [PreserveSig]
        int OnNotify(IntPtr pNotify);
    }

    #endregion
}
