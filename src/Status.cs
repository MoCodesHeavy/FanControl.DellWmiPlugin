using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Who decides how fast the fans turn.</summary>
    internal enum Pick
    {
        /// <summary>FanControl's curve, as without the dashboard.</summary>
        Curve,
        Quiet, Balanced, Cool, Ultra,
        /// <summary>Everything the fans have.</summary>
        Full,
    }

    /// <summary>
    /// What is going on right now. The plugin sends it to the dashboard once a second, as one line of text. Both are built
    /// from this same file.
    /// </summary>
    internal sealed class Status
    {
        private const string Title = "Dell WMI status 1";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        internal sealed class Fan
        {
            public int Number;
            public float? Rpm, TopRpm;
            /// <summary>What it is asked for.</summary>
            public float? Percent;
        }

        internal sealed class Part
        {
            public string Name;
            public float Temp;
        }

        public const int AheadStep = 5; // seconds

        public string Model = "";
        /// <summary>Of the processor, in °C.</summary>
        public float? Temp;
        /// <summary>The temperatures to expect in 5, 10, 15... seconds; empty if nobody can tell.</summary>
        public List<float> Ahead = new List<float>();
        public float? Watts;
        /// <summary>The temperature that the mode in charge aims for; null if there is none.</summary>
        public float? Target;
        public List<Fan> Fans = new List<Fan>();
        /// <summary>Everything but the processor.</summary>
        public List<Part> Parts = new List<Part>();

        /// <summary>Who decides at this moment, and what the user has picked for good.</summary>
        public Pick Pick, Always;
        /// <summary>Null if battery makes no difference.</summary>
        public Pick? Battery;
        /// <summary>The autopilot that FanControl's own curve passes on, as far as anybody can tell.</summary>
        public Pick? CurveFollows;
        /// <summary>How long a pick for a while still lasts; 0 if there is none.</summary>
        public int SecondsLeft;
        public bool OnBattery;
        /// <summary>Of the battery, in percent.</summary>
        public int? Charge;
        /// <summary>True if the autopilots work on this laptop.</summary>
        public bool HasModes;
        /// <summary>True while FanControl leaves all fans to the BIOS, so that no pick has an effect.</summary>
        public bool Idle;
        /// <summary>True once it knows this laptop well enough to look ahead.</summary>
        public bool Learned;
        /// <summary>By how many percent it cools worse than in its best week; null while there is too little to compare.</summary>
        public int? CoolingWorse;
        public int CoolingDaysMissing;
        /// <summary>A sentence for people.</summary>
        public string Why = "";

        public string Write()
        {
            var cells = new List<string> { Title };
            Action<string, string> add = (name, value) => { if (!string.IsNullOrEmpty(value)) cells.Add(name + "=" + value); };
            add("model", OneLine(Model));
            add("temp", N(Temp));
            add("ahead", string.Join(",", Ahead.Select(a => N(a))));
            add("watts", N(Watts));
            add("target", N(Target));
            foreach (var f in Fans)
                add("fan", f.Number.ToString(Inv) + ":" + N(f.Rpm) + ":" + N(f.TopRpm) + ":" + N(f.Percent));
            foreach (var p in Parts)
                add("part", N(p.Temp) + ":" + OneLine(p.Name));
            add("pick", Pick.ToString());
            add("always", Always.ToString());
            add("battery", Battery?.ToString());
            add("follows", CurveFollows?.ToString());
            add("left", SecondsLeft.ToString(Inv));
            add("unplugged", OnBattery ? "yes" : null);
            add("charge", Charge?.ToString(Inv));
            add("modes", HasModes ? "yes" : null);
            add("idle", Idle ? "yes" : null);
            add("learned", Learned ? "yes" : null);
            add("worse", CoolingWorse?.ToString(Inv));
            add("days", CoolingDaysMissing.ToString(Inv));
            add("why", OneLine(Why));
            return string.Join("\t", cells);
        }

        /// <summary>Null if the line is something else. Leaves out what it can't make sense of.</summary>
        public static Status Parse(string line)
        {
            var cells = (line ?? "").Split('\t');
            if (cells[0] != Title)
                return null;
            var s = new Status();
            foreach (string cell in cells.Skip(1))
            {
                int at = cell.IndexOf('=');
                if (at < 1)
                    continue;
                string value = cell.Substring(at + 1);
                switch (cell.Substring(0, at))
                {
                    case "model": s.Model = value; break;
                    case "temp": s.Temp = Number(value); break;
                    case "ahead":
                        var ahead = value.Split(',').Select(Number).ToList();
                        if (ahead.All(a => a.HasValue))
                            s.Ahead = ahead.Select(a => a.Value).ToList();
                        break;
                    case "watts": s.Watts = Number(value); break;
                    case "target": s.Target = Number(value); break;
                    case "fan":
                        var f = value.Split(':');
                        if (f.Length == 4 && Number(f[0]).HasValue)
                            s.Fans.Add(new Fan { Number = (int)Number(f[0]).Value, Rpm = Number(f[1]), TopRpm = Number(f[2]), Percent = Number(f[3]) });
                        break;
                    case "part":
                        int colon = value.IndexOf(':');
                        if (colon > 0 && Number(value.Substring(0, colon)).HasValue)
                            s.Parts.Add(new Part { Temp = Number(value.Substring(0, colon)).Value, Name = value.Substring(colon + 1) });
                        break;
                    case "pick": s.Pick = PickFrom(value) ?? Pick.Curve; break;
                    case "always": s.Always = PickFrom(value) ?? Pick.Curve; break;
                    case "battery": s.Battery = PickFrom(value); break;
                    case "follows": s.CurveFollows = PickFrom(value); break;
                    case "left": s.SecondsLeft = (int)(Number(value) ?? 0); break;
                    case "unplugged": s.OnBattery = value == "yes"; break;
                    case "charge": s.Charge = (int?)Number(value); break;
                    case "modes": s.HasModes = value == "yes"; break;
                    case "idle": s.Idle = value == "yes"; break;
                    case "learned": s.Learned = value == "yes"; break;
                    case "worse": s.CoolingWorse = (int?)Number(value); break;
                    case "days": s.CoolingDaysMissing = (int)(Number(value) ?? 0); break;
                    case "why": s.Why = value; break;
                }
            }
            return s;
        }

        /// <summary>Only the names count, although .NET would take numbers for a pick as well.</summary>
        internal static Pick? PickFrom(string name)
        {
            foreach (Pick p in Enum.GetValues(typeof(Pick)))
                if (p.ToString() == name)
                    return p;
            return null;
        }

        private static string OneLine(string text) => Regex.Replace(text ?? "", @"\s+", " ").Trim();
        private static string N(float? value) => value?.ToString("0.##", Inv) ?? "";

        private static float? Number(string text)
        {
            float value;
            return float.TryParse(text, NumberStyles.Float, Inv, out value) && Math.Abs(value) < 1e6 ? value : (float?)null;
        }
    }
}
