using System;
using System.Drawing;

namespace ExpertBookOSD
{
    /// <summary>
    /// Verified thermal / fan policy register mapping for ASUS ExpertBook B1402CBA (i3-1215U).
    /// Device ID: 0x00110019 via root\wmi -> AsusAtkWmi_WMNB.
    /// NOTE: Values 1 (Whisper) and 2 (Performance) are model-specific on ExpertBook B1402CBA
    /// and intentionally differ from ROG/Vivobook models. Do NOT alter this mapping.
    /// </summary>
    public enum ThermalMode : int
    {
        Balanced = 0,
        Whisper = 1,
        Performance = 2
    }

    public sealed class ThermalModeInfo
    {
        public ThermalMode Mode { get; private set; }
        public int RegisterValue { get { return (int)Mode; } }
        public string Name { get; private set; }
        public int ShortWatts { get; private set; }
        public string TrayLabel { get; private set; }
        public string OsdTitle { get; private set; }
        public string OsdSubtitle { get; private set; }
        public Color AccentColor { get; private set; }

        private ThermalModeInfo(
            ThermalMode mode,
            string name,
            int shortWatts,
            string trayLabel,
            string osdTitle,
            string osdSubtitle,
            Color accentColor)
        {
            Mode = mode;
            Name = name;
            ShortWatts = shortWatts;
            TrayLabel = trayLabel;
            OsdTitle = osdTitle;
            OsdSubtitle = osdSubtitle;
            AccentColor = accentColor;
        }

        public static readonly ThermalModeInfo Balanced = new ThermalModeInfo(
            ThermalMode.Balanced,
            "Balanced",
            15,
            "Balanced (15W)",
            "Balanced \u2022 15W",
            "Standard  \u00B7  15W PL1 / 55W PL2",
            Color.FromArgb(255, 96, 205, 255)   // Windows 11 sky blue
        );

        public static readonly ThermalModeInfo Whisper = new ThermalModeInfo(
            ThermalMode.Whisper,
            "Whisper",
            12,
            "Whisper (12W)",
            "Whisper \u2022 12W",
            "Quiet  \u00B7  12W PL1 / 15W PL2",
            Color.FromArgb(255, 108, 203, 95)   // Serene leaf green
        );

        public static readonly ThermalModeInfo Performance = new ThermalModeInfo(
            ThermalMode.Performance,
            "Performance",
            23,
            "Performance (23W)",
            "Performance \u2022 23W",
            "High Power  \u00B7  15\u201323W PL1 / 55W PL2",
            Color.FromArgb(255, 255, 139, 96)   // Warm turbo coral-amber
        );

        public static readonly ThermalModeInfo[] All = new ThermalModeInfo[]
        {
            Balanced,
            Whisper,
            Performance
        };

        public static bool IsValidValue(int value)
        {
            return value >= 0 && value <= 2;
        }

        public static ThermalModeInfo FromValue(int value)
        {
            switch (value)
            {
                case 0: return Balanced;
                case 1: return Whisper;
                case 2: return Performance;
                default: return Balanced;
            }
        }

        public static ThermalModeInfo FromMode(ThermalMode mode)
        {
            return FromValue((int)mode);
        }

        public static ThermalMode NextMode(ThermalMode current)
        {
            // Matches ASUS Fn+F cycle order: Balanced (0) -> Whisper (1) -> Performance (2) -> Balanced (0)
            int next = ((int)current + 1) % 3;
            return (ThermalMode)next;
        }
    }
}
