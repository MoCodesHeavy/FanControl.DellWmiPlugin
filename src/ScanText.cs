using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// The scan as text. One format serves as save file, as the report users paste into an issue, and as a test
    /// case. Everything after "->" is a verdict for the reader; it is worked out again on load.
    /// </summary>
    internal static class ScanText
    {
        private const string Header = "Dell WMI fan scan, format 1";
        private const string RepeatsLine = "stages: repeated every 2 s, because the BIOS takes its fans back";
        private const int MaxRpm = 20000;
        private const int MaxStage = 6;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Write(ScanResult scan, bool trace = true)
        {
            var sb = new StringBuilder();
            Action<string> line = s => sb.Append(s).Append('\n');
            line(Header);
            line("model: " + OneLine(scan.Model));
            line("bios: " + OneLine(scan.Bios));
            line("plugin: " + OneLine(scan.Plugin));
            line("date: " + OneLine(scan.Date));
            line("bios switch: " + scan.Switch + (scan.SwitchAccepted ? " accepted" : " rejected"));
            if (scan.CallMilliseconds.HasValue)
                line("bios calls: " + scan.CallMilliseconds.Value.ToString(Inv) + " ms");
            if (scan.SmoothTested)
                line("smooth speeds: tested");
            if (scan.Repeats)
                line(RepeatsLine);

            foreach (var fan in scan.Fans)
            {
                line("");
                line("fan " + fan.Number.ToString(Inv));
                line("  bios control: " + Rpm(fan.BiosRpm));
                if (fan.BiosRpmHeld.HasValue)
                    line("  bios control, taken: " + Rpm(fan.BiosRpmHeld));
                var verdicts = fan.Verdicts();
                for (int i = 0; i < fan.Stages.Count; i++)
                {
                    var s = fan.Stages[i];
                    line("  stage " + s.Stage.ToString(Inv) + ": listed " + Rpm(s.Listed) + ", measured " + Rpm(s.Measured) +
                        ", reads " + (s.State.HasValue ? s.State.Value.ToString(Inv) : "?") + " -> " + Describe(verdicts[i]));
                }
                foreach (var b in fan.Holds)
                    line("  between " + b.Low.ToString(Inv) + " and " + b.High.ToString(Inv) + " after " + b.BiosSeconds.ToString(Inv) + " s of BIOS control: aimed " + Rpm(b.Aimed) + ", got " + Rpm(b.Held) +
                        " -> " + DescribeBetween(b.Judge(fan)));
                foreach (var g in fan.Glides)
                    line("  glide between " + g.Low.ToString(Inv) + " and " + g.High.ToString(Inv) + ": aimed " + Rpm(g.Aimed) + ", average " + Rpm(g.Average) + ", from " + Rpm(g.Lowest) + " to " + Rpm(g.Highest) +
                        ", lag " + (g.Motion != null ? Math.Round(g.Motion.Lag).ToString(Inv) : "?") + ", up " + Rpm(g.Motion?.Up) + ", down " + Rpm(g.Motion?.Down) + " -> " + DescribeGlide(g));
            }

            if (trace && scan.Trace.Count > 0)
            {
                line("");
                line("trace (second: rpm per fan)");
                foreach (var p in scan.Trace)
                {
                    if (p.Step != null)
                        line("  [" + p.Step + "]");
                    line("  " + p.Second.ToString(Inv) + ": " + string.Join(" ", p.Rpm.Select(r => Rpm(r))));
                }
            }
            return sb.ToString();
        }

        public static string Describe(Verdict verdict)
        {
            switch (verdict)
            {
                case Verdict.Off: return "off";
                case Verdict.Level: return "level";
                case Verdict.SameAsLower: return "same as a lower stage";
                case Verdict.HandsBack: return "hands back to BIOS";
                case Verdict.NoSpin: return "fan does not turn";
                default: return "not run";
            }
        }

        public static string DescribeBetween(Verdict verdict)
        {
            switch (verdict)
            {
                case Verdict.Level: return "level";
                case Verdict.HandsBack: return "BIOS keeps steering";
                default: return "not held";
            }
        }

        public static string DescribeGlide(GlideScan glide) => glide.Works ? "works" : glide.Followed ? "too uneven" : "does not follow";

        /// <summary>Reads a scan back. Throws <see cref="FormatException"/> on anything out of the ordinary.</summary>
        public static ScanResult Parse(string text)
        {
            var lines = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l != "" && !l.StartsWith("```")).ToList();
            if (lines.Count == 0 || lines[0] != Header)
                throw new FormatException("not a fan scan this version can read");

            var scan = new ScanResult();
            FanScan fan = null;
            bool trace = false;
            string step = null;
            foreach (string line in lines.Skip(1))
            {
                Match m;
                if (line.StartsWith("trace"))
                    trace = true;
                else if (trace && (m = Regex.Match(line, @"^\[(.+)\]$")).Success)
                    step = m.Groups[1].Value;
                else if (trace && (m = Regex.Match(line, @"^(\d{1,4}):((?: (?:\d{1,5}|\?)){1,8})$")).Success)
                {
                    scan.Trace.Add(new TracePoint
                    {
                        Second = Int(m.Groups[1]),
                        Step = step,
                        Rpm = m.Groups[2].Value.Trim().Split(' ').Select(OptionalRpm).ToArray(),
                    });
                    step = null;
                }
                else if ((m = Regex.Match(line, @"^model: ?(.*)$")).Success)
                    scan.Model = m.Groups[1].Value;
                else if ((m = Regex.Match(line, @"^bios: ?(.*)$")).Success)
                    scan.Bios = m.Groups[1].Value;
                else if ((m = Regex.Match(line, @"^plugin: ?(.*)$")).Success)
                    scan.Plugin = m.Groups[1].Value;
                else if ((m = Regex.Match(line, @"^date: ?(.*)$")).Success)
                    scan.Date = m.Groups[1].Value;
                else if ((m = Regex.Match(line, @"^bios switch: (\S+) (accepted|rejected)$")).Success)
                {
                    scan.Switch = m.Groups[1].Value;
                    scan.SwitchAccepted = m.Groups[2].Value == "accepted";
                }
                else if ((m = Regex.Match(line, @"^bios calls: (\d{1,5}) ms$")).Success)
                    scan.CallMilliseconds = Int(m.Groups[1]);
                else if (line == "smooth speeds: tested")
                    scan.SmoothTested = true;
                else if (line == RepeatsLine)
                    scan.Repeats = true;
                else if ((m = Regex.Match(line, @"^fan ([1-8])$")).Success && scan.Fans.All(f => f.Number != Int(m.Groups[1])))
                    scan.Fans.Add(fan = new FanScan { Number = Int(m.Groups[1]) });
                else if (fan != null && (m = Regex.Match(line, @"^bios control: (\S+)$")).Success)
                    fan.BiosRpm = OptionalRpm(m.Groups[1].Value);
                else if (fan != null && (m = Regex.Match(line, @"^bios control, taken: (\S+)$")).Success)
                    fan.BiosRpmHeld = OptionalRpm(m.Groups[1].Value);
                else if (fan != null && (m = Regex.Match(line, @"^stage (\d): listed (\S+), measured (\S+), reads (\d{1,3}|\?) ->")).Success
                    && Int(m.Groups[1]) == fan.Stages.Count && fan.Stages.Count <= MaxStage)
                {
                    fan.Stages.Add(new StageScan
                    {
                        Stage = Int(m.Groups[1]),
                        Listed = OptionalRpm(m.Groups[2].Value),
                        Measured = OptionalRpm(m.Groups[3].Value),
                        State = m.Groups[4].Value == "?" ? (int?)null : Int(m.Groups[4]),
                    });
                }
                else if (fan != null && (m = Regex.Match(line, @"^between (\d) and (\d) after ([0-5]) s of BIOS control: aimed (\d{1,5}), got (\S+) ->")).Success
                    && Int(m.Groups[1]) < Int(m.Groups[2]) && fan.Stage(Int(m.Groups[2]))?.Measured != null && fan.Stage(Int(m.Groups[1]))?.Measured != null)
                {
                    fan.Holds.Add(new BetweenScan
                    {
                        BiosSeconds = Int(m.Groups[3]),
                        Low = Int(m.Groups[1]),
                        High = Int(m.Groups[2]),
                        Aimed = OptionalRpm(m.Groups[4].Value).Value,
                        Held = OptionalRpm(m.Groups[5].Value),
                    });
                }
                else if (fan != null && scan.SmoothTested && (m = Regex.Match(line, @"^glide between (\d) and (\d): aimed (\d{1,5}), average (\S+), from (\S+) to (\S+), lag (\d|\?), up (\S+), down (\S+) ->")).Success
                    && Int(m.Groups[1]) < Int(m.Groups[2]) && fan.Stage(Int(m.Groups[2]))?.Measured != null && fan.Stage(Int(m.Groups[1]))?.Measured != null)
                {
                    int? lag = OptionalRpm(m.Groups[7].Value), up = OptionalRpm(m.Groups[8].Value), down = OptionalRpm(m.Groups[9].Value);
                    fan.Glides.Add(new GlideScan
                    {
                        Low = Int(m.Groups[1]),
                        High = Int(m.Groups[2]),
                        Aimed = OptionalRpm(m.Groups[3].Value).Value,
                        Average = OptionalRpm(m.Groups[4].Value),
                        Lowest = OptionalRpm(m.Groups[5].Value),
                        Highest = OptionalRpm(m.Groups[6].Value),
                        Motion = lag.HasValue && lag <= 6 && up > 0 && down > 0 ? new FanMotion { Lag = lag.Value, Up = up.Value, Down = down.Value } : null,
                    });
                }
                else
                    throw new FormatException("can't read the line \"" + line + "\"");
            }
            if (scan.Fans.Count == 0)
                throw new FormatException("no fans in it");
            // The scan stops looking for held speeds once gliding works, and the two would fight over the BIOS switch.
            if (scan.Fans.Any(f => f.SmoothGaps().Any()) && scan.Fans.Any(f => f.Holds.Count > 0))
                throw new FormatException("it has both smooth and held speeds");
            return scan;
        }

        private static int? OptionalRpm(string s)
        {
            if (s == "?")
                return null;
            int rpm;
            if (!int.TryParse(s, NumberStyles.None, Inv, out rpm) || rpm > MaxRpm)
                throw new FormatException("\"" + s + "\" is not a fan speed");
            return rpm;
        }

        private static int Int(Group g) => int.Parse(g.Value, NumberStyles.None, Inv);
        private static string Rpm(float? rpm) => rpm <= MaxRpm ? Math.Round(rpm.Value).ToString(Inv) : "?";
        public static string OneLine(string s) => Regex.Replace(s ?? "", @"[\p{C}\s]+", " ").Trim();
    }
}
