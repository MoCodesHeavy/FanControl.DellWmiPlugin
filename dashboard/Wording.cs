using System;
using System.Globalization;
using System.Linq;

namespace FanControl.DellWmiPlugin.Dashboard
{
    /// <summary>Everything the dashboard says that depends on what is going on.</summary>
    internal static class Wording
    {
        private const float Steady = 3;             // °C
        private const int Noticeable = 10, Dusty = 35; // percent
        private const int LongestTip = 63;          // Windows allows no more
        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

        public static string Headline(Status s)
        {
            if (!s.Temp.HasValue)
                return "No temperature reading";
            string now = Degrees(s.Temp.Value);
            if (s.Ahead.Count == 0)
                return now;
            float soon = s.Ahead[s.Ahead.Count - 1], change = soon - s.Temp.Value;
            return change >= Steady ? now + ", heading for " + Degrees(soon) : change <= -Steady ? now + ", cooling down to " + Degrees(soon) : now + " and steady";
        }

        public static string FanSpeed(Status s)
        {
            if (s.Fans.Count == 0)
                return "No fan";
            var known = s.Fans.Where(f => f.Rpm.HasValue).Select(f => f.Rpm.Value).ToList();
            if (known.Count == 0)
                return "No reading";
            if (known.All(r => r < 1))
                return "Off";
            var each = known.Select(r => r < 1 ? "Off" : Math.Round(r).ToString("N0", English)).ToList();
            return (each.Count == 1 ? each[0] : string.Join(", ", each.Take(each.Count - 1)) + " and " + each[each.Count - 1]) + " RPM";
        }

        public static string Power(float? watts) => watts.HasValue ? watts.Value.ToString(watts < 10 ? "0.0" : "0", English) + " W" : "Not reported";
        public static string Degrees(float temp) => Math.Round(temp).ToString("0", English) + " °C";

        public static string About(Pick pick, Pick? follows)
        {
            switch (pick)
            {
                case Pick.Quiet: return "Least noise. Up to about 80 °C, and the fan is often off.";
                case Pick.Balanced: return "For most people. Keeps the processor below about 70 °C.";
                case Pick.Cool: return "Keeps the processor below about 60 °C. The fan runs most of the time.";
                case Pick.Ultra: return "As cool as the fan can keep it. Loud, and the fan never stops.";
                default: return "The curve you set in FanControl decides." + (follows.HasValue ? " It follows " + follows + "." : "");
            }
        }

        /// <summary>The line below the modes, for the one that is picked there.</summary>
        public static string UnderModes(Status s, Pick always)
        {
            if (s.Idle)
                return "To use these, switch on the fan's control in FanControl.";
            if (!s.HasModes)
                return "This laptop doesn't say how warm its processor is, so there is only your curve.";
            if (s.SecondsLeft > 0)
                return "On hold until the time below is up.";
            if (s.OnBattery && s.Battery.HasValue)
                return "On hold while the laptop runs on battery.";
            return About(always, s.CurveFollows);
        }

        public static string TemperatureLabel(Status s) => "Processor temperature" + (s.Target.HasValue ? ", aiming for " + Degrees(s.Target.Value) : "");

        /// <summary>Everything else that has a sensor. Many BIOSes don't say what most of them belong to.</summary>
        public static string Others(Status s)
        {
            var nameless = s.Parts.Where(p => p.Name.StartsWith("Other part")).Select(p => p.Temp).ToList();
            var all = s.Parts.Where(p => nameless.Count < 2 || !p.Name.StartsWith("Other part")).Select(p => p.Name + " " + Degrees(p.Temp)).ToList();
            if (nameless.Count > 1)
            {
                string low = Degrees(nameless.Min()), high = Degrees(nameless.Max());
                all.Add("Other parts " + (low == high ? high : low.Substring(0, low.IndexOf(' ')) + " to " + high));
            }
            if (s.Charge.HasValue)
                all.Add("Battery " + s.Charge + "%");
            return string.Join("    ", all);
        }

        public static string TimeLeft(int seconds) => seconds / 60 + ":" + (seconds % 60).ToString("00", English);

        public static string Brief(Status s) => (s.Pick == Pick.Full ? "Full speed" : s.Pick.ToString()) + " for another " + TimeLeft(s.SecondsLeft);

        public static string Cooling(Status s)
        {
            if (s.CoolingWorse.HasValue)
                return s.CoolingWorse < Noticeable ? "Cooling is as good as in its best week."
                    : "Cooling is " + s.CoolingWorse + "% worse than in its best week." + (s.CoolingWorse >= Dusty ? " Dust is the usual reason." : "");
            if (!s.Watts.HasValue || s.CoolingDaysMissing == 0)
                return "";
            return "The dust check starts after " + s.CoolingDaysMissing + " more day" + (s.CoolingDaysMissing == 1 ? "" : "s") + " of use.";
        }

        public static string SoFar(History h)
        {
            if (h.Hottest == null || h.Measured < 600)
                return "";
            double off = Math.Round(100 * h.ShareOff);
            return "Since FanControl started: at most " + Degrees(h.Hottest.Value) + ", fan " + (off < 1 ? "always on." : off > 99 ? "always off." : "off " + off.ToString("0", English) + "% of the time.");
        }

        /// <summary>For the icon next to the clock.</summary>
        public static string Tip(Status s)
        {
            if (!s.Temp.HasValue)
                return "Dell fans";
            string tip = Degrees(s.Temp.Value) + (s.Watts.HasValue ? ", " + Math.Round(s.Watts.Value).ToString("0", English) + " W" : "") + ", " + FanSpeed(s);
            return tip.Length <= LongestTip ? tip : tip.Substring(0, LongestTip - 1) + "…";
        }
    }
}
