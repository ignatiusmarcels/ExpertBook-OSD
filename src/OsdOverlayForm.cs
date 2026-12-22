using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ExpertBookOSD
{
    /// <summary>
    /// Compact, minimalist, semi-transparent black-and-white rounded square OSD overlay
    /// inspired by classic Lenovo / Acer hardware OSDs, using a Win32 per-pixel alpha
    /// layered window (UpdateLayeredWindow):
    /// - Non-obstructive ~31% translucent dark glass tint so text behind the OSD stays readable while typing
    /// - Pure white vector glyph (~52x52 px) + 1-line white status label with crisp dark drop-shadows
    /// - Zero focus steal (WS_EX_NOACTIVATE + ShowWithoutActivation) &amp; 100% click-through (WS_EX_TRANSPARENT)
    /// - Snappy ~850ms hold + smooth 180ms cubic fade-out with immediate GDI+ bitmap release.
    /// </summary>
    public sealed class OsdOverlayForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_HIDE = 0;
        private const int HWND_TOPMOST = -1;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private const int ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        // Snappy non-intrusive timing: 65ms fade-in + 850ms hold + 180ms cubic fade-out
        private const double FadeInMs = 65.0;
        private const double HoldMs = 850.0;
        private const double FadeOutMs = 180.0;

        private static readonly Color PureWhite = Color.FromArgb(255, 255, 255, 255);
        private static readonly Color GlyphShadowColor = Color.FromArgb(155, 0, 0, 0);
        private static readonly Color TextShadowColor = Color.FromArgb(185, 0, 0, 0);

        private readonly Timer _animTimer;
        private Bitmap _cachedSurface;
        private Point _windowLocation;
        private DateTime _shownAtUtc;
        private byte _lastAlpha;
        private bool _isVisible;
        private static string _cachedFontFamily;
        private static readonly int WM_TASKBARCREATED = RegisterWindowMessage("TaskbarCreated");

        public event Action<int, IntPtr> PowerBroadcastReceived;
        public event EventHandler TaskbarCreated;

        public OsdOverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;

            _animTimer = new Timer();
            _animTimer.Interval = 16; // ~60 FPS only during active OSD display
            _animTimer.Tick += OnAnimationTick;

            // Ensure handle exists on UI thread without ever showing/activating
            CreateHandle();
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PowerStatusMonitor.WM_POWERBROADCAST)
            {
                Action<int, IntPtr> handler = PowerBroadcastReceived;
                if (handler != null)
                {
                    try { handler((int)m.WParam.ToInt64(), m.LParam); } catch { }
                }
            }
            else if (WM_TASKBARCREATED != 0 && m.Msg == WM_TASKBARCREATED)
            {
                EventHandler taskbarHandler = TaskbarCreated;
                if (taskbarHandler != null)
                {
                    try { taskbarHandler(this, EventArgs.Empty); } catch { }
                }
            }
            base.WndProc(ref m);
        }

        public void ShowMode(ThermalMode mode)
        {
            if (IsDisposed)
                return;

            string label;
            switch (mode)
            {
                case ThermalMode.Whisper:
                    label = "Whisper";
                    break;
                case ThermalMode.Performance:
                    label = "Performance";
                    break;
                case ThermalMode.Balanced:
                default:
                    label = "Standard";
                    break;
            }

            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawModeGlyph(g, rect, mode, col, false));
        }

        public void ShowBatteryCare(int limitPercent)
        {
            if (IsDisposed)
                return;

            bool is80 = (limitPercent == 80);
            int normalized = is80 ? 80 : 100;
            string label = is80 ? "Battery Care 80%" : "Full Capacity 100%";

            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawBatteryCareGlyph(g, rect, normalized, col));
        }

        public void ShowTouchpad(bool enabled)
        {
            if (IsDisposed)
                return;

            string label = enabled ? "Touchpad On" : "Touchpad Off";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawTouchpadGlyph(g, rect, enabled, col));
        }

        public void ShowKeyboardBacklight(bool enabled)
        {
            if (IsDisposed)
                return;

            string label = enabled ? "Backlight On" : "Backlight Off";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawKeyboardBacklightGlyph(g, rect, enabled, col));
        }

        public void ShowKeyboardBacklight(int level)
        {
            ShowKeyboardBacklight(level > 0);
        }

        public void ShowMicrophone(bool muted)
        {
            if (IsDisposed)
                return;

            string label = muted ? "Mic Muted" : "Mic Active";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawMicrophoneGlyph(g, rect, muted, col));
        }

        public void ShowCapsLock(bool isOn)
        {
            if (IsDisposed)
                return;

            string label = isOn ? "Caps Lock On" : "Caps Lock Off";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawCapsLockGlyph(g, rect, isOn, col));
        }

        public void ShowInsertMode(bool isOvertype)
        {
            if (IsDisposed)
                return;

            string label = isOvertype ? "Insert On" : "Insert Off";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawInsertModeGlyph(g, rect, isOvertype, col));
        }

        public void ShowFnLock(bool standardFKeysOn)
        {
            if (IsDisposed)
                return;

            string label = standardFKeysOn ? "Fn Lock On" : "Fn Lock Off";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawFnLockGlyph(g, rect, standardFKeysOn, col));
        }

        public void ShowPowerStatus(bool isPluggedIn, int batteryPercent, int batteryCareLimit)
        {
            if (IsDisposed)
                return;

            string label = isPluggedIn ? "Plugged In" : "On Battery";
            ShowSquareCard(
                label,
                (g, rect, col) => IconRenderer.DrawPowerStatusGlyph(g, rect, isPluggedIn, batteryPercent, col));
        }

        private delegate void MonochromeGlyphDrawer(Graphics g, RectangleF glyphBounds, Color color);

        private void ShowSquareCard(string label, MonochromeGlyphDrawer drawGlyph)
        {
            Bitmap surface = null;
            try
            {
                float scale = GetPrimaryDpiScale();
                surface = RenderSquareOsd(label, drawGlyph, scale);
                Bitmap toPresent = surface;
                surface = null;
                PresentSurface(toPresent, scale);
            }
            catch
            {
                if (surface != null)
                {
                    try { surface.Dispose(); } catch { }
                }
                HideSafe();
            }
        }

        private void PresentSurface(Bitmap surface, float scale)
        {
            if (surface == null)
            {
                HideSafe();
                return;
            }

            Screen screen = Screen.PrimaryScreen;
            if (screen == null)
            {
                Screen[] all = Screen.AllScreens;
                if (all != null && all.Length > 0)
                {
                    screen = all[0];
                }
            }
            if (screen == null)
            {
                try { surface.Dispose(); } catch { }
                HideSafe();
                return;
            }

            DisposeSurface();
            _cachedSurface = surface;

            Rectangle work = screen.WorkingArea;

            // Centered horizontally in lower-middle screen area, well clear of taskbar
            int bottomMargin = (int)Math.Round(96 * scale);
            int x = work.Left + (work.Width - _cachedSurface.Width) / 2;
            int y = work.Bottom - _cachedSurface.Height - bottomMargin;
            _windowLocation = new Point(x, y);

            bool alreadyVisible = _isVisible && _lastAlpha > 150;
            _shownAtUtc = alreadyVisible
                ? DateTime.UtcNow.AddMilliseconds(-FadeInMs) // Instant update in-place when rapidly toggling
                : DateTime.UtcNow;

            byte initialAlpha = alreadyVisible ? (byte)255 : (byte)45;
            ApplyLayeredBitmap(initialAlpha);

            if (!_isVisible)
            {
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
                _isVisible = true;
            }

            SetWindowPos(Handle, (IntPtr)HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

            if (!_animTimer.Enabled)
            {
                _animTimer.Start();
            }
        }

        private void OnAnimationTick(object sender, EventArgs e)
        {
            try
            {
                if (IsDisposed || _cachedSurface == null)
                {
                    HideSafe();
                    return;
                }

                double elapsed = (DateTime.UtcNow - _shownAtUtc).TotalMilliseconds;
                double total = FadeInMs + HoldMs + FadeOutMs;

                if (elapsed >= total)
                {
                    HideSafe();
                    return;
                }

                byte alpha;
                if (elapsed < FadeInMs)
                {
                    double t = Math.Max(0.0, Math.Min(1.0, elapsed / FadeInMs));
                    double eased = 1.0 - (1.0 - t) * (1.0 - t);
                    alpha = (byte)Math.Round(255.0 * eased);
                }
                else if (elapsed < FadeInMs + HoldMs)
                {
                    alpha = 255;
                }
                else
                {
                    double t = (elapsed - FadeInMs - HoldMs) / FadeOutMs;
                    t = Math.Max(0.0, Math.Min(1.0, t));
                    double inv = 1.0 - t;
                    alpha = (byte)Math.Round(255.0 * (inv * inv * inv));
                }

                if (alpha != _lastAlpha)
                {
                    ApplyLayeredBitmap(alpha);
                }
            }
            catch
            {
                HideSafe();
            }
        }

        public void HideSafe()
        {
            try
            {
                HideOverlay();
            }
            catch
            {
            }
        }

        private void HideOverlay()
        {
            try { _animTimer.Stop(); } catch { }
            _isVisible = false;
            _lastAlpha = 0;

            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    ShowWindow(Handle, SW_HIDE);
                }
            }
            catch
            {
            }

            // Immediately release the GDI+ ARGB surface bitmap when hidden to keep Working Set minimal
            try { DisposeSurface(); } catch { }
        }

        private Bitmap RenderSquareOsd(string label, MonochromeGlyphDrawer drawGlyph, float scale)
        {
            string fontFamily = GetPreferredUiFontFamily();
            int outerPad = (int)Math.Round(6 * scale);
            int squareSide = (int)Math.Round(132 * scale);
            int cardW = squareSide;
            int cardH = squareSide;

            using (Font labelFont = new Font(fontFamily, 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                Size measured = TextRenderer.MeasureText(label ?? string.Empty, labelFont);
                int minNeededW = measured.Width + (int)Math.Ceiling(18f * scale);
                if (minNeededW > cardW)
                {
                    cardW = minNeededW;
                }

                int totalW = cardW + outerPad * 2;
                int totalH = cardH + outerPad * 2;
                float radius = 16f * scale;
                RectangleF cardRect = new RectangleF(outerPad, outerPad, cardW, cardH);

                Bitmap bmp = new Bitmap(totalW, totalH, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    // 1. Subtle 1px dark outer hairline so the white border stays crisp even over pure #FFFFFF windows
                    RectangleF outerHairlineRect = new RectangleF(
                        cardRect.X - 0.8f * scale,
                        cardRect.Y - 0.8f * scale,
                        cardRect.Width + 1.6f * scale,
                        cardRect.Height + 1.6f * scale);
                    using (GraphicsPath outerPath = IconRenderer.CreateRoundedRect(outerHairlineRect, radius + 0.8f * scale))
                    using (Pen outerDarkPen = new Pen(Color.FromArgb(72, 0, 0, 0), Math.Max(1f, 1.0f * scale)))
                    {
                        g.DrawPath(outerDarkPen, outerPath);
                    }

                    // 2. Semi-transparent dark tint (~31% opacity) + crisp 1.25px semi-transparent white border
                    using (GraphicsPath cardPath = IconRenderer.CreateRoundedRect(cardRect, radius))
                    using (SolidBrush tintBrush = new SolidBrush(Color.FromArgb(80, 14, 14, 16)))
                    {
                        g.FillPath(tintBrush, cardPath);

                        float borderInset = 0.65f * scale;
                        RectangleF borderRect = new RectangleF(
                            cardRect.X + borderInset,
                            cardRect.Y + borderInset,
                            cardRect.Width - borderInset * 2f,
                            cardRect.Height - borderInset * 2f);
                        using (GraphicsPath borderPath = IconRenderer.CreateRoundedRect(borderRect, Math.Max(2f, radius - borderInset)))
                        using (Pen whiteBorderPen = new Pen(Color.FromArgb(145, 255, 255, 255), Math.Max(1.1f, 1.25f * scale)))
                        {
                            g.DrawPath(whiteBorderPen, borderPath);
                        }
                    }

                    // 3. Large centered pure-white vector glyph (~52x52 px) with subtle dark drop-shadow for contrast
                    float glyphSize = 52f * scale;
                    float glyphX = cardRect.X + (cardRect.Width - glyphSize) * 0.5f;
                    float glyphY = cardRect.Y + 23f * scale;
                    RectangleF glyphRect = new RectangleF(glyphX, glyphY, glyphSize, glyphSize);

                    if (drawGlyph != null)
                    {
                        float shOff = Math.Max(1.0f, 1.25f * scale);
                        RectangleF shadowRect = new RectangleF(glyphRect.X + shOff * 0.65f, glyphRect.Y + shOff, glyphRect.Width, glyphRect.Height);
                        drawGlyph(g, shadowRect, GlyphShadowColor);
                        drawGlyph(g, glyphRect, PureWhite);
                    }

                    // 4. Short centered 1-line white status label with subtle dark drop-shadow
                    if (!string.IsNullOrEmpty(label))
                    {
                        RectangleF textRect = new RectangleF(
                            cardRect.X + 6f * scale,
                            cardRect.Y + 86f * scale,
                            cardRect.Width - 12f * scale,
                            28f * scale);

                        float tOff = Math.Max(1.0f, 1.15f * scale);
                        RectangleF shadowTextRect = new RectangleF(
                            textRect.X + tOff * 0.65f,
                            textRect.Y + tOff,
                            textRect.Width,
                            textRect.Height);

                        using (StringFormat sf = new StringFormat())
                        using (SolidBrush shadowBrush = new SolidBrush(TextShadowColor))
                        using (SolidBrush whiteBrush = new SolidBrush(PureWhite))
                        {
                            sf.Alignment = StringAlignment.Center;
                            sf.LineAlignment = StringAlignment.Center;
                            sf.FormatFlags = StringFormatFlags.NoWrap;

                            g.DrawString(label, labelFont, shadowBrush, shadowTextRect, sf);
                            g.DrawString(label, labelFont, whiteBrush, textRect, sf);
                        }
                    }
                }

                return bmp;
            }
        }

        private static string GetPreferredUiFontFamily()
        {
            if (_cachedFontFamily != null)
                return _cachedFontFamily;

            try
            {
                using (Font test = new Font("Segoe UI Variable Display", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
                {
                    if (string.Equals(test.Name, "Segoe UI Variable Display", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedFontFamily = "Segoe UI Variable Display";
                        return _cachedFontFamily;
                    }
                }
            }
            catch
            {
            }

            _cachedFontFamily = "Segoe UI";
            return _cachedFontFamily;
        }

        private float GetPrimaryDpiScale()
        {
            try
            {
                uint dpi = GetDpiForWindow(Handle);
                if (dpi >= 96 && dpi <= 480)
                    return dpi / 96.0f;
            }
            catch
            {
            }

            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                return Math.Max(1.0f, g.DpiX / 96.0f);
            }
        }

        private void ApplyLayeredBitmap(byte masterAlpha)
        {
            if (_cachedSurface == null || !IsHandleCreated || IsDisposed)
                return;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;

            try
            {
                if (screenDc == IntPtr.Zero || memDc == IntPtr.Zero)
                {
                    HideSafe();
                    return;
                }

                hBitmap = _cachedSurface.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                SIZE size = new SIZE(_cachedSurface.Width, _cachedSurface.Height);
                POINT pointSource = new POINT(0, 0);
                POINT topPos = new POINT(_windowLocation.X, _windowLocation.Y);

                BLENDFUNCTION blend = new BLENDFUNCTION();
                blend.BlendOp = AC_SRC_OVER;
                blend.BlendFlags = 0;
                blend.SourceConstantAlpha = masterAlpha;
                blend.AlphaFormat = AC_SRC_ALPHA;

                UpdateLayeredWindow(
                    Handle,
                    screenDc,
                    ref topPos,
                    ref size,
                    memDc,
                    ref pointSource,
                    0,
                    ref blend,
                    ULW_ALPHA);

                _lastAlpha = masterAlpha;
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero)
                    SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero)
                    DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero)
                    DeleteDC(memDc);
                if (screenDc != IntPtr.Zero)
                    ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void DisposeSurface()
        {
            if (_cachedSurface != null)
            {
                _cachedSurface.Dispose();
                _cachedSurface = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
                DisposeSurface();
            }
            base.Dispose(disposing);
        }

        #region Win32 Native Interop

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
            public POINT(int x, int y) { X = x; Y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int CX;
            public int CY;
            public SIZE(int cx, int cy) { CX = cx; CY = cy; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd,
            IntPtr hdcDst,
            ref POINT pptDst,
            ref SIZE psize,
            IntPtr hdcSrc,
            ref POINT pptSrc,
            uint crKey,
            ref BLENDFUNCTION pblend,
            uint dwFlags);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string lpString);

        #endregion
    }
}
