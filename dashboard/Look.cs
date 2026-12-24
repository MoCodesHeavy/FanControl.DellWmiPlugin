using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace FanControl.DellWmiPlugin.Dashboard
{
    /// <summary>
    /// The colours. Only two things have one: heat and air. Power, which causes the one and calls for the other, is grey.
    /// </summary>
    internal static class Look
    {
        private const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        public static bool DarkApps => IsDark("AppsUseLightTheme");
        public static bool DarkTaskbar => IsDark("SystemUsesLightTheme");

        private static bool IsDark(string name)
        {
            try { return Registry.GetValue(Personalize, name, 1) is int light && light == 0; }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is System.IO.IOException) { return false; }
        }

        public static void Apply(ResourceDictionary to) => Apply(to, DarkApps);

        public static void Apply(ResourceDictionary to, bool dark)
        {
            if (SystemParameters.HighContrast)
                Set(to, SystemColors.WindowColor, SystemColors.WindowColor, SystemColors.WindowColor, SystemColors.WindowTextColor, SystemColors.WindowTextColor, SystemColors.WindowTextColor,
                    SystemColors.HotTrackColor, SystemColors.HighlightColor, SystemColors.WindowTextColor, SystemColors.HighlightTextColor);
            else if (dark)
                Set(to, C(0x1B232C), C(0x121920), C(0x1D2731), C(0xE9EEF2), C(0xA6B4C0), C(0x33404C), C(0xF5814B), C(0x5AA5F2), C(0x9FB0BF), C(0x0E151B));
            else
                Set(to, C(0xEEF2F5), C(0xFFFFFF), C(0xEDF3F8), C(0x14202B), C(0x51606D), C(0xD3DCE3), C(0xD4511E), C(0x1F6FCC), C(0x5A6B7A), C(0xFFFFFF));
        }

        private static void Set(ResourceDictionary to, Color page, Color strip, Color future, Color ink, Color soft, Color rule, Color heat, Color air, Color power, Color onAir)
        {
            to["Page"] = Brush(page);
            to["Strip"] = Brush(strip);
            to["Future"] = Brush(future);
            to["Ink"] = Brush(ink);
            to["Soft"] = Brush(soft);
            to["Rule"] = Brush(rule);
            to["Heat"] = Brush(heat);
            to["Air"] = Brush(air);
            to["Power"] = Brush(power);
            to["OnAir"] = Brush(onAir);
        }

        private static Color C(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        private static SolidColorBrush Brush(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }
    }
}
