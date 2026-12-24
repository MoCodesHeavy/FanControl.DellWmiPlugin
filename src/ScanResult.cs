using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    internal enum Verdict { NotMeasured, Off, Level, SameAsLower, HandsBack, NoSpin }

    /// <summary>One stage of one fan: what the BIOS lists and what the fan did.</summary>
    internal sealed class StageScan
    {
        public int Stage;
        public int? Listed;
        public float? Measured;
        /// <summary>The stage number the BIOS reported while this one was running.</summary>
        public int? State;
    }

    /// <summary>One try at holding a speed between two stages.</summary>
    internal sealed class BetweenScan
    {
        /// <summary>How long the BIOS had control to let go of the stage.</summary>
        public int BiosSeconds;
        public int Low;
        public int High;
        public float Aimed;
        public float? Held;

        public Verdict Judge(FanScan fan)
        {
            if (!Held.HasValue)
                return Verdict.NotMeasured;
            float low = fan.Stage(Low)?.Measured ?? 0, high = fan.Stage(High)?.Measured ?? 0;
            if (!InGap(Held.Value, low, high))
                return Verdict.SameAsLower;
            // Landing on the BIOS's own speed instead of the one we aimed for normally means the BIOS is still steering.
            // But if an earlier try fell back to a stage, taking control does stop the BIOS, and it is this speed that stays.
            bool biosSpeed = fan.BiosRpm.HasValue && FanScan.Close(Held.Value, fan.BiosRpm.Value) && !FanScan.Close(Held.Value, Aimed);
            bool takingStopsBios = fan.Holds.Exists(h => h.BiosSeconds < BiosSeconds && h.Held.HasValue && !InGap(h.Held.Value, low, high));
            return biosSpeed && !takingStopsBios ? Verdict.HandsBack : Verdict.Level;
        }

        /// <summary>Clearly between two speeds: at least 15% of the gap away from both.</summary>
        public static bool InGap(float rpm, float low, float high) =>
            rpm >= low + 0.15f * (high - low) && rpm <= high - 0.15f * (high - low);
    }

    /// <summary>One try at keeping a fan between two stages with <see cref="SpeedGlide"/>.</summary>
    internal sealed class GlideScan
    {
        private const float MaxError = 0.05f;
        private const float MaxSwing = 0.15f;
        private const float MaxMotion = 0.1f; // of the speed, per second; a quicker fan gets away between two updates

        public int Low;
        public int High;
        public float Aimed;
        /// <summary>Average, lowest and highest speed once it had settled in; null if it never got that far.</summary>
        public float? Average;
        public float? Lowest;
        public float? Highest;
        /// <summary>Null if the fan did not even move from one stage to the other as it should.</summary>
        public FanMotion Motion;

        public bool Followed => Motion != null && Average.HasValue && Math.Abs(Average.Value - Aimed) <= MaxError * Aimed;
        public bool Works => Followed && Highest - Lowest <= MaxSwing * Aimed && Math.Max(Motion.Up, Motion.Down) <= MaxMotion * Aimed;
    }

    /// <summary>Everything measured on one fan. Verdicts are derived, never stored.</summary>
    internal sealed class FanScan
    {
        private const float SameSpeed = 0.08f;
        private const float ListedTolerance = 0.12f;
        private const float SpinningRpm = 200;

        public int Number;
        public float? BiosRpm;
        /// <summary>Speed after taking control from the BIOS without choosing a stage; null if not tried.</summary>
        public float? BiosRpmHeld;
        public readonly List<StageScan> Stages = new List<StageScan>();
        /// <summary>Tries at holding a speed between two stages, in order. The scan stops at the first that works.</summary>
        public readonly List<BetweenScan> Holds = new List<BetweenScan>();
        /// <summary>Tries at gliding between two stages, if the user wanted smooth speeds.</summary>
        public readonly List<GlideScan> Glides = new List<GlideScan>();

        /// <summary>The gaps between stages in which every try at gliding worked, and how the fan moves there.</summary>
        public IEnumerable<(int Low, int High, FanMotion Motion)> SmoothGaps() =>
            Glides.GroupBy(g => (g.Low, g.High)).Where(gap => gap.All(g => g.Works)).Select(gap => (gap.Key.Low, gap.Key.High, gap.First().Motion));

        public StageScan Stage(int number) => Stages.Find(s => s.Stage == number);

        public static bool Close(float a, float b) => Math.Abs(a - b) <= SameSpeed * Math.Max(a, b);

        /// <summary>One verdict per entry in <see cref="Stages"/>.</summary>
        public List<Verdict> Verdicts()
        {
            var verdicts = new List<Verdict>();
            StageScan last = null;
            foreach (var s in Stages)
            {
                Verdict v = Judge(s, last);
                if (v == Verdict.Level)
                    last = s;
                verdicts.Add(v);
            }
            return verdicts;
        }

        private static Verdict Judge(StageScan s, StageScan last)
        {
            if (s.Stage == 0)
                return Verdict.Off;
            if (!s.Measured.HasValue)
                return Verdict.NotMeasured;
            float rpm = s.Measured.Value;
            if (rpm < SpinningRpm)
                return Verdict.NoSpin;
            if (last != null && Close(rpm, last.Measured.Value))
                return Verdict.SameAsLower;
            if (last != null && rpm < last.Measured.Value)
                return Verdict.HandsBack;
            return s.Stage <= FanHardware.AssumedTopStage || IsListedSpeed(s, last) ? Verdict.Level : Verdict.HandsBack;
        }

        private static bool IsNear(float rpm, float expected) => Math.Abs(rpm - expected) <= ListedTolerance * expected;

        /// <summary>
        /// From stage 3 up the number can mean "back to the BIOS", so the fan has to reach the listed speed, as it is
        /// or corrected by how far off the list was for the level below.
        /// </summary>
        private static bool IsListedSpeed(StageScan s, StageScan last)
        {
            if (!(s.Listed > 0))
                return false;
            float corrected = s.Listed.Value * (last?.Listed > 0 ? last.Measured.Value / last.Listed.Value : 1);
            return IsNear(s.Measured.Value, s.Listed.Value) || IsNear(s.Measured.Value, corrected);
        }
    }

    /// <summary>The result of scanning one laptop.</summary>
    internal sealed class ScanResult
    {
        public string Model = "";
        public string Bios = "";
        public string Plugin = "";
        public string Date = "";
        public string Switch = "";
        public bool SwitchAccepted;
        /// <summary>How long the BIOS takes to answer; null in scans by older versions.</summary>
        public int? CallMilliseconds;
        /// <summary>True if smooth speeds were wanted, so that every wide gap between stages was tried.</summary>
        public bool SmoothTested;
        /// <summary>True if the fans only followed while everything was repeated every few seconds.</summary>
        public bool Repeats;
        public readonly List<FanScan> Fans = new List<FanScan>();
        public readonly List<TracePoint> Trace = new List<TracePoint>();
    }

    internal sealed class TracePoint
    {
        public int Second;
        /// <summary>Set on the first point of each step.</summary>
        public string Step;
        public int?[] Rpm;
    }
}
