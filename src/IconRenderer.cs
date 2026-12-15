using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ExpertBookOSD
{
    /// <summary>
    /// Procedural vector renderer for DPI-crisp monochrome/accent tray icons
    /// and high-DPI Windows 11 OSD glyphs (zero external image dependencies).
    /// </summary>
    public static class IconRenderer
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static bool IsSystemLightTaskbar()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("SystemUsesLightTheme");
                        if (val != null && Convert.ToInt32(val) == 1)
                            return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static Icon CreateTrayIcon(ThermalMode mode, bool lightTaskbar)
        {
            Size sysSize = SystemInformation.SmallIconSize;
            int size = Math.Max(16, Math.Min(64, sysSize.Width));
            if (size < 32)
                size = 32; // Render at >=32px for crisp vector detail on 100%/125%/150% DPI taskbars

            Color fg = lightTaskbar
                ? Color.FromArgb(255, 28, 28, 30)
                : Color.FromArgb(255, 246, 246, 248);

            Color accent = ThermalModeInfo.FromMode(mode).AccentColor;

            using (Bitmap bmp = new Bitmap(size, size))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    float pad = size * 0.08f;
                    RectangleF bounds = new RectangleF(pad, pad, size - pad * 2f, size - pad * 2f);
                    DrawModeGlyph(g, bounds, mode, fg, true);

                    // Subtle 22% bottom-right accent indicator dot so active profile is recognizable at a glance
                    float dotD = Math.Max(5f, size * 0.25f);
                    float dotX = size - dotD - 0.5f;
                    float dotY = size - dotD - 0.5f;

                    Color cutout = lightTaskbar
                        ? Color.FromArgb(220, 240, 240, 240)
                        : Color.FromArgb(220, 24, 24, 28);

                    using (SolidBrush cutBrush = new SolidBrush(cutout))
                    {
                        g.FillEllipse(cutBrush, dotX - 1.2f, dotY - 1.2f, dotD + 2.4f, dotD + 2.4f);
                    }
                    using (SolidBrush dotBrush = new SolidBrush(accent))
                    {
                        g.FillEllipse(dotBrush, dotX, dotY, dotD, dotD);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    return (Icon)Icon.FromHandle(hIcon).Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        /// <summary>
        /// Creates a multi-purpose executable/window icon.
        /// </summary>
        public static void WriteIcoFile(string outputPath)
        {
            using (Bitmap bmp = new Bitmap(64, 64))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    using (GraphicsPath bgPath = CreateRoundedRect(new RectangleF(4, 4, 56, 56), 14f))
                    using (LinearGradientBrush bgBrush = new LinearGradientBrush(
                        new RectangleF(4, 4, 56, 56),
                        Color.FromArgb(255, 36, 40, 48),
                        Color.FromArgb(255, 20, 22, 27),
                        LinearGradientMode.Vertical))
                    using (Pen borderPen = new Pen(Color.FromArgb(90, 255, 255, 255), 1.5f))
                    {
                        g.FillPath(bgBrush, bgPath);
                        g.DrawPath(borderPen, bgPath);
                    }

                    DrawModeGlyph(g, new RectangleF(14, 14, 36, 36), ThermalMode.Balanced, Color.FromArgb(255, 96, 205, 255), false);
                }

                // Write clean PNG-compressed Vista+ .ico container (64x64 32bpp)
                using (System.IO.MemoryStream pngMs = new System.IO.MemoryStream())
                {
                    bmp.Save(pngMs, System.Drawing.Imaging.ImageFormat.Png);
                    byte[] pngBytes = pngMs.ToArray();

                    using (System.IO.FileStream fs = new System.IO.FileStream(outputPath, System.IO.FileMode.Create, System.IO.FileAccess.Write))
                    using (System.IO.BinaryWriter bw = new System.IO.BinaryWriter(fs))
                    {
                        bw.Write((ushort)0); // Reserved
                        bw.Write((ushort)1); // Type: 1 = ICO
                        bw.Write((ushort)1); // Count: 1 image

                        bw.Write((byte)64);  // Width
                        bw.Write((byte)64);  // Height
                        bw.Write((byte)0);   // Palette
                        bw.Write((byte)0);   // Reserved
                        bw.Write((ushort)1); // Color planes
                        bw.Write((ushort)32);// Bits per pixel
                        bw.Write((uint)pngBytes.Length);
                        bw.Write((uint)22);  // Offset (6 + 16)
                        bw.Write(pngBytes);
                    }
                }
            }
        }

        public static void DrawModeGlyph(Graphics g, RectangleF rect, ThermalMode mode, Color color, bool isSmallTray)
        {
            switch (mode)
            {
                case ThermalMode.Whisper:
                    DrawWhisperLeaf(g, rect, color, isSmallTray);
                    break;
                case ThermalMode.Performance:
                    DrawPerformanceBolt(g, rect, color, isSmallTray);
                    break;
                case ThermalMode.Balanced:
                default:
                    DrawStandardAutoSnow(g, rect, color, isSmallTray);
                    break;
            }
        }

        private static void DrawStandardAutoSnow(Graphics g, RectangleF r, Color color, bool small)
        {
            float x = r.X;
            float y = r.Y;
            float w = r.Width;
            float h = r.Height;

            if (small)
            {
                // Compact tray layout: full-width crisp vector "AUTO" across center + 3 surrounding snowflakes
                // (bottom-right kept clear for the tray icon's accent indicator dot)
                RectangleF wordRect = new RectangleF(x + w * 0.02f, y + h * 0.34f, w * 0.96f, h * 0.31f);
                float wordStroke = Math.Max(1.65f, w * 0.068f);
                DrawVectorAutoWord(g, wordRect, color, wordStroke);

                float flakeStroke = Math.Max(1.3f, w * 0.052f);
                DrawSnowflake(g, x + w * 0.25f, y + h * 0.15f, w * 0.135f, color, flakeStroke, false);
                DrawSnowflake(g, x + w * 0.76f, y + h * 0.15f, w * 0.135f, color, flakeStroke, false);
                DrawSnowflake(g, x + w * 0.35f, y + h * 0.84f, w * 0.135f, color, flakeStroke, false);
                return;
            }

            // Full OSD / App Icon layout: rounded "AUTO" center badge surrounded by 6-point crystal snowflakes
            RectangleF badgeRect = new RectangleF(x + w * 0.06f, y + h * 0.34f, w * 0.88f, h * 0.32f);
            float badgeRadius = badgeRect.Height * 0.36f;
            float borderStroke = Math.Max(1.5f, w * 0.042f);

            using (GraphicsPath badgePath = CreateRoundedRect(badgeRect, badgeRadius))
            using (Pen borderPen = new Pen(color, borderStroke))
            {
                if (color.R > 64)
                {
                    using (SolidBrush badgeFill = new SolidBrush(Color.FromArgb(30, color)))
                    {
                        g.FillPath(badgeFill, badgePath);
                    }
                }
                g.DrawPath(borderPen, badgePath);
            }

            RectangleF textRect = new RectangleF(
                badgeRect.X + badgeRect.Width * 0.11f,
                badgeRect.Y + badgeRect.Height * 0.22f,
                badgeRect.Width * 0.78f,
                badgeRect.Height * 0.56f);
            float letterStroke = Math.Max(1.6f, w * 0.046f);
            DrawVectorAutoWord(g, textRect, color, letterStroke);

            // Surrounding snowflake ornaments (top & bottom crystal cluster framing the AUTO badge)
            float mainFlakeStroke = Math.Max(1.25f, w * 0.034f);
            float miniFlakeStroke = Math.Max(1.1f, w * 0.028f);

            // Upper snowflakes
            DrawSnowflake(g, x + w * 0.22f, y + h * 0.16f, w * 0.118f, color, mainFlakeStroke, true);
            DrawSnowflake(g, x + w * 0.52f, y + h * 0.12f, w * 0.072f, color, miniFlakeStroke, false);
            DrawSnowflake(g, x + w * 0.80f, y + h * 0.16f, w * 0.102f, color, mainFlakeStroke, true);

            // Lower snowflakes
            DrawSnowflake(g, x + w * 0.20f, y + h * 0.84f, w * 0.102f, color, mainFlakeStroke, true);
            DrawSnowflake(g, x + w * 0.48f, y + h * 0.88f, w * 0.072f, color, miniFlakeStroke, false);
            DrawSnowflake(g, x + w * 0.78f, y + h * 0.84f, w * 0.118f, color, mainFlakeStroke, true);
        }

        private static void DrawVectorAutoWord(Graphics g, RectangleF rect, Color color, float stroke)
        {
            float gap = rect.Width * 0.075f;
            float charW = (rect.Width - gap * 3f) / 4f;
            float top = rect.Y;
            float bot = rect.Bottom;
            float h = rect.Height;

            using (Pen pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                // 1. 'A'
                float ax = rect.X;
                PointF[] aLegs = new PointF[]
                {
                    new PointF(ax, bot),
                    new PointF(ax + charW * 0.5f, top),
                    new PointF(ax + charW, bot)
                };
                g.DrawLines(pen, aLegs);
                float aBarY = top + h * 0.66f;
                g.DrawLine(pen, ax + charW * 0.18f, aBarY, ax + charW * 0.82f, aBarY);

                // 2. 'U'
                float ux = ax + charW + gap;
                float uArcH = Math.Min(h * 0.72f, charW);
                float uStraightBot = bot - uArcH * 0.5f;
                g.DrawLine(pen, ux, top, ux, uStraightBot);
                g.DrawLine(pen, ux + charW, top, ux + charW, uStraightBot);
                g.DrawArc(pen, new RectangleF(ux, bot - uArcH, charW, uArcH), 0f, 180f);

                // 3. 'T'
                float tx = ux + charW + gap;
                float tMid = tx + charW * 0.5f;
                g.DrawLine(pen, tx, top, tx + charW, top);
                g.DrawLine(pen, tMid, top, tMid, bot);

                // 4. 'O'
                float ox = tx + charW + gap;
                RectangleF oRect = new RectangleF(ox, top, charW, h);
                using (GraphicsPath oPath = CreateRoundedRect(oRect, Math.Min(charW, h) * 0.48f))
                {
                    g.DrawPath(pen, oPath);
                }
            }
        }

        private static void DrawSnowflake(
            Graphics g,
            float cx,
            float cy,
            float radius,
            Color color,
            float stroke,
            bool drawBranches)
        {
            using (Pen pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                for (int i = 0; i < 6; i++)
                {
                    double angleRad = (i * 60.0 - 90.0) * Math.PI / 180.0;
                    float dx = (float)Math.Cos(angleRad);
                    float dy = (float)Math.Sin(angleRad);

                    g.DrawLine(pen, cx, cy, cx + dx * radius, cy + dy * radius);

                    if (drawBranches && radius >= 4.2f)
                    {
                        float bx = cx + dx * (radius * 0.56f);
                        float by = cy + dy * (radius * 0.56f);
                        float branchLen = radius * 0.36f;

                        double leftRad = ((i * 60.0 - 90.0) - 48.0) * Math.PI / 180.0;
                        double rightRad = ((i * 60.0 - 90.0) + 48.0) * Math.PI / 180.0;

                        g.DrawLine(pen, bx, by,
                            bx + (float)Math.Cos(leftRad) * branchLen,
                            by + (float)Math.Sin(leftRad) * branchLen);
                        g.DrawLine(pen, bx, by,
                            bx + (float)Math.Cos(rightRad) * branchLen,
                            by + (float)Math.Sin(rightRad) * branchLen);
                    }
                }
            }
        }

        private static void DrawWhisperLeaf(Graphics g, RectangleF r, Color color, bool small)
        {
            // Power-saving botanical leaf silhouette tilted from bottom-left base to top-right apex,
            // with petiole stem and central midrib vein (+ delicate side veins at full OSD size).
            float x = r.X;
            float y = r.Y;
            float w = r.Width;
            float h = r.Height;

            float stroke = Math.Max(1.8f, w * (small ? 0.095f : 0.076f));

            PointF basePt = new PointF(x + w * 0.21f, y + h * 0.79f);
            PointF tipPt = new PointF(x + w * 0.89f, y + h * 0.11f);

            using (GraphicsPath leafPath = new GraphicsPath())
            using (Pen outlinePen = new Pen(color, stroke))
            {
                outlinePen.StartCap = LineCap.Round;
                outlinePen.EndCap = LineCap.Round;
                outlinePen.LineJoin = LineJoin.Round;

                // Upper-left convex arch -> pointed leaf apex -> lower-right rounded belly -> base
                leafPath.AddBezier(
                    basePt,
                    new PointF(x + w * 0.11f, y + h * 0.35f),
                    new PointF(x + w * 0.45f, y + h * 0.10f),
                    tipPt);
                leafPath.AddBezier(
                    tipPt,
                    new PointF(x + w * 0.90f, y + h * 0.55f),
                    new PointF(x + w * 0.65f, y + h * 0.89f),
                    basePt);
                leafPath.CloseFigure();

                if (!small && color.R > 64)
                {
                    using (SolidBrush glowFill = new SolidBrush(Color.FromArgb(34, color)))
                    {
                        g.FillPath(glowFill, leafPath);
                    }
                }

                g.DrawPath(outlinePen, leafPath);

                // Petiole stem extending out bottom-left + curved central midrib vein inside leaf
                using (Pen veinPen = new Pen(color, stroke * (small ? 0.90f : 0.86f)))
                {
                    veinPen.StartCap = LineCap.Round;
                    veinPen.EndCap = LineCap.Round;

                    g.DrawBezier(
                        veinPen,
                        new PointF(x + w * 0.09f, y + h * 0.91f),
                        new PointF(x + w * 0.24f, y + h * 0.76f),
                        new PointF(x + w * 0.48f, y + h * 0.53f),
                        new PointF(x + w * 0.72f, y + h * 0.28f));

                    if (!small)
                    {
                        using (Pen sideVeinPen = new Pen(color, stroke * 0.68f))
                        {
                            sideVeinPen.StartCap = LineCap.Round;
                            sideVeinPen.EndCap = LineCap.Round;

                            g.DrawLine(sideVeinPen,
                                x + w * 0.41f, y + h * 0.59f,
                                x + w * 0.35f, y + h * 0.37f);
                            g.DrawLine(sideVeinPen,
                                x + w * 0.50f, y + h * 0.50f,
                                x + w * 0.68f, y + h * 0.54f);
                        }
                    }
                }
            }
        }

        private static void DrawPerformanceBolt(Graphics g, RectangleF r, Color color, bool small)
        {
            float x = r.X;
            float y = r.Y;
            float w = r.Width;
            float h = r.Height;

            PointF[] pts = new PointF[]
            {
                new PointF(x + w * 0.57f, y + h * 0.04f),
                new PointF(x + w * 0.18f, y + h * 0.55f),
                new PointF(x + w * 0.47f, y + h * 0.55f),
                new PointF(x + w * 0.41f, y + h * 0.96f),
                new PointF(x + w * 0.82f, y + h * 0.43f),
                new PointF(x + w * 0.53f, y + h * 0.43f)
            };

            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddPolygon(pts);
                using (SolidBrush brush = new SolidBrush(color))
                {
                    g.FillPath(brush, path);
                }
            }
        }

        public static void DrawBatteryCareGlyph(Graphics g, RectangleF r, int limitPercent, Color color)
        {
            float stroke = Math.Max(1.8f, r.Width * 0.088f);
            float bodyW = r.Width * 0.80f;
            float bodyH = r.Height * 0.54f;
            float bodyX = r.X + r.Width * 0.04f;
            float bodyY = r.Y + (r.Height - bodyH) * 0.5f;
            float corner = Math.Max(2.2f, bodyH * 0.24f);

            RectangleF bodyRect = new RectangleF(bodyX, bodyY, bodyW, bodyH);

            // Positive battery terminal nub on right
            float nubW = Math.Max(2.0f, r.Width * 0.085f);
            float nubH = bodyH * 0.42f;
            float nubX = bodyRect.Right + stroke * 0.45f;
            float nubY = bodyY + (bodyH - nubH) * 0.5f;
            RectangleF nubRect = new RectangleF(nubX, nubY, nubW, nubH);

            using (GraphicsPath bodyPath = CreateRoundedRect(bodyRect, corner))
            using (Pen outlinePen = new Pen(color, stroke))
            using (SolidBrush fillBrush = new SolidBrush(color))
            {
                g.DrawPath(outlinePen, bodyPath);

                using (GraphicsPath nubPath = CreateRoundedRect(nubRect, nubW * 0.45f))
                {
                    g.FillPath(fillBrush, nubPath);
                }

                // Inner charge level bar (80% cap vs 100% full)
                float pad = stroke * 1.35f;
                float maxInnerW = Math.Max(2f, bodyRect.Width - pad * 2f);
                float innerH = Math.Max(2f, bodyRect.Height - pad * 2f);
                float ratio = (limitPercent == 80) ? 0.76f : 1.0f;
                float fillW = maxInnerW * ratio;

                RectangleF fillRect = new RectangleF(
                    bodyRect.X + pad,
                    bodyRect.Y + pad,
                    fillW,
                    innerH);

                using (GraphicsPath fillPath = CreateRoundedRect(fillRect, Math.Max(1.5f, corner * 0.55f)))
                {
                    g.FillPath(fillBrush, fillPath);
                }

                if (limitPercent == 80)
                {
                    // Subtle remaining-20% reserved cap indicator line
                    float capX = bodyRect.X + pad + maxInnerW * 0.86f;
                    using (Pen capPen = new Pen(Color.FromArgb(130, color), Math.Max(1.2f, stroke * 0.7f)))
                    {
                        capPen.StartCap = LineCap.Round;
                        capPen.EndCap = LineCap.Round;
                        g.DrawLine(capPen, capX, bodyRect.Y + pad * 1.15f, capX, bodyRect.Bottom - pad * 1.15f);
                    }
                }
            }
        }

        public static void DrawTouchpadGlyph(Graphics g, RectangleF r, bool enabled, Color color)
        {
            float stroke = Math.Max(1.7f, r.Width * 0.085f);
            float padW = r.Width * 0.88f;
            float padH = r.Height * 0.72f;
            float padX = r.X + (r.Width - padW) * 0.5f;
            float padY = r.Y + (r.Height - padH) * 0.5f;
            float corner = Math.Max(2.5f, padH * 0.22f);

            RectangleF padRect = new RectangleF(padX, padY, padW, padH);

            using (GraphicsPath padPath = CreateRoundedRect(padRect, corner))
            using (Pen pen = new Pen(color, stroke))
            using (Pen innerPen = new Pen(Color.FromArgb(enabled ? 195 : 140, color), Math.Max(1.3f, stroke * 0.78f)))
            {
                pen.LineJoin = LineJoin.Round;
                if (enabled && color.R > 64)
                {
                    using (SolidBrush subtleFill = new SolidBrush(Color.FromArgb(32, color)))
                    {
                        g.FillPath(subtleFill, padPath);
                    }
                }

                g.DrawPath(pen, padPath);

                // Precision touchpad lower click-zone divider + center split
                float divY = padY + padH * 0.68f;
                float midX = padX + padW * 0.5f;
                g.DrawLine(innerPen, padX + stroke * 0.6f, divY, padRect.Right - stroke * 0.6f, divY);
                g.DrawLine(innerPen, midX, divY, midX, padRect.Bottom - stroke * 0.6f);
            }

            if (!enabled)
            {
                DrawSlashOverlay(g, r, color, stroke);
            }
        }

        public static void DrawKeyboardBacklightGlyph(Graphics g, RectangleF r, bool enabled, Color color)
        {
            float stroke = Math.Max(1.7f, r.Width * 0.085f);
            float cx = r.X + r.Width * 0.5f;

            // Lower keyboard keycap silhouette
            float keyW = r.Width * 0.82f;
            float keyH = r.Height * 0.30f;
            float keyX = cx - keyW * 0.5f;
            float keyY = r.Y + r.Height * 0.60f;
            RectangleF keyRect = new RectangleF(keyX, keyY, keyW, keyH);
            float corner = Math.Max(2.0f, keyH * 0.36f);

            using (GraphicsPath keyPath = CreateRoundedRect(keyRect, corner))
            using (Pen keyPen = new Pen(color, stroke))
            {
                if (enabled && color.R > 64)
                {
                    using (SolidBrush glowBrush = new SolidBrush(Color.FromArgb(56, color)))
                    {
                        g.FillPath(glowBrush, keyPath);
                    }
                }
                g.DrawPath(keyPen, keyPath);

                // Subtle bottom undercarriage glow bar
                float baseY = r.Bottom - stroke * 0.45f;
                using (Pen basePen = new Pen(Color.FromArgb(enabled ? 215 : 95, color), Math.Max(1.3f, stroke * 0.78f)))
                {
                    basePen.StartCap = LineCap.Round;
                    basePen.EndCap = LineCap.Round;
                    g.DrawLine(basePen, cx - keyW * 0.34f, baseY, cx + keyW * 0.34f, baseY);
                }
            }

            // Radiant upward light rays (5 bright rays when On, 3 dim unlit ticks when Off)
            float rayOriginY = keyY - r.Height * 0.10f;
            float[] anglesDeg = new float[] { -46f, -23f, 0f, 23f, 46f };

            for (int i = 0; i < anglesDeg.Length; i++)
            {
                if (!enabled && (i == 0 || i == 4))
                    continue;

                float len = (enabled ? 0.34f : 0.21f) * r.Height;
                if (i == 0 || i == 4)
                    len *= 0.84f;

                double rad = anglesDeg[i] * Math.PI / 180.0;
                float sin = (float)Math.Sin(rad);
                float cos = (float)Math.Cos(rad);

                float startDist = r.Height * 0.04f;
                float x1 = cx + sin * startDist;
                float y1 = rayOriginY - cos * startDist;
                float x2 = cx + sin * (startDist + len);
                float y2 = rayOriginY - cos * (startDist + len);

                int alpha = enabled ? 255 : 65;
                using (Pen rayPen = new Pen(Color.FromArgb(alpha, color), stroke * (enabled ? 0.95f : 0.80f)))
                {
                    rayPen.StartCap = LineCap.Round;
                    rayPen.EndCap = LineCap.Round;
                    g.DrawLine(rayPen, x1, y1, x2, y2);
                }
            }
        }

        public static void DrawMicrophoneGlyph(Graphics g, RectangleF r, bool muted, Color color)
        {
            float stroke = Math.Max(1.7f, r.Width * 0.085f);
            float cx = r.X + r.Width * 0.5f;

            float capW = r.Width * 0.32f;
            float capH = r.Height * 0.48f;
            float capX = cx - capW * 0.5f;
            float capY = r.Y + r.Height * 0.06f;
            RectangleF capRect = new RectangleF(capX, capY, capW, capH);

            using (GraphicsPath capPath = CreateRoundedRect(capRect, capW * 0.5f))
            using (Pen pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                if (!muted)
                {
                    using (SolidBrush fill = new SolidBrush(color))
                    {
                        g.FillPath(fill, capPath);
                    }
                }
                else
                {
                    g.DrawPath(pen, capPath);
                }

                // U-shaped pickup cradle arc
                float cradleW = r.Width * 0.58f;
                float cradleH = r.Height * 0.48f;
                RectangleF cradleRect = new RectangleF(
                    cx - cradleW * 0.5f,
                    r.Y + r.Height * 0.24f,
                    cradleW,
                    cradleH);
                g.DrawArc(pen, cradleRect, 0f, 180f);

                // Stem + stand foot
                float stemTop = cradleRect.Bottom;
                float footY = r.Bottom - r.Height * 0.07f;
                g.DrawLine(pen, cx, stemTop, cx, footY);

                float footHalf = r.Width * 0.18f;
                g.DrawLine(pen, cx - footHalf, footY, cx + footHalf, footY);
            }

            if (muted)
            {
                DrawSlashOverlay(g, r, color, stroke);
            }
        }

        public static void DrawCapsLockGlyph(Graphics g, RectangleF r, bool isOn, Color color)
        {
            float stroke = Math.Max(1.8f, r.Width * 0.072f);
            float cx = r.X + r.Width * 0.50f;

            // Classic Lenovo/Acer style Padlock-'A' glyph:
            // Rounded padlock body in lower 56% + closed/open shackle arch at top + bold geometric 'A' inside
            float bodyW = r.Width * 0.72f;
            float bodyH = r.Height * 0.54f;
            float bodyX = cx - bodyW * 0.5f;
            float bodyY = r.Y + r.Height * 0.40f;
            RectangleF bodyRect = new RectangleF(bodyX, bodyY, bodyW, bodyH);
            float corner = Math.Max(2.8f, bodyW * 0.18f);

            using (GraphicsPath bodyPath = CreateRoundedRect(bodyRect, corner))
            using (Pen pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                if (isOn && color.R > 128)
                {
                    using (SolidBrush fill = new SolidBrush(Color.FromArgb(30, color)))
                    {
                        g.FillPath(fill, bodyPath);
                    }
                }
                g.DrawPath(pen, bodyPath);

                // Top padlock shackle (closed when Caps Lock On, raised/unlocked when Caps Lock Off)
                float shW = bodyW * 0.52f;
                float shX = cx - shW * 0.5f;
                if (isOn)
                {
                    float shArcH = shW;
                    float shTopY = r.Y + r.Height * 0.09f;
                    RectangleF archRect = new RectangleF(shX, shTopY, shW, shArcH);
                    float legTop = shTopY + shArcH * 0.5f;
                    g.DrawArc(pen, archRect, 180f, 180f);
                    g.DrawLine(pen, shX, legTop, shX, bodyY);
                    g.DrawLine(pen, shX + shW, legTop, shX + shW, bodyY);
                }
                else
                {
                    float shArcH = shW * 0.96f;
                    float shTopY = r.Y + r.Height * 0.04f;
                    RectangleF archRect = new RectangleF(shX, shTopY, shW, shArcH);
                    float legTop = shTopY + shArcH * 0.5f;
                    g.DrawArc(pen, archRect, 180f, 180f);
                    // Right leg anchored to padlock body, left leg lifted clear to show unlocked state
                    g.DrawLine(pen, shX + shW, legTop, shX + shW, bodyY);
                    g.DrawLine(pen, shX, legTop, shX, bodyY - r.Height * 0.09f);
                }

                // Crisp uppercase 'A' centered inside padlock body
                float aTop = bodyY + bodyH * 0.20f;
                float aBot = bodyY + bodyH * 0.81f;
                float aHalfW = bodyW * 0.23f;
                float barY = bodyY + bodyH * 0.60f;
                float barHalfW = aHalfW * 0.66f;

                using (Pen aPen = new Pen(color, stroke * 0.96f))
                {
                    aPen.StartCap = LineCap.Round;
                    aPen.EndCap = LineCap.Round;
                    aPen.LineJoin = LineJoin.Round;

                    PointF[] legs = new PointF[]
                    {
                        new PointF(cx - aHalfW, aBot),
                        new PointF(cx, aTop),
                        new PointF(cx + aHalfW, aBot)
                    };
                    g.DrawLines(aPen, legs);
                    g.DrawLine(aPen, cx - barHalfW, barY, cx + barHalfW, barY);
                }
            }
        }

        public static void DrawInsertModeGlyph(Graphics g, RectangleF r, bool isOvertype, Color color)
        {
            float stroke = Math.Max(1.8f, r.Width * 0.088f);
            float x = r.X;
            float y = r.Y;
            float w = r.Width;
            float h = r.Height;

            if (isOvertype)
            {
                // Subtle preceding text bars on left + solid active Overtype block cursor on right
                using (Pen textPen = new Pen(Color.FromArgb(120, color), stroke * 0.85f))
                {
                    textPen.StartCap = LineCap.Round;
                    textPen.EndCap = LineCap.Round;
                    g.DrawLine(textPen, x + w * 0.10f, y + h * 0.35f, x + w * 0.34f, y + h * 0.35f);
                    g.DrawLine(textPen, x + w * 0.10f, y + h * 0.63f, x + w * 0.34f, y + h * 0.63f);
                }

                RectangleF blockRect = new RectangleF(x + w * 0.44f, y + h * 0.16f, w * 0.44f, h * 0.68f);
                using (GraphicsPath blockPath = CreateRoundedRect(blockRect, Math.Max(2.0f, blockRect.Width * 0.22f)))
                using (Pen border = new Pen(color, stroke))
                {
                    if (color.R > 64)
                    {
                        using (SolidBrush fill = new SolidBrush(Color.FromArgb(72, color)))
                        {
                            g.FillPath(fill, blockPath);
                        }
                    }
                    g.DrawPath(border, blockPath);
                }
            }
            else
            {
                // Classic I-beam insertion caret between two subtle text lines
                float cx = x + w * 0.50f;
                float topY = y + h * 0.14f;
                float botY = y + h * 0.86f;
                float serifHalf = w * 0.16f;

                using (Pen textPen = new Pen(Color.FromArgb(110, color), stroke * 0.82f))
                using (Pen caretPen = new Pen(color, stroke * 1.05f))
                {
                    textPen.StartCap = LineCap.Round;
                    textPen.EndCap = LineCap.Round;
                    caretPen.StartCap = LineCap.Round;
                    caretPen.EndCap = LineCap.Round;

                    g.DrawLine(textPen, x + w * 0.08f, y + h * 0.50f, cx - w * 0.14f, y + h * 0.50f);
                    g.DrawLine(textPen, cx + w * 0.14f, y + h * 0.50f, x + w * 0.92f, y + h * 0.50f);

                    g.DrawLine(caretPen, cx, topY, cx, botY);
                    g.DrawLine(caretPen, cx - serifHalf, topY, cx + serifHalf, topY);
                    g.DrawLine(caretPen, cx - serifHalf, botY, cx + serifHalf, botY);
                }
            }
        }

        public static void DrawFnLockGlyph(Graphics g, RectangleF r, bool standardFKeysOn, Color color)
        {
            float stroke = Math.Max(1.65f, r.Width * 0.082f);
            float keyW = r.Width * 0.90f;
            float keyH = r.Height * 0.76f;
            float keyX = r.X + (r.Width - keyW) * 0.5f;
            float keyY = r.Y + (r.Height - keyH) * 0.5f;
            RectangleF keyRect = new RectangleF(keyX, keyY, keyW, keyH);
            float corner = Math.Max(2.5f, keyH * 0.22f);

            using (GraphicsPath keyPath = CreateRoundedRect(keyRect, corner))
            using (Pen pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                if (standardFKeysOn && color.R > 64)
                {
                    using (SolidBrush bgFill = new SolidBrush(Color.FromArgb(34, color)))
                    {
                        g.FillPath(bgFill, keyPath);
                    }
                }
                g.DrawPath(pen, keyPath);

                // Geometric 'F' glyph on left half of keycap
                float fx = keyX + keyW * 0.21f;
                float fyTop = keyY + keyH * 0.27f;
                float fyBot = keyY + keyH * 0.73f;
                float fMidY = keyY + keyH * 0.49f;
                g.DrawLine(pen, fx, fyTop, fx, fyBot);
                g.DrawLine(pen, fx, fyTop, fx + keyW * 0.22f, fyTop);
                g.DrawLine(pen, fx, fMidY, fx + keyW * 0.17f, fMidY);

                // Mini padlock on right half of keycap (locked = F1-F12 standard, unlocked = hotkeys)
                float lockW = keyW * 0.27f;
                float lockH = keyH * 0.27f;
                float lockX = keyX + keyW * 0.56f;
                float lockY = keyY + keyH * 0.48f;
                RectangleF lockBody = new RectangleF(lockX, lockY, lockW, lockH);

                using (GraphicsPath lockPath = CreateRoundedRect(lockBody, Math.Max(1.2f, lockW * 0.22f)))
                using (Pen shacklePen = new Pen(color, Math.Max(1.35f, stroke * 0.78f)))
                {
                    shacklePen.StartCap = LineCap.Round;
                    shacklePen.EndCap = LineCap.Round;

                    if (standardFKeysOn)
                    {
                        using (SolidBrush lockFill = new SolidBrush(color))
                        {
                            g.FillPath(lockFill, lockPath);
                        }

                        float shW = lockW * 0.64f;
                        float shH = lockH * 0.85f;
                        RectangleF shRect = new RectangleF(
                            lockX + (lockW - shW) * 0.5f,
                            lockY - shH * 0.58f,
                            shW,
                            shH);
                        g.DrawArc(shacklePen, shRect, 180f, 180f);
                    }
                    else
                    {
                        g.DrawPath(shacklePen, lockPath);

                        // Raised open shackle on left side
                        float shW = lockW * 0.64f;
                        float shH = lockH * 0.85f;
                        RectangleF shRect = new RectangleF(
                            lockX + (lockW - shW) * 0.5f,
                            lockY - shH * 0.82f,
                            shW,
                            shH);
                        g.DrawArc(shacklePen, shRect, 195f, 165f);
                        g.DrawLine(shacklePen, shRect.Right, shRect.Y + shH * 0.5f, shRect.Right, lockY);
                    }
                }
            }
        }

        public static void DrawPowerStatusGlyph(Graphics g, RectangleF r, bool isPluggedIn, int batteryPercent, Color color)
        {
            float stroke = Math.Max(1.75f, r.Width * 0.086f);

            if (isPluggedIn)
            {
                // Crisp upward two-prong AC power plug silhouette + inner lightning accent
                float cx = r.X + r.Width * 0.50f;
                float prongOffset = r.Width * 0.155f;
                float prongTop = r.Y + r.Height * 0.07f;
                float collarY = r.Y + r.Height * 0.30f;

                float bodyW = r.Width * 0.60f;
                float bodyH = r.Height * 0.39f;
                RectangleF bodyRect = new RectangleF(cx - bodyW * 0.5f, collarY, bodyW, bodyH);
                float bodyCorner = Math.Max(2.6f, bodyW * 0.28f);

                using (Pen pen = new Pen(color, stroke))
                using (GraphicsPath bodyPath = CreateRoundedRect(bodyRect, bodyCorner))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;

                    // Prongs
                    g.DrawLine(pen, cx - prongOffset, prongTop, cx - prongOffset, collarY);
                    g.DrawLine(pen, cx + prongOffset, prongTop, cx + prongOffset, collarY);

                    // Top collar rim
                    float rimHalf = bodyW * 0.56f;
                    g.DrawLine(pen, cx - rimHalf, collarY, cx + rimHalf, collarY);

                    // Plug housing
                    if (color.R > 64)
                    {
                        using (SolidBrush bodyFill = new SolidBrush(Color.FromArgb(42, color)))
                        {
                            g.FillPath(bodyFill, bodyPath);
                        }
                    }
                    g.DrawPath(pen, bodyPath);

                    // Mini centered lightning spark inside plug housing
                    float bx = cx;
                    float by = bodyRect.Y + bodyH * 0.50f;
                    float bw = bodyW * 0.34f;
                    float bh = bodyH * 0.60f;
                    PointF[] bolt = new PointF[]
                    {
                        new PointF(bx + bw * 0.14f, by - bh * 0.50f),
                        new PointF(bx - bw * 0.44f, by + bh * 0.06f),
                        new PointF(bx - bw * 0.02f, by + bh * 0.06f),
                        new PointF(bx - bw * 0.14f, by + bh * 0.50f),
                        new PointF(bx + bw * 0.44f, by - bh * 0.06f),
                        new PointF(bx + bw * 0.02f, by - bh * 0.06f)
                    };
                    using (SolidBrush boltBrush = new SolidBrush(color))
                    {
                        g.FillPolygon(boltBrush, bolt);
                    }

                    // Bottom power cord stem
                    g.DrawLine(pen, cx, bodyRect.Bottom, cx, r.Bottom - r.Height * 0.06f);
                }
            }
            else
            {
                // Clean proportional horizontal battery glyph for On Battery status
                float bodyW = r.Width * 0.80f;
                float bodyH = r.Height * 0.54f;
                float bodyX = r.X + r.Width * 0.04f;
                float bodyY = r.Y + (r.Height - bodyH) * 0.5f;
                float corner = Math.Max(2.2f, bodyH * 0.24f);

                RectangleF bodyRect = new RectangleF(bodyX, bodyY, bodyW, bodyH);

                float nubW = Math.Max(2.0f, r.Width * 0.085f);
                float nubH = bodyH * 0.42f;
                RectangleF nubRect = new RectangleF(
                    bodyRect.Right + stroke * 0.45f,
                    bodyY + (bodyH - nubH) * 0.5f,
                    nubW,
                    nubH);

                using (GraphicsPath bodyPath = CreateRoundedRect(bodyRect, corner))
                using (Pen outlinePen = new Pen(color, stroke))
                using (SolidBrush fillBrush = new SolidBrush(color))
                {
                    g.DrawPath(outlinePen, bodyPath);

                    using (GraphicsPath nubPath = CreateRoundedRect(nubRect, nubW * 0.45f))
                    {
                        g.FillPath(fillBrush, nubPath);
                    }

                    float pad = stroke * 1.35f;
                    float maxInnerW = Math.Max(2f, bodyRect.Width - pad * 2f);
                    float innerH = Math.Max(2f, bodyRect.Height - pad * 2f);

                    float ratio = (batteryPercent >= 0 && batteryPercent <= 100)
                        ? Math.Max(0.14f, Math.Min(1.0f, batteryPercent / 100.0f))
                        : 0.60f;
                    float fillW = maxInnerW * ratio;

                    RectangleF fillRect = new RectangleF(bodyRect.X + pad, bodyRect.Y + pad, fillW, innerH);
                    using (GraphicsPath fillPath = CreateRoundedRect(fillRect, Math.Max(1.5f, corner * 0.55f)))
                    {
                        g.FillPath(fillBrush, fillPath);
                    }
                }
            }
        }

        private static void DrawSlashOverlay(Graphics g, RectangleF r, Color color, float stroke)
        {
            float x1 = r.X + r.Width * 0.13f;
            float y1 = r.Y + r.Height * 0.13f;
            float x2 = r.Right - r.Width * 0.13f;
            float y2 = r.Bottom - r.Height * 0.13f;

            // When drawing the dark drop-shadow pass (color.R == 0), skip extra halo so shadow stays clean
            if (color.R > 64)
            {
                using (Pen haloPen = new Pen(Color.FromArgb(135, 0, 0, 0), stroke * 1.95f))
                {
                    haloPen.StartCap = LineCap.Round;
                    haloPen.EndCap = LineCap.Round;
                    g.DrawLine(haloPen, x1, y1, x2, y2);
                }
            }

            using (Pen slashPen = new Pen(color, stroke * 1.05f))
            {
                slashPen.StartCap = LineCap.Round;
                slashPen.EndCap = LineCap.Round;
                g.DrawLine(slashPen, x1, y1, x2, y2);
            }
        }

        public static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = radius * 2f;
            if (d > bounds.Width) d = bounds.Width;
            if (d > bounds.Height) d = bounds.Height;

            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
