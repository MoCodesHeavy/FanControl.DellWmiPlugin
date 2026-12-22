using System;
using System.Collections.Generic;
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
    }

    /// <summary>The speeds of one fan, slowest first, and which curve percentage gives which.</summary>
    internal sealed class LevelPlan
    {
        public readonly IReadOnlyList<FanLevel> Levels;
        /// <summary>Limits[i] is the highest percentage that still gives Levels[i]; one shorter than Levels.</summary>
        public readonly IReadOnlyList<float> Limits;

        private LevelPlan(List<FanLevel> levels, List<float> limits = null)
        {
            Levels = levels;
            Limits = limits ?? levels.Zip(levels.Skip(1), (a, b) => (a.Rpm + b.Rpm) / 2 / levels[levels.Count - 1].Rpm * 100).ToList();
        }

        public FanLevel Top => Levels[Levels.Count - 1];

        public FanLevel Pick(float percent)
        {
            int i = 0;
            while (i < Limits.Count && percent > Limits[i])
                i++;
            return Levels[i];
        }

        /// <summary>The next faster level that is a real stage.</summary>
        public FanLevel StageAbove(FanLevel level) => Levels.FirstOrDefault(l => !l.Held && l.Rpm > level.Rpm) ?? Top;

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
        public static LevelPlan From(FanScan scan)
        {
            var verdicts = scan.Verdicts();
            var levels = scan.Stages.Where((s, i) => verdicts[i] == Verdict.Level)
                .Select(s => new FanLevel { Stage = s.Stage, ReadsAs = s.State ?? s.Stage, Rpm = s.Measured.Value }).ToList();
            if (levels.Count < 2)
                return null;

            levels.Insert(0, new FanLevel { Stage = 0, ReadsAs = 0, Rpm = 0 });
            var between = scan.Between;
            if (between != null && between.Verdict(scan) == Verdict.Level)
            {
                levels.Add(new FanLevel
                {
                    Held = true,
                    Stage = between.Low,
                    HighStage = between.High,
                    Rpm = between.Held.Value,
                    LowRpm = scan.Stage(between.Low).Measured.Value,
                    HighRpm = scan.Stage(between.High).Measured.Value,
                });
            }
            return new LevelPlan(levels.OrderBy(l => l.Rpm).ToList());
        }
    }
}
