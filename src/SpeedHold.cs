using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Decides when fans have stopped changing speed, and at what speed.</summary>
    internal sealed class SettleWatch
    {
        private const int Window = 4;
        private const double MinSeconds = 6;      // fans react late
        private const double UnmovedSeconds = 12; // no change yet may just mean a slow start
        private const double MaxSeconds = 45;     // a real Latitude 5540 needs about 40 to drop from its top stage to its lowest

        private readonly List<FanChannel> _fans;
        private readonly Dictionary<FanChannel, List<float>> _samples;
        private readonly double _start;

        public SettleWatch(IEnumerable<FanChannel> fans, double now)
        {
            _fans = fans.ToList();
            _samples = _fans.ToDictionary(f => f, f => new List<float>());
            _start = now;
        }

        /// <summary>Records the current speeds. True once every fan has settled or time is up.</summary>
        public bool Done(double now)
        {
            foreach (var f in _fans)
                if (f.Rpm.HasValue)
                    _samples[f].Add(f.Rpm.Value);
            double elapsed = now - _start;
            return elapsed >= MaxSeconds || (elapsed >= MinSeconds && _fans.All(f => IsSteady(_samples[f], elapsed)));
        }

        public float? Speed(FanChannel fan)
        {
            var s = _samples[fan];
            return s.Count < Window ? (float?)null : (float)Math.Round(s.Skip(s.Count - Window).Average());
        }

        private static bool IsSteady(List<float> s, double elapsed)
        {
            if (s.Count < 2 * Window)
                return false;
            var last = s.Skip(s.Count - Window).ToList();
            bool moved = !FanScan.Close(s[0], last[Window - 1]);
            // Real fans creep up on their final speed, by less per second than their readings jitter. Only averages show that.
            bool creeping = Math.Abs(last.Average() - s.Skip(s.Count - 2 * Window).Take(Window).Average()) > Math.Max(25, 0.01f * last.Max());
            return !creeping && last.Max() - last.Min() <= Math.Max(80, 0.03f * last.Max()) && (moved || elapsed >= UnmovedSeconds);
        }
    }

    /// <summary>
    /// Holds a fan at a speed between two stages. A real stage drives the fan towards the wanted speed; as it passes,
    /// BIOS control is switched on and off again, which takes the fans over without choosing a stage. Whether a BIOS
    /// then keeps the speed differs per model, so this is only used where the scan saw it work.
    /// </summary>
    internal sealed class SpeedHold
    {
        internal sealed class Target
        {
            public FanChannel Fan;
            public int LowStage;
            public int HighStage;
            public float LowRpm;
            public float HighRpm;
            public float Aim;
            public float? Held;
        }

        private const double DriveSeconds = 15;

        /// <summary>Distance from the wanted speed, as a share of the gap between the two stages.</summary>
        private static float Offset(Target t) => ((t.Fan.Rpm ?? 0) - t.Aim) / (t.HighRpm - t.LowRpm);

        /// <summary>One step per update; enumerate until it ends, then read <see cref="Target.Held"/>.</summary>
        /// <param name="others">Stages to keep on the fans that are not being held.</param>
        /// <param name="biosSeconds">How long the BIOS gets control in between; 0 means straight on and off.</param>
        public static IEnumerable<bool> Run(FanHardware hw, List<Target> targets, Dictionary<FanChannel, int> others, int biosSeconds, Func<double> now)
        {
            foreach (var t in targets)
                t.Held = null;

            // The switch takes all fans at the same moment, so they have to pass their marks together. And a fan that is
            // already near its mark would be far past it by the next reading. In both cases start from the lower stage.
            if (targets.Max(Offset) - targets.Min(Offset) > 0.25f || targets.Any(t => Math.Abs(Offset(t)) < 0.3f))
            {
                foreach (var t in targets)
                    hw.SetStage(t.Fan, t.LowStage);
                var together = new SettleWatch(targets.Select(t => t.Fan), now());
                do
                    yield return true;
                while (!together.Done(now()));
            }

            var rising = targets.ToDictionary(t => t, t => (t.Fan.Rpm ?? 0) < t.Aim);
            foreach (var t in targets)
                hw.SetStage(t.Fan, rising[t] ? t.HighStage : t.LowStage);
            Func<double> distance = () => targets.Average(t => ((t.Fan.Rpm ?? 0) - t.Aim) * (rising[t] ? 1 : -1));
            double start = now(), before = distance(), here;
            while (true)
            {
                yield return true;
                here = distance();
                // Readings are a second apart. Act on the one nearest to the mark, not on the first one past it.
                double next = here + (here - before);
                if (here >= 0 || (next > 0 && -here < next))
                    break;
                if (now() - start > DriveSeconds)
                    yield break;
                before = here;
            }

            hw.GiveToBios();
            start = now();
            while (now() - start < biosSeconds)
                yield return true;
            if (!hw.TakeFromBios())
                yield break;
            foreach (var other in others)
                if (!hw.SetStage(other.Key, other.Value))
                    yield break; // it would be stuck at whatever speed it had

            var watch = new SettleWatch(targets.Select(t => t.Fan), now());
            do
                yield return true;
            while (!watch.Done(now()));
            foreach (var t in targets)
                t.Held = watch.Speed(t.Fan);
        }
    }
}
