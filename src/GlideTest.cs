using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// The part of the scan that finds out whether a fan can glide between two stages: it swings the fan through the
    /// middle once in each direction to learn how it moves, then keeps it at two speeds for a while and sees how steady it
    /// is: in the middle, and close to the slower stage, from where the faster one pulls hardest.
    /// </summary>
    internal static class GlideTest
    {
        private const double MoveSeconds = 45;
        private const double SettleSeconds = 20;
        private const double JudgeSeconds = 30;
        private const float MaxLag = 6;
        private static readonly float[] AimShares = { 0.5f, 0.2f };

        /// <summary>One step per update. Adds what it found to <see cref="FanScan.Glides"/>; ends early if the fan doesn't play along.</summary>
        public static IEnumerable<bool> Run(FanHardware hw, FanChannel fan, FanLevel low, FanLevel high, FanScan scan, Func<double> now)
        {
            float gap = high.Rpm - low.Rpm, middle = low.Rpm + gap / 2, above = middle + 0.15f * gap, below = middle - 0.15f * gap;
            Func<float, GlideScan> add = share =>
            {
                scan.Glides.Add(new GlideScan { Low = low.Stage, High = high.Stage, Aimed = (float)Math.Round(low.Rpm + share * gap) });
                return scan.Glides[scan.Glides.Count - 1];
            };
            var glide = add(AimShares[0]);

            var points = new List<(double At, float Rpm)>();
            Func<int, Func<bool>, IEnumerable<bool>> drive = (stage, arrived) => Drive(hw, fan, stage, arrived, points, now);

            // Start from clearly above the middle, so that the whole way down can be seen.
            if (!(fan.Rpm >= above + 0.1f * gap))
                foreach (var step in drive(high.Stage, () => fan.Rpm >= above + 0.1f * gap))
                    yield return step;
            foreach (var step in drive(low.Stage, () => fan.Rpm <= below))
                yield return step;
            float? down = Speed(points, above, below);

            foreach (var step in drive(high.Stage, () => fan.Rpm >= above))
                yield return step;
            float? up = Speed(points, below, above);
            if (down == null || up == null)
                yield break;
            // It goes on slowing down until it feels the faster stage.
            var turn = points.OrderBy(p => p.Rpm).First();
            var motion = new FanMotion { Lag = (float)Math.Min(MaxLag, turn.At - points[0].At), Up = (float)Math.Round(up.Value), Down = (float)Math.Round(down.Value) };

            var keep = new SpeedGlide(hw, fan, low.Stage, high.Stage, low.Rpm, high.Rpm, motion);
            foreach (float share in AimShares)
            {
                if (share != AimShares[0])
                    glide = add(share);
                keep.Aim = glide.Aimed;
                double start = now();
                var speeds = new List<float>();
                while (now() - start < SettleSeconds + JudgeSeconds)
                {
                    keep.Tick(now());
                    yield return true;
                    if (now() - start > SettleSeconds && fan.Rpm.HasValue)
                        speeds.Add(fan.Rpm.Value);
                    if (keep.Lost)
                        yield break;
                }
                if (speeds.Count < JudgeSeconds / 2)
                    yield break;
                glide.Motion = motion;
                glide.Average = (float)Math.Round(speeds.Average());
                glide.Lowest = speeds.Min();
                glide.Highest = speeds.Max();
                if (!glide.Works)
                    yield break;
            }
        }

        private static IEnumerable<bool> Drive(FanHardware hw, FanChannel fan, int stage, Func<bool> arrived, List<(double At, float Rpm)> points, Func<double> now)
        {
            points.Clear();
            points.Add((now(), fan.Rpm ?? 0));
            if (!hw.SetStage(fan, stage) && !hw.SetStage(fan, stage) && !hw.SetStage(fan, stage))
                yield break;
            double start = now();
            do
            {
                yield return true;
                if (fan.Rpm.HasValue)
                    points.Add((now(), fan.Rpm.Value));
            }
            while (!arrived() && now() - start < MoveSeconds);
        }

        /// <summary>RPM per second between two marks, or null if the fan did not pass both.</summary>
        private static float? Speed(List<(double At, float Rpm)> points, float first, float last)
        {
            double? a = Passes(points, first), b = Passes(points, last);
            if (a == null || b == null)
                return null;
            return (float)(Math.Abs(last - first) / Math.Max(0.1, b.Value - a.Value));
        }

        /// <summary>When the fan last crossed a speed, worked out between two readings.</summary>
        private static double? Passes(List<(double At, float Rpm)> points, float rpm)
        {
            for (int i = points.Count - 1; i > 0; i--)
            {
                var (from, to) = (points[i - 1], points[i]);
                if (from.Rpm != to.Rpm && (from.Rpm - rpm) * (to.Rpm - rpm) <= 0)
                    return from.At + (to.At - from.At) * (rpm - from.Rpm) / (to.Rpm - from.Rpm);
            }
            return null;
        }
    }
}
