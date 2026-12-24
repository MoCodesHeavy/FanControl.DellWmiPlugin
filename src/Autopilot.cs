using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Picks the slowest fan speed that keeps the processor below its target. If it can tell what is coming, it uses the
    /// heatsink as a buffer: a short burst of work needs no fan at all, while lasting work gets air before it is hot.
    /// If it can't, it follows the temperature and its trend, like a careful fan curve.
    /// </summary>
    internal sealed class Autopilot
    {
        /// <summary>The highest temperature over the coming seconds at a fan percentage, if work goes on as it is.</summary>
        /// <param name="calm">True looks further ahead and expects more work, for deciding whether less air is enough.</param>
        public delegate float Outlook(int percent, bool calm);

        private const float Ceiling = 90;          // °C: full speed, whatever the target
        private const float FarOver = 10;          // °C over the target: full speed, whatever the forecast says
        internal const float MarginSlower = 3;
        private const float MarginOff = 4;
        private const double RestAfterRaise = 20, RestAfterStart = 60, SecondsPerStep = 4;
        private const double EagerRest = 60;
        private const double RestInDoubt = 90;     // without a forecast
        private const float MaxTrim = 10;
        private const double TrendAhead = 5;       // seconds; further, and every short burst looks like the end of the world
        private const float RampBelow = 18, RampAbove = 4; // °C around the target, without a forecast

        private const float CoolingDown = -0.03f;  // °C per second
        private const float OthersTarget = 70;     // °C; an autopilot with this target looks after the others as they are

        public readonly string Name;
        public readonly float Target;
        /// <summary>Cooling comes first: it never lets the fan stop, takes the first sign of work seriously and slows down late.</summary>
        public readonly bool Eager;

        private float _trim;
        private double? _last;
        private double _raised = double.NegativeInfinity, _started = double.NegativeInfinity, _lowered = double.NegativeInfinity;

        public Autopilot(string name, float target, bool eager = false)
        {
            Name = name;
            Target = target;
            Eager = eager;
        }

        /// <summary>What it asks the fans for; null until it has seen a temperature.</summary>
        public int? Percent { get; private set; }

        /// <summary>For when there is nothing to go by.</summary>
        public void FullSpeed()
        {
            Percent = 100;
            Why = Motive.Blind;
        }

        /// <summary>For users who wonder. Nothing depends on it.</summary>
        public Motive Why { get; private set; }

        /// <param name="trend">Smoothed change of the temperature, in °C per second.</param>
        /// <param name="outlook">Null if nobody can tell what is coming.</param>
        /// <param name="choices">The percentages that make a difference, slowest first.</param>
        /// <param name="flying">True while the fans really do what this autopilot asks for.</param>
        /// <param name="others">The percentage that everything but the processor needs, if it were this many degrees warmer.</param>
        public void Tick(double now, float temp, float trend, Outlook outlook, IReadOnlyList<int> choices, bool flying, Func<float, float> others = null)
        {
            double seconds = Math.Max(0, Math.Min(5, now - (_last ?? now)));
            _last = now;
            if (Eager && choices.Count > 1)
                choices = choices.Skip(1).ToList();
            int top = choices[choices.Count - 1];

            // Whatever the forecast gets wrong in the long run shows up as a temperature over the target.
            if (flying && temp > Target + 1 && Percent < top)
                _trim = (float)Math.Min(MaxTrim, _trim + 0.02 * (temp - Target) * seconds);
            else if (temp < Target - 4)
                _trim = (float)Math.Max(0, _trim - 0.02 * seconds);
            float limit = Target - _trim;

            int needed, enough; // now, and for a good while
            bool hot = temp >= Math.Min(Ceiling, Target + FarOver);
            if (hot)
                needed = enough = top;
            else if (outlook != null)
            {
                needed = Slowest(choices, c => outlook(c, false) <= limit);
                enough = Slowest(choices, c => outlook(c, true) <= limit - (c == choices[0] ? MarginOff : MarginSlower));
            }
            else
            {
                float ahead = (float)(temp + TrendAhead * trend);
                needed = Slowest(choices, c => c >= Ramp(ahead));
                enough = Slowest(choices, c => c >= Ramp(Math.Max(temp, ahead) + MarginSlower));
            }

            int forProcessor = enough;
            if (others != null)
            {
                float early = (OthersTarget - Target) / 4; // the cooler this one likes it, the sooner
                needed = Math.Max(needed, Slowest(choices, c => c >= others(early)));
                enough = Math.Max(enough, Slowest(choices, c => c >= others(early + MarginSlower)));
            }

            Choose(now, needed, enough, outlook == null, choices);
            Why = hot ? Motive.TooHot : Percent == 0 ? Motive.NotNeeded : Percent > enough || (Percent > needed && trend < CoolingDown) ? Motive.Waiting : enough > forProcessor ? Motive.OtherPart
                : now - _raised < RestAfterRaise ? Motive.WorkAhead : Motive.JustRight;
        }

        private void Choose(double now, int needed, int enough, bool inDoubt, IReadOnlyList<int> choices)
        {
            if (Percent == null || needed > Percent)
            {
                if (Percent == null || Percent == choices[0])
                    _started = now;
                Percent = needed;
                _raised = now;
                return;
            }
            // Slower in small steps, and never so soon that it has to be taken back.
            if (enough >= Percent || now - _raised < (inDoubt ? RestInDoubt : Eager ? EagerRest : RestAfterRaise) || now - _lowered < SecondsPerStep)
                return;
            int next = choices.Last(c => c < Percent);
            if (next < enough || (next == choices[0] && now - _started < RestAfterStart))
                return;
            Percent = next;
            _lowered = now;
        }

        private float Ramp(float temp) => (temp - (Target - RampBelow)) / (RampBelow + RampAbove) * 100;

        private static int Slowest(IReadOnlyList<int> choices, Func<int, bool> good)
        {
            foreach (int c in choices)
                if (good(c))
                    return c;
            return choices[choices.Count - 1];
        }
    }
}
