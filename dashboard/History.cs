using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin.Dashboard
{
    /// <summary>What the laptop was doing at one moment.</summary>
    internal sealed class Sample
    {
        public double At; // seconds
        public float? Temp, Watts;
        public float?[] Rpm;
        /// <summary>True if nothing was heard for a while before this one, for example because the laptop slept.</summary>
        public bool AfterGap;
    }

    /// <summary>The last half hour second by second, and totals since the start.</summary>
    internal sealed class History
    {
        public const int Seconds = 1800;
        private const double LongestStep = 12; // the plugin takes its time on a slow BIOS

        private readonly List<Sample> _samples = new List<Sample>();
        private double _measured, _off;

        public IReadOnlyList<Sample> Samples => _samples;
        public float? Hottest { get; private set; }
        /// <summary>How long it has been watching, without the time the laptop slept.</summary>
        public double Measured => _measured;
        /// <summary>The share of that time in which no fan was turning.</summary>
        public double ShareOff => _measured > 0 ? _off / _measured : 0;

        public void Add(double now, Status s)
        {
            double step = _samples.Count > 0 ? now - _samples[_samples.Count - 1].At : double.PositiveInfinity;
            bool gap = step > LongestStep;
            if (!gap)
            {
                _measured += step;
                if (s.Fans.Count > 0 && s.Fans.All(f => f.Rpm < 1))
                    _off += step;
            }
            if (s.Temp.HasValue)
                Hottest = Math.Max(Hottest ?? 0, s.Temp.Value);
            _samples.Add(new Sample { At = now, Temp = s.Temp, Watts = s.Watts, Rpm = s.Fans.Select(f => f.Rpm).ToArray(), AfterGap = gap });
            int old = 0;
            while (_samples[old].At < now - Seconds)
                old++;
            _samples.RemoveRange(0, old);
        }

        /// <summary>The one closest to a moment, or null if there is none.</summary>
        public Sample Near(double at)
        {
            if (_samples.Count == 0)
                return null;
            int low = 0, high = _samples.Count - 1;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (_samples[middle].At < at)
                    low = middle + 1;
                else
                    high = middle;
            }
            return low > 0 && at - _samples[low - 1].At < _samples[low].At - at ? _samples[low - 1] : _samples[low];
        }
    }
}
