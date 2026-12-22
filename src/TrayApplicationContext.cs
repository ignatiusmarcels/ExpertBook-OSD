using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    /// <summary>
    /// Windows 11 Dark Fluent theme renderer for ContextMenuStrip so the tray menu
    /// matches the native Windows 11 dark taskbar &amp; OSD aesthetic.
    /// </summary>
    internal sealed class Win11DarkMenuColorTable : ProfessionalColorTable
    {
        public static readonly Color Surface = Color.FromArgb(255, 32, 33, 39);
        public static readonly Color Border = Color.FromArgb(255, 60, 62, 72);
        public static readonly Color Hover = Color.FromArgb(255, 48, 51, 61);
        public static readonly Color Separator = Color.FromArgb(255, 54, 56, 66);

        public override Color ToolStripDropDownBackground { get { return Surface; } }
        public override Color ImageMarginGradientBegin { get { return Surface; } }
        public override Color ImageMarginGradientMiddle { get { return Surface; } }
        public override Color ImageMarginGradientEnd { get { return Surface; } }
        public override Color MenuBorder { get { return Border; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color SeparatorDark { get { return Separator; } }
        public override Color SeparatorLight { get { return Color.Transparent; } }
        public override Color CheckBackground { get { return Color.Transparent; } }
        public override Color CheckSelectedBackground { get { return Color.Transparent; } }
        public override Color CheckPressedBackground { get { return Color.Transparent; } }
    }

    internal sealed class Win11DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public Win11DarkMenuRenderer() : base(new Win11DarkMenuColorTable())
        {
            RoundedEdges = true;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled)
            {
                e.TextColor = Color.FromArgb(255, 145, 152, 168);
            }
            else
            {
                e.TextColor = Color.FromArgb(255, 244, 245, 248);
            }
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Color.FromArgb(255, 198, 204, 218);
            base.OnRenderArrow(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (e.Item.Selected && e.Item.Enabled)
            {
                Rectangle rc = new Rectangle(4, 2, e.Item.Width - 8, e.Item.Height - 4);
                using (GraphicsPath path = IconRenderer.CreateRoundedRect(rc, 5f))
                using (SolidBrush b = new SolidBrush(Win11DarkMenuColorTable.Hover))
                {
                    g.FillPath(b, path);
                }
            }

            ToolStripMenuItem mi = e.Item as ToolStripMenuItem;
            if (mi != null && mi.Tag is ThermalMode)
            {
                ThermalMode mode = (ThermalMode)mi.Tag;
                Color accent = ThermalModeInfo.FromMode(mode).AccentColor;

                float iconSize = Math.Max(16f, Math.Min(19f, e.Item.Height - 6f));
                float ix = 7f + (20f - iconSize) * 0.5f;
                float iy = (e.Item.Height - iconSize) * 0.5f;
                RectangleF iconRect = new RectangleF(ix, iy, iconSize, iconSize);

                if (mi.Checked)
                {
                    using (SolidBrush badge = new SolidBrush(Color.FromArgb(44, accent)))
                    {
                        g.FillEllipse(badge, ix - 2.5f, iy - 2.5f, iconSize + 5f, iconSize + 5f);
                    }
                    IconRenderer.DrawModeGlyph(g, iconRect, mode, accent, true);
                }
                else
                {
                    IconRenderer.DrawModeGlyph(g, iconRect, mode, Color.FromArgb(165, 214, 220, 232), true);
                }
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            ToolStripMenuItem mi = e.Item as ToolStripMenuItem;
            if (mi != null && mi.Tag is ThermalMode)
            {
                // Active thermal mode visual is rendered directly by OnRenderMenuItemBackground with its mode glyph
                return;
            }

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color accent = Color.FromArgb(255, 96, 205, 255);
            if (mi != null && string.Equals(mi.Tag as string, "BatteryCare", StringComparison.Ordinal))
            {
                accent = Color.FromArgb(255, 82, 214, 138); // Emerald green checkmark for Battery Care 80%
            }

            Rectangle r = e.ImageRectangle;
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;

            // Crisp vector checkmark for toggle options
            using (Pen pen = new Pen(accent, 2.0f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                PointF[] checkPts = new PointF[]
                {
                    new PointF(cx - 4.5f, cy + 0.2f),
                    new PointF(cx - 1.2f, cy + 3.6f),
                    new PointF(cx + 5.0f, cy - 3.6f)
                };
                g.DrawLines(pen, checkPts);
            }
        }
    }

    /// <summary>
    /// Coordinates the System Tray icon, mode &amp; Battery Care switcher menu, OSD Notifications submenu,
    /// event-driven hardware/audio/keyboard monitors, config persistence, and single reusable Windows 11 OSD overlay.
    /// </summary>
    public sealed class TrayApplicationContext : ApplicationContext
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

        private readonly SynchronizationContext _uiSync;
        private readonly AppConfig _config;
        private readonly AsusWmiController _wmi;
        private readonly AsusStateMonitor _asusState;
        private readonly MicrophoneMuteMonitor _micMonitor;
        private readonly KeyboardHookMonitor _kbdHook;
        private readonly PowerStatusMonitor _powerMonitor;
        private readonly OsdOverlayForm _osd;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly Font _regularMenuFont;
        private readonly Font _boldMenuFont;
        private readonly Font _headerMenuFont;

        private readonly ToolStripMenuItem _headerItem;
        private readonly ToolStripMenuItem _balancedItem;
        private readonly ToolStripMenuItem _whisperItem;
        private readonly ToolStripMenuItem _performanceItem;
        private readonly ToolStripMenuItem _batteryCareItem;
        private readonly ToolStripMenuItem _forceBatteryMenu;
        private readonly ToolStripMenuItem _force80Item;
        private readonly ToolStripMenuItem _force100Item;

        private readonly ToolStripMenuItem _osdNotificationsMenu;
        private readonly ToolStripMenuItem _osdThermalItem;
        private readonly ToolStripMenuItem _osdBatteryItem;
        private readonly ToolStripMenuItem _osdTouchpadItem;
        private readonly ToolStripMenuItem _osdBacklightItem;
        private readonly ToolStripMenuItem _osdMicItem;
        private readonly ToolStripMenuItem _osdFnLockItem;
        private readonly ToolStripMenuItem _osdCapsItem;
        private readonly ToolStripMenuItem _osdInsertItem;
        private readonly ToolStripMenuItem _osdPowerStatusItem;

        private readonly ToolStripMenuItem _rememberModeItem;
        private readonly ToolStripMenuItem _startupTaskItem;

        private readonly Icon[] _trayIcons = new Icon[3];
        private readonly object _enforceTimerLock = new object();
        private System.Threading.Timer _startupTrimTimer;
        private System.Threading.Timer _batteryEnforceTimer;
        private int _pendingEnforceFollowUpMs;
        private long _lastSelfHealUtcTicks;
        private bool _lightTaskbar;
        private bool _disposed;

        private const long SelfHealCooldownTicks = TimeSpan.TicksPerSecond * 30;

        public TrayApplicationContext(bool silentLaunch)
        {
            _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _config = AppConfig.Load();
            _osd = new OsdOverlayForm();
            _wmi = new AsusWmiController();
            _asusState = new AsusStateMonitor(_uiSync, _wmi);
            _micMonitor = new MicrophoneMuteMonitor(_uiSync);
            _kbdHook = new KeyboardHookMonitor();
            _powerMonitor = new PowerStatusMonitor(_uiSync);

            _lightTaskbar = IconRenderer.IsSystemLightTaskbar();
            RebuildTrayIcons();

            Win11DarkMenuRenderer darkRenderer = new Win11DarkMenuRenderer();
            _regularMenuFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            _boldMenuFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _headerMenuFont = new Font("Segoe UI", 8.75f, FontStyle.Bold);

            // Build Windows 11 Dark Context Menu
            _menu = new ContextMenuStrip();
            _menu.Renderer = darkRenderer;
            _menu.ShowImageMargin = true;
            _menu.Font = _regularMenuFont;
            _menu.Padding = new Padding(4, 6, 4, 6);
            _menu.Opening += OnMenuOpening;

            _headerItem = new ToolStripMenuItem("ExpertBook B1402CBA Control");
            _headerItem.Enabled = false;
            _headerItem.Font = _headerMenuFont;

            _balancedItem = CreateModeMenuItem(ThermalModeInfo.Balanced, "15W PL1 / 55W PL2");
            _whisperItem = CreateModeMenuItem(ThermalModeInfo.Whisper, "12W PL1 / 15W PL2");
            _performanceItem = CreateModeMenuItem(ThermalModeInfo.Performance, "15\u201323W PL1 / 55W PL2");

            // Battery Care (0x00120057: 80% Cap vs 100% Full)
            _batteryCareItem = new ToolStripMenuItem("Battery Care (80% Limit)");
            _batteryCareItem.Tag = "BatteryCare";
            _batteryCareItem.Padding = new Padding(2, 3, 6, 3);
            _batteryCareItem.Checked = _config.IsBatteryCareEnabled;
            _batteryCareItem.Click += OnToggleBatteryCare;

            _forceBatteryMenu = new ToolStripMenuItem("Force Battery Limit");
            _forceBatteryMenu.Padding = new Padding(2, 3, 6, 3);
            StyleSubMenu(_forceBatteryMenu, darkRenderer);

            _force80Item = new ToolStripMenuItem("Force Apply 80% Cap");
            _force80Item.Tag = "BatteryCare";
            _force80Item.Padding = new Padding(2, 3, 6, 3);
            _force80Item.Click += (s, e) => ApplyBatteryCareManual(80);

            _force100Item = new ToolStripMenuItem("Force Apply 100% Full");
            _force100Item.Padding = new Padding(2, 3, 6, 3);
            _force100Item.Click += (s, e) => ApplyBatteryCareManual(100);

            _forceBatteryMenu.DropDownItems.Add(_force80Item);
            _forceBatteryMenu.DropDownItems.Add(_force100Item);

            // OSD Notifications Submenu (individually toggleable, persisted in ExpertBookOSD.ini)
            _osdNotificationsMenu = new ToolStripMenuItem("OSD Notifications");
            _osdNotificationsMenu.Padding = new Padding(2, 3, 6, 3);
            StyleSubMenu(_osdNotificationsMenu, darkRenderer);

            _osdTouchpadItem = CreateOsdToggleItem("Touchpad (Fn + F6)", _config.OsdTouchpad, v => _config.OsdTouchpad = v);
            _osdBacklightItem = CreateOsdToggleItem("Keyboard Backlight (Fn + F7)", _config.OsdKeyboardBacklight, v => _config.OsdKeyboardBacklight = v);
            _osdMicItem = CreateOsdToggleItem("Microphone Mute (Fn + F9)", _config.OsdMicrophone, v => _config.OsdMicrophone = v);
            _osdFnLockItem = CreateOsdToggleItem("Fn Lock (Fn + Esc)", _config.OsdFnLock, v => _config.OsdFnLock = v);
            _osdCapsItem = CreateOsdToggleItem("Caps Lock", _config.OsdCapsLock, v => _config.OsdCapsLock = v);
            _osdInsertItem = CreateOsdToggleItem("Insert Mode", _config.OsdInsertMode, v => _config.OsdInsertMode = v);
            _osdThermalItem = CreateOsdToggleItem("Thermal Mode (Fn + F)", _config.OsdThermalMode, v => _config.OsdThermalMode = v);
            _osdBatteryItem = CreateOsdToggleItem("Battery Care", _config.OsdBatteryCare, v => _config.OsdBatteryCare = v);
            _osdPowerStatusItem = CreateOsdToggleItem("Power Status (Plugged In / On Battery)", _config.OsdPowerStatus, v => _config.OsdPowerStatus = v);

            _osdNotificationsMenu.DropDownItems.Add(_osdTouchpadItem);
            _osdNotificationsMenu.DropDownItems.Add(_osdBacklightItem);
            _osdNotificationsMenu.DropDownItems.Add(_osdMicItem);
            _osdNotificationsMenu.DropDownItems.Add(_osdFnLockItem);
            _osdNotificationsMenu.DropDownItems.Add(new ToolStripSeparator());
            _osdNotificationsMenu.DropDownItems.Add(_osdCapsItem);
            _osdNotificationsMenu.DropDownItems.Add(_osdInsertItem);
            _osdNotificationsMenu.DropDownItems.Add(new ToolStripSeparator());
            _osdNotificationsMenu.DropDownItems.Add(_osdThermalItem);
            _osdNotificationsMenu.DropDownItems.Add(_osdBatteryItem);
            _osdNotificationsMenu.DropDownItems.Add(_osdPowerStatusItem);

            _rememberModeItem = new ToolStripMenuItem("Remember Last Thermal Mode");
            _rememberModeItem.Padding = new Padding(2, 3, 6, 3);
            _rememberModeItem.Checked = _config.RememberLastMode;
            _rememberModeItem.Click += OnToggleRememberMode;

            _startupTaskItem = new ToolStripMenuItem("Run at Startup (Task Scheduler)");
            _startupTaskItem.Padding = new Padding(2, 3, 6, 3);
            _startupTaskItem.Click += OnToggleStartupTask;

            ToolStripMenuItem testOsdItem = new ToolStripMenuItem("Show Current OSD");
            testOsdItem.Padding = new Padding(2, 3, 6, 3);
            testOsdItem.Click += (s, e) => _osd.ShowMode(_wmi.CurrentMode);

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit");
            exitItem.Padding = new Padding(2, 3, 6, 3);
            exitItem.Click += (s, e) => ExitThread();

            _menu.Items.Add(_headerItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_balancedItem);
            _menu.Items.Add(_whisperItem);
            _menu.Items.Add(_performanceItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_batteryCareItem);
            _menu.Items.Add(_forceBatteryMenu);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_osdNotificationsMenu);
            _menu.Items.Add(_rememberModeItem);
            _menu.Items.Add(_startupTaskItem);
            _menu.Items.Add(testOsdItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(exitItem);

            // Initialize initial EC thermal state (or restore remembered thermal mode if user opted in)
            ThermalMode activeMode;
            bool readOk = _wmi.TryReadMode(out activeMode);
            if (_config.RememberLastMode && readOk && activeMode != _config.LastMode)
            {
                if (_wmi.TrySetMode(_config.LastMode, false))
                {
                    activeMode = _config.LastMode;
                }
            }

            // Synchronize Battery Care (80% / 100%) with system-wide ASUSOptimization HKLM ChargingRate
            // & ProgramData Customization.ini so all Windows user accounts share the same persistent state.
            BatteryCareStore.SyncAndEnforceOnStartup(_wmi, _config);

            _notifyIcon = new NotifyIcon();
            _notifyIcon.ContextMenuStrip = _menu;
            _notifyIcon.MouseUp += OnNotifyIconMouseUp;
            UpdateTrayVisuals(activeMode, readOk);
            _notifyIcon.Visible = true;

            // Subscribe and start all zero-polling event-driven hardware, audio, and keyboard monitors
            _asusState.TouchpadChanged += OnTouchpadChanged;
            _asusState.KeyboardBacklightChanged += OnKeyboardBacklightChanged;
            _asusState.FnLockChanged += OnFnLockChanged;
            _asusState.Start();

            _wmi.ModeChanged += OnWmiModeChanged;
            _wmi.StartMonitoring();

            _micMonitor.MuteChanged += OnMicrophoneMuteChanged;
            _micMonitor.Start();

            _kbdHook.CapsLockChanged += OnCapsLockChanged;
            _kbdHook.InsertModeChanged += OnInsertModeChanged;
            _kbdHook.Start();

            _osd.PowerBroadcastReceived += _powerMonitor.HandlePowerBroadcast;
            _osd.TaskbarCreated += OnTaskbarCreated;
            _powerMonitor.PowerStatusChanged += OnPowerLineStatusChanged;
            _powerMonitor.BatteryChargeObserved += OnBatteryChargeObserved;
            _powerMonitor.SystemSuspending += OnSystemSuspending;
            _powerMonitor.ModernStandbyExited += OnModernStandbyExited;
            _powerMonitor.Start(_osd.Handle);

            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            if (!silentLaunch && readOk && _config.OsdThermalMode)
            {
                _osd.ShowMode(activeMode);
            }

            // Trim cold startup JIT/WMI initialization pages once after settling (~2.2s) so idle Working Set stays ~6-10 MB
            _startupTrimTimer = new System.Threading.Timer(OnStartupWorkingSetTrim, null, 2200, Timeout.Infinite);
        }

        private void OnStartupWorkingSetTrim(object state)
        {
            try
            {
                if (_startupTrimTimer != null)
                {
                    _startupTrimTimer.Dispose();
                    _startupTrimTimer = null;
                }

                GC.Collect(2, GCCollectionMode.Optimized, false);
                GC.WaitForPendingFinalizers();
                using (Process proc = Process.GetCurrentProcess())
                {
                    K32EmptyWorkingSet(proc.Handle);
                }
            }
            catch
            {
            }
        }

        private static void StyleSubMenu(ToolStripMenuItem parentItem, Win11DarkMenuRenderer renderer)
        {
            ToolStripDropDownMenu dropDown = parentItem.DropDown as ToolStripDropDownMenu;
            if (dropDown != null)
            {
                dropDown.Renderer = renderer;
                dropDown.BackColor = Win11DarkMenuColorTable.Surface;
                dropDown.ShowImageMargin = true;
                dropDown.Padding = new Padding(4, 5, 4, 5);
            }
        }

        private ToolStripMenuItem CreateOsdToggleItem(string label, bool initialChecked, Action<bool> updateConfig)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(label);
            item.Padding = new Padding(2, 3, 6, 3);
            item.Checked = initialChecked;
            item.Click += (s, e) =>
            {
                bool next = !item.Checked;
                item.Checked = next;
                updateConfig(next);
                _config.Save();
            };
            return item;
        }

        public void RecoverFromUiError()
        {
            try
            {
                if (_osd != null)
                {
                    _osd.HideSafe();
                }
            }
            catch
            {
            }
        }

        private void OnTaskbarCreated(object sender, EventArgs e)
        {
            if (_disposed || _notifyIcon == null)
                return;

            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Visible = true;
                UpdateTrayVisuals(_wmi.CurrentMode, _wmi.IsConnected);
            }
            catch
            {
            }
        }

        public void ShowCurrentOsdThreadSafe()
        {
            _uiSync.Post(state =>
            {
                try
                {
                    if (_disposed)
                        return;

                    ThermalMode current;
                    if (_wmi.TryReadMode(out current))
                    {
                        UpdateTrayVisuals(current, true);
                        _osd.ShowMode(current);
                    }
                    else
                    {
                        _osd.ShowMode(_wmi.CurrentMode);
                    }
                }
                catch
                {
                    RecoverFromUiError();
                }
            }, null);
        }

        public void ReloadBatteryCareAndShowOsdThreadSafe()
        {
            _uiSync.Post(state =>
            {
                try
                {
                    if (_disposed)
                        return;

                    _config.BatteryCareLimit = BatteryCareStore.ReadSystemLimit(_config);
                    _config.BatteryCareConfigured = true;

                    UpdateTrayVisuals(_wmi.CurrentMode, _wmi.IsConnected);
                    if (_config.OsdBatteryCare)
                    {
                        _osd.ShowBatteryCare(_config.BatteryCareLimit);
                    }
                }
                catch
                {
                    RecoverFromUiError();
                }
            }, null);
        }

        private void OnTouchpadChanged(object sender, BoolToggleEventArgs e)
        {
            if (!_disposed && _config.OsdTouchpad)
            {
                _osd.ShowTouchpad(e.IsEnabled);
            }
        }

        private void OnKeyboardBacklightChanged(object sender, BoolToggleEventArgs e)
        {
            if (!_disposed && _config.OsdKeyboardBacklight)
            {
                _osd.ShowKeyboardBacklight(e.IsEnabled);
            }
        }

        private void OnMicrophoneMuteChanged(object sender, BoolToggleEventArgs e)
        {
            if (!_disposed && _config.OsdMicrophone)
            {
                _osd.ShowMicrophone(e.IsEnabled);
            }
        }

        private void OnFnLockChanged(object sender, BoolToggleEventArgs e)
        {
            if (!_disposed && _config.OsdFnLock)
            {
                _osd.ShowFnLock(e.IsEnabled);
            }
        }

        private void OnCapsLockChanged(object sender, BoolToggleEventArgs e)
        {
            if (!_disposed && _config.OsdCapsLock)
            {
                _osd.ShowCapsLock(e.IsEnabled);
            }
        }

        private void OnInsertModeChanged(object sender, BoolToggleEventArgs e)
        {
            if (!_disposed && _config.OsdInsertMode)
            {
                _osd.ShowInsertMode(e.IsEnabled);
            }
        }

        private void OnPowerLineStatusChanged(object sender, PowerStatusChangedEventArgs e)
        {
            try
            {
                if (_disposed)
                    return;

                int activeLimit = BatteryCareStore.ReadSystemLimit(_config);
                _config.BatteryCareLimit = activeLimit;

                if (_config.OsdPowerStatus)
                {
                    _osd.ShowPowerStatus(e.IsPluggedIn, e.BatteryPercent, activeLimit);
                }

                // On AC plug-in (Offline -> Online), re-enforce 80% cap after ~2.2s EC handshake settle
                if (e.IsPluggedIn && activeLimit == 80)
                {
                    ScheduleBatteryEnforce(2200, 0);
                }
            }
            catch
            {
                RecoverFromUiError();
            }
        }

        private void OnBatteryChargeObserved(object sender, BatteryChargeObservationEventArgs e)
        {
            if (_disposed || !e.IsOnline || !e.IsCharging || e.BatteryPercent < 80)
                return;

            if (BatteryCareStore.ReadSystemLimit(_config) != 80)
                return;

            long nowTicks = DateTime.UtcNow.Ticks;
            long prevTicks = Interlocked.Read(ref _lastSelfHealUtcTicks);
            if (nowTicks - prevTicks < SelfHealCooldownTicks)
                return;

            if (Interlocked.CompareExchange(ref _lastSelfHealUtcTicks, nowTicks, prevTicks) != prevTicks)
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_disposed && BatteryCareStore.ReadSystemLimit(_config) == 80)
                    {
                        BatteryCareStore.EnforceLimitSilent(_wmi, 80);
                    }
                }
                catch
                {
                }
            });
        }

        private void OnSystemSuspending(object sender, EventArgs e)
        {
            if (_disposed)
                return;

            try
            {
                // Synchronously arm EC at 80% before S4 Hibernate / suspend cuts OS power
                if (BatteryCareStore.ReadSystemLimit(_config) == 80)
                {
                    _wmi.TrySetBatteryCareLimit(80);
                }
            }
            catch
            {
            }
        }

        private void OnModernStandbyExited(object sender, EventArgs e)
        {
            if (_disposed)
                return;

            if (BatteryCareStore.ReadSystemLimit(_config) == 80)
            {
                // Re-enforce at +2.0s and +6.0s after Modern Standby display wake
                ScheduleBatteryEnforce(2000, 4000);
            }
        }

        private void ScheduleBatteryEnforce(int initialDelayMs, int followUpDelayMs)
        {
            lock (_enforceTimerLock)
            {
                if (_disposed)
                    return;

                _pendingEnforceFollowUpMs = followUpDelayMs;
                if (_batteryEnforceTimer == null)
                {
                    _batteryEnforceTimer = new System.Threading.Timer(
                        OnBatteryEnforceTimerTick,
                        null,
                        initialDelayMs,
                        Timeout.Infinite);
                }
                else
                {
                    try { _batteryEnforceTimer.Change(initialDelayMs, Timeout.Infinite); } catch { }
                }
            }
        }

        private void OnBatteryEnforceTimerTick(object state)
        {
            if (_disposed)
                return;

            try
            {
                int limit = BatteryCareStore.ReadSystemLimit(_config);
                if (limit == 80)
                {
                    BatteryCareStore.EnforceLimitSilent(_wmi, 80);
                }
            }
            catch
            {
            }

            lock (_enforceTimerLock)
            {
                if (_disposed || _batteryEnforceTimer == null)
                    return;

                int nextDelay = _pendingEnforceFollowUpMs;
                _pendingEnforceFollowUpMs = 0;
                if (nextDelay > 0)
                {
                    try { _batteryEnforceTimer.Change(nextDelay, Timeout.Infinite); } catch { }
                }
            }
        }

        private ToolStripMenuItem CreateModeMenuItem(ThermalModeInfo info, string powerSpec)
        {
            string text = string.Format("{0}   ({1})", info.TrayLabel, powerSpec);
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            item.Tag = info.Mode;
            item.Padding = new Padding(2, 3, 6, 3);
            item.Click += OnModeMenuItemClick;
            return item;
        }

        private void OnModeMenuItemClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            if (item == null || !(item.Tag is ThermalMode))
                return;

            SwitchModeManual((ThermalMode)item.Tag);
        }

        private void SwitchModeManual(ThermalMode target)
        {
            if (_wmi.TrySetMode(target, true))
            {
                _config.LastMode = target;
                if (_config.RememberLastMode)
                {
                    _config.Save();
                }
            }
            else
            {
                MessageBox.Show(
                    "Could not write thermal policy 0x00110019 via AsusAtkWmi_WMNB.\n" +
                    "Ensure ExpertBookOSD is running as Administrator and ASUS System Control Interface driver is active.",
                    "ExpertBook Control",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private void OnToggleBatteryCare(object sender, EventArgs e)
        {
            int currentSystemLimit = BatteryCareStore.ReadSystemLimit(_config);
            int nextLimit = (currentSystemLimit == 80) ? 100 : 80;
            ApplyBatteryCareManual(nextLimit);
        }

        private void ApplyBatteryCareManual(int limitPercent)
        {
            int normalized = AppConfig.NormalizeBatteryLimit(limitPercent);
            if (BatteryCareStore.ApplySystemWide(_wmi, _config, normalized))
            {
                _batteryCareItem.Checked = _config.IsBatteryCareEnabled;
                UpdateTrayVisuals(_wmi.CurrentMode, true);
                if (_config.OsdBatteryCare)
                {
                    _osd.ShowBatteryCare(normalized);
                }
            }
            else
            {
                MessageBox.Show(
                    "Could not write Battery Care limit 0x00120057 (" + normalized + "%) via AsusAtkWmi_WMNB.\n" +
                    "Ensure ExpertBookOSD is running with Administrator privileges.",
                    "ExpertBook Battery Care",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private void OnNotifyIconMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if ((Control.ModifierKeys & Keys.Shift) == Keys.Shift)
                {
                    ThermalMode next = ThermalModeInfo.NextMode(_wmi.CurrentMode);
                    SwitchModeManual(next);
                    return;
                }

                ShowTrayMenuNative();
            }
            else if (e.Button == MouseButtons.Middle)
            {
                ThermalMode next = ThermalModeInfo.NextMode(_wmi.CurrentMode);
                SwitchModeManual(next);
            }
        }

        private void ShowTrayMenuNative()
        {
            try
            {
                MethodInfo mi = typeof(NotifyIcon).GetMethod(
                    "ShowContextMenu",
                    BindingFlags.Instance | BindingFlags.NonPublic);

                if (mi != null)
                {
                    mi.Invoke(_notifyIcon, null);
                    return;
                }
            }
            catch
            {
            }

            _menu.Show(Cursor.Position);
        }

        private void OnMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            try
            {
                _config.BatteryCareLimit = BatteryCareStore.ReadSystemLimit(_config);

                ThermalMode current;
                if (_wmi.TryReadMode(out current))
                {
                    UpdateTrayVisuals(current, true);
                }
                else
                {
                    current = _wmi.CurrentMode;
                }

                _balancedItem.Checked = (current == ThermalMode.Balanced);
                _whisperItem.Checked = (current == ThermalMode.Whisper);
                _performanceItem.Checked = (current == ThermalMode.Performance);

                _balancedItem.Font = (current == ThermalMode.Balanced) ? _boldMenuFont : _regularMenuFont;
                _whisperItem.Font = (current == ThermalMode.Whisper) ? _boldMenuFont : _regularMenuFont;
                _performanceItem.Font = (current == ThermalMode.Performance) ? _boldMenuFont : _regularMenuFont;

                bool is80 = _config.IsBatteryCareEnabled;
                _batteryCareItem.Checked = is80;
                _batteryCareItem.Font = is80 ? _boldMenuFont : _regularMenuFont;
                _force80Item.Checked = is80;
                _force100Item.Checked = !is80;

                _osdTouchpadItem.Checked = _config.OsdTouchpad;
                _osdBacklightItem.Checked = _config.OsdKeyboardBacklight;
                _osdMicItem.Checked = _config.OsdMicrophone;
                _osdFnLockItem.Checked = _config.OsdFnLock;
                _osdCapsItem.Checked = _config.OsdCapsLock;
                _osdInsertItem.Checked = _config.OsdInsertMode;
                _osdThermalItem.Checked = _config.OsdThermalMode;
                _osdBatteryItem.Checked = _config.OsdBatteryCare;
                _osdPowerStatusItem.Checked = _config.OsdPowerStatus;

                _rememberModeItem.Checked = _config.RememberLastMode;
                _startupTaskItem.Checked = StartupManager.IsStartupTaskRegistered();
            }
            catch
            {
            }
        }

        private void OnToggleRememberMode(object sender, EventArgs e)
        {
            _config.RememberLastMode = !_config.RememberLastMode;
            _config.LastMode = _wmi.CurrentMode;
            _config.Save();
            _rememberModeItem.Checked = _config.RememberLastMode;
        }

        private void OnToggleStartupTask(object sender, EventArgs e)
        {
            bool currentlyRegistered = StartupManager.IsStartupTaskRegistered();
            string err;

            if (currentlyRegistered)
            {
                if (!StartupManager.UnregisterStartupTask(out err))
                {
                    MessageBox.Show(
                        "Failed to remove startup scheduled task:\n" + err,
                        "ExpertBook Control",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
            else
            {
                string targetExe = System.IO.File.Exists(StartupManager.InstalledExePath)
                    ? StartupManager.InstalledExePath
                    : Application.ExecutablePath;
                if (!StartupManager.RegisterStartupTask(targetExe, out err))
                {
                    MessageBox.Show(
                        "Failed to register Task Scheduler startup task:\n" + err,
                        "ExpertBook Control",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }

        private void OnWmiModeChanged(object sender, ThermalModeChangedEventArgs e)
        {
            _uiSync.Post(state =>
            {
                try
                {
                    if (_disposed)
                        return;

                    ThermalMode mode = e.Mode;
                    UpdateTrayVisuals(mode, true);

                    if (e.TriggeredExternally && _config.RememberLastMode)
                    {
                        _config.LastMode = mode;
                        _config.Save();
                    }

                    if (_config.OsdThermalMode && (e.TriggeredExternally || _config.ShowOsdOnManualSwitch))
                    {
                        _osd.ShowMode(mode);
                    }
                }
                catch
                {
                    RecoverFromUiError();
                }
            }, null);
        }

        private void UpdateTrayVisuals(ThermalMode mode, bool wmiOk)
        {
            try
            {
                int idx = (int)mode;
                if (idx < 0 || idx > 2)
                    idx = 0;

                if (_trayIcons[idx] != null)
                {
                    _notifyIcon.Icon = _trayIcons[idx];
                }

                ThermalModeInfo info = ThermalModeInfo.FromMode(mode);
                string tip = wmiOk
                    ? string.Format("{0} \u2022 Battery {1}%", info.TrayLabel, _config.BatteryCareLimit)
                    : "ExpertBook Control: WMI Unavailable (Run as Admin)";

                if (tip.Length >= 63)
                    tip = tip.Substring(0, 62);

                _notifyIcon.Text = tip;
            }
            catch
            {
            }
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            try
            {
                bool light = IconRenderer.IsSystemLightTaskbar();
                if (light != _lightTaskbar)
                {
                    _lightTaskbar = light;
                    RebuildTrayIcons();
                    UpdateTrayVisuals(_wmi.CurrentMode, _wmi.IsConnected);
                }
            }
            catch
            {
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            try
            {
                if (e.Reason == SessionSwitchReason.SessionUnlock ||
                    e.Reason == SessionSwitchReason.ConsoleConnect)
                {
                    _config.BatteryCareLimit = BatteryCareStore.ReadSystemLimit(_config);
                    UpdateTrayVisuals(_wmi.CurrentMode, _wmi.IsConnected);
                }
            }
            catch
            {
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                // Re-enforce at +2.0s and +6.5s after resume to beat late S4 EC init or ASUSOptimization resume race
                ScheduleBatteryEnforce(2000, 4500);

                System.Threading.Timer resumeTimer = null;
                resumeTimer = new System.Threading.Timer(_ =>
                {
                    try
                    {
                        int synced = BatteryCareStore.SyncAndEnforceOnStartup(_wmi, _config);

                        if (_config.RememberLastMode)
                        {
                            ThermalMode actual;
                            if (_wmi.TryReadMode(out actual) && actual != _config.LastMode)
                            {
                                _wmi.TrySetMode(_config.LastMode, false);
                            }
                        }

                        _uiSync.Post(__ =>
                        {
                            if (!_disposed)
                            {
                                _config.BatteryCareLimit = synced;
                                UpdateTrayVisuals(_wmi.CurrentMode, _wmi.IsConnected);
                            }
                        }, null);
                    }
                    catch { }
                    finally
                    {
                        if (resumeTimer != null)
                            resumeTimer.Dispose();
                    }
                }, null, 2000, Timeout.Infinite);
            }
        }

        private void RebuildTrayIcons()
        {
            Icon new0 = null;
            Icon new1 = null;
            Icon new2 = null;

            try
            {
                new0 = IconRenderer.CreateTrayIcon(ThermalMode.Balanced, _lightTaskbar);
                new1 = IconRenderer.CreateTrayIcon(ThermalMode.Whisper, _lightTaskbar);
                new2 = IconRenderer.CreateTrayIcon(ThermalMode.Performance, _lightTaskbar);
            }
            catch
            {
                if (new0 != null) { try { new0.Dispose(); } catch { } }
                if (new1 != null) { try { new1.Dispose(); } catch { } }
                if (new2 != null) { try { new2.Dispose(); } catch { } }
                return;
            }

            Icon[] oldIcons = new Icon[] { _trayIcons[0], _trayIcons[1], _trayIcons[2] };

            _trayIcons[0] = new0;
            _trayIcons[1] = new1;
            _trayIcons[2] = new2;

            foreach (Icon old in oldIcons)
            {
                if (old != null)
                {
                    try { old.Dispose(); } catch { }
                }
            }
        }

        protected override void ExitThreadCore()
        {
            Cleanup();
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Cleanup();
            }
            base.Dispose(disposing);
        }

        private void Cleanup()
        {
            if (_disposed)
                return;
            _disposed = true;

            try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }

            if (_startupTrimTimer != null)
            {
                try { _startupTrimTimer.Dispose(); } catch { }
                _startupTrimTimer = null;
            }

            lock (_enforceTimerLock)
            {
                _pendingEnforceFollowUpMs = 0;
                if (_batteryEnforceTimer != null)
                {
                    try { _batteryEnforceTimer.Dispose(); } catch { }
                    _batteryEnforceTimer = null;
                }
            }

            if (_powerMonitor != null)
            {
                if (_osd != null)
                {
                    _osd.PowerBroadcastReceived -= _powerMonitor.HandlePowerBroadcast;
                    _osd.TaskbarCreated -= OnTaskbarCreated;
                }
                _powerMonitor.PowerStatusChanged -= OnPowerLineStatusChanged;
                _powerMonitor.BatteryChargeObserved -= OnBatteryChargeObserved;
                _powerMonitor.SystemSuspending -= OnSystemSuspending;
                _powerMonitor.ModernStandbyExited -= OnModernStandbyExited;
                _powerMonitor.Dispose();
            }

            if (_kbdHook != null)
            {
                _kbdHook.CapsLockChanged -= OnCapsLockChanged;
                _kbdHook.InsertModeChanged -= OnInsertModeChanged;
                _kbdHook.Dispose();
            }

            if (_micMonitor != null)
            {
                _micMonitor.MuteChanged -= OnMicrophoneMuteChanged;
                _micMonitor.Dispose();
            }

            if (_asusState != null)
            {
                _asusState.TouchpadChanged -= OnTouchpadChanged;
                _asusState.KeyboardBacklightChanged -= OnKeyboardBacklightChanged;
                _asusState.FnLockChanged -= OnFnLockChanged;
                _asusState.Dispose();
            }

            if (_wmi != null)
            {
                _wmi.ModeChanged -= OnWmiModeChanged;
                _wmi.Dispose();
            }

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }

            if (_menu != null)
            {
                _menu.Dispose();
            }

            if (_regularMenuFont != null)
            {
                try { _regularMenuFont.Dispose(); } catch { }
            }
            if (_boldMenuFont != null)
            {
                try { _boldMenuFont.Dispose(); } catch { }
            }
            if (_headerMenuFont != null)
            {
                try { _headerMenuFont.Dispose(); } catch { }
            }

            if (_osd != null)
            {
                _osd.Dispose();
            }

            foreach (Icon icon in _trayIcons)
            {
                if (icon != null)
                {
                    try { icon.Dispose(); } catch { }
                }
            }
        }
    }
}
