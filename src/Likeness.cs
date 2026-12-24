using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Finds out whether FanControl's curve simply passes on one of the autopilots. FanControl doesn't say what a curve goes
    /// by. At rest the autopilots often want the same, so it takes a while, and what has been found stays until it is wrong.
    /// </summary>
    internal sealed class Likeness
    {
        private const double Memory = 0.998, Sure = 0.9, Lead = 0.03, Wrong = 0.7;
        private const int Least = 60; // seconds
        private const int LeastMoves = 2; // a curve that always asks for the same follows nobody

        private readonly Dictionary<Autopilot, double> _right = new Dictionary<Autopilot, double>();
        private readonly Dictionary<Autopilot, float> _before = new Dictionary<Autopilot, float>();
        private double _all;
        private float _last;
        private int _moves;

        /// <summary>The autopilot that the curve follows, or null.</summary>
        public Autopilot Found { get; private set; }

        /// <summary>Call once a second.</summary>
        /// <param name="asked">What the curve asks for; null if there is none.</param>
        public void Note(IReadOnlyList<Autopilot> pilots, float? asked)
        {
            if (asked == null)
            {
                _right.Clear();
                _before.Clear();
                _all = 0;
                _moves = 0;
                Found = null;
                return;
            }
            if (_all > 0 && Math.Abs(asked.Value - _last) >= 1.1f)
                _moves++;
            _last = asked.Value;
            _all = _all * Memory + 1;
            foreach (var p in pilots)
            {
                double right;
                float before, now = Math.Max(1, p.Percent ?? -100); // as the sensor shows it
                _right.TryGetValue(p, out right);
                if (!_before.TryGetValue(p, out before))
                    before = now;
                // The curve only learns about a change a moment later.
                _right[p] = right * Memory + (Math.Abs(asked.Value - now) < 1.1f || Math.Abs(asked.Value - before) < 1.1f ? 1 : 0);
                _before[p] = now;
            }
            if (Found != null && _right[Found] < Wrong * _all)
                Found = null;
            if (Found != null || _all < Least || _moves < LeastMoves)
                return;
            var best = _right.OrderByDescending(r => r.Value).Take(2).ToList();
            if (best[0].Value >= Sure * _all && best[0].Value - best[1].Value >= Lead * _all)
                Found = best[0].Key;
        }
    }
}
