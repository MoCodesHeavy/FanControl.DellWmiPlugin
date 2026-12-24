using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>One speed the plugin can put a fan at.</summary>
    internal sealed class FanLevel
    {
        /// <summary>The stage to set. For a held level, the slower of its two neighbours.</summary>
        public int Stage;
        public float Rpm;
        /// <summary>The stage number the BIOS reports back while this level runs.</summary>
        public int ReadsAs;

        /// <summary>True for a speed between two stages, caught by <see cref="SpeedHold"/>.</summary>
        public bool Held;
        public int HighStage;
        public float LowRpm;
        public float HighRpm;
        public float Aim;
        public int BiosSeconds;

        /// <summary>True for a range of speeds between two stages, kept by <see cref="SpeedGlide"/>. Rpm is its middle.</summary>
        public bool Smooth;
        public float MinRpm;
        public float MaxRpm;
        public FanMotion Motion;
    }

    /// <summary>The speeds of one fan, slowest first, and which curve percentage gives which.</summary>
    internal sealed class LevelPlan
    {
        private const float EdgeShare = 0.1f;

        public readonly IReadOnlyList<FanLevel> Levels;
        /// <summary>Limits[i] is the highest percentage that still gives Levels[i]; one shorter than Levels.</summary>
        public readonly IReadOnlyList<float> Limits;

        private LevelPlan(List<FanLevel> levels, List<float> limits = null)
        {
            Levels = levels;
            Limits = limits ?? levels.Zip(levels.Skip(1), (a, b) => (a.Smooth ? a.MaxRpm : b.Smooth ? b.MinRpm : (a.Rpm + b.Rpm) / 2) / levels[levels.Count - 1].Rpm * 100).ToList();
        }

        /// <summary>True if the speeds were measured on this laptop, rather than listed by its BIOS.</summary>
        public bool Measured { get; private set; }

        /// <summary>True if there is any idea of how fast each level is.</summary>
        public bool KnowsSpeeds => Top.Rpm > 0;

        public FanLevel Top => Levels[Levels.Count - 1];

        public FanLevel Pick(float percent)
        {
            int i = 0;
            while (i < Limits.Count && percent > Limits[i])
                i++;
            return Levels[i];
        }

        /// <summary>The speed a percentage asks of a smooth level.</summary>
        public float AimFor(float percent, FanLevel level) => Math.Max(level.MinRpm, Math.Min(level.MaxRpm, percent / 100 * Top.Rpm));

        /// <summary>The next faster level that is a real stage.</summary>
        public FanLevel StageAbove(FanLevel level) => Levels.FirstOrDefault(l => !l.Held && !l.Smooth && l.Rpm > level.Rpm) ?? Top;

        /// <summary>Which percentages give which level: from, to, level.</summary>
        public IEnumerable<(float From, float To, FanLevel Level)> Ranges() =>
            Levels.Select((l, i) => (i == 0 ? 0 : Limits[i - 1], i < Limits.Count ? Limits[i] : 100, l));

        /// <summary>The percentages that make a difference, slowest first: one per fixed speed, small steps through a smooth range.</summary>
        public IReadOnlyList<int> Choices()
        {
            var choices = new List<int>();
            foreach (var (from, to, level) in Ranges())
            {
                // Half a percent away from the limits, as FanControl may round.
                int least = (int)Math.Ceiling(from + 0.5f), most = (int)Math.Floor(to - 0.5f);
                if (level.Smooth)
                    for (int p = least; p <= most; p += 2)
                        choices.Add(p);
                else if (from <= 0)
                    choices.Add(0);
                else if (to >= 100)
                    choices.Add(100);
                else
                    choices.Add(least > most ? (int)Math.Round((from + to) / 2) : Math.Max(least, Math.Min(most, (int)Math.Round(PercentOf(level.Rpm) ?? (from + to) / 2))));
            }
            return choices.Distinct().ToList();
        }

        /// <summary>The speed a percentage gives, as a share of the fastest.</summary>
        public float AirAt(float percent)
        {
            var level = Pick(percent);
            if (Top.Rpm > 0)
                return (level.Smooth ? AimFor(percent, level) : level.Rpm) / Top.Rpm;
            return Levels.ToList().IndexOf(level) / (float)(Levels.Count - 1);
        }

        /// <summary>For example "off below 19%, 2500 RPM to 56%, 4900 RPM to 87%, 6600 RPM above".</summary>
        public string Describe()
        {
            var parts = Ranges().Select(r =>
            {
                Func<float, string> rpm = v => (Math.Round(v / 50) * 50).ToString("0", CultureInfo.InvariantCulture) + " RPM";
                string to = Math.Round(r.To).ToString("0", CultureInfo.InvariantCulture) + "%";
                if (r.Level.Smooth)
                    return "smoothly up to " + rpm(r.Level.MaxRpm) + " at " + to;
                string speed = r.Level.Rpm < 1 ? "off" : (r.Level.Held ? "about " : "") + rpm(r.Level.Rpm);
                return r.To >= 100 ? speed + " above" : r.From <= 0 ? speed + " below " + to : speed + " to " + to;
            });
            return string.Join(", ", parts);
        }

        public float? PercentOf(float? rpm) => Top.Rpm > 0 && rpm.HasValue ? Math.Min(100, 100 * rpm.Value / Top.Rpm) : (float?)null;

        /// <summary>What v1.0 did on every laptop: stages 0 to 2 at their listed speeds, or in equal thirds.</summary>
        public static LevelPlan Unscanned(FanChannel fan)
        {
            bool listed = fan.NominalRpm != null && fan.NominalRpm[FanHardware.AssumedTopStage] > 0;
            var levels = Enumerable.Range(0, FanHardware.AssumedTopStage + 1)
                .Select(s => new FanLevel { Stage = s, ReadsAs = s, Rpm = listed ? fan.NominalRpm[s] : 0 }).ToList();
            return new LevelPlan(levels, listed ? null : new List<float> { 33.33f, 66.66f });
        }

        /// <summary>The plan a scan supports, or null if the fan did not follow the stages.</summary>
        /// <param name="smooth">False leaves out smooth levels, for a user who no longer wants them.</param>
        public static LevelPlan From(FanScan scan, bool smooth = true)
        {
            var verdicts = scan.Verdicts();
            var levels = scan.Stages.Where((s, i) => verdicts[i] == Verdict.Level)
                .Select(s => new FanLevel { Stage = s.Stage, ReadsAs = s.State ?? s.Stage, Rpm = s.Measured.Value }).ToList();
            if (levels.Count < 2)
                return null;

            levels.Insert(0, new FanLevel { Stage = 0, ReadsAs = 0, Rpm = 0 });
            var between = scan.Holds.Find(h => h.Judge(scan) == Verdict.Level);
            if (between != null)
            {
                levels.Add(new FanLevel
                {
                    Held = true,
                    Stage = between.Low,
                    HighStage = between.High,
                    Rpm = between.Held.Value,
                    LowRpm = scan.Stage(between.Low).Measured.Value,
                    HighRpm = scan.Stage(between.High).Measured.Value,
                    Aim = between.Aimed,
                    BiosSeconds = between.BiosSeconds,
                });
            }
            foreach (var (lowStage, highStage, motion) in scan.SmoothGaps().Where(g => smooth))
            {
                // Close to a stage, the stage itself does the same without any switching.
                int i = levels.FindIndex(l => l.Stage == lowStage && !l.Held);
                if (i < 1 || i + 1 >= levels.Count || levels[i + 1].Stage != highStage || levels[i + 1].Held)
                    continue;
                float low = levels[i].Rpm, gap = levels[i + 1].Rpm - low;
                levels.Insert(i + 1, new FanLevel
                {
                    Smooth = true,
                    Stage = lowStage,
                    HighStage = highStage,
                    LowRpm = low,
                    HighRpm = low + gap,
                    Rpm = low + gap / 2,
                    MinRpm = low + EdgeShare * gap,
                    MaxRpm = low + (1 - EdgeShare) * gap,
                    Motion = motion,
                });
            }
            return new LevelPlan(levels.OrderBy(l => l.Rpm).ToList()) { Measured = true };
        }
    }
}
