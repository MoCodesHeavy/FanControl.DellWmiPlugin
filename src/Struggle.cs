using System;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Keeps count of how often a fan left the stage it was given, and decides what to do about it. Now and then that is
    /// nothing special. Some BIOSes, however, help themselves to their fans every few seconds. Most of those give in if
    /// they are told again before that. For the rest, there is no point in a tug of war all day long.
    /// </summary>
    internal sealed class Struggle
    {
        private const int Patient = 3, Insistent = 3;    // times
        private const double ForgetSeconds = 1800;
        public const double Quickest = 2, Slowest = 10;  // seconds between repetitions

        private readonly double? _always;
        private int _losses;
        private double _last = double.NegativeInfinity;
        private double _kept = double.PositiveInfinity;

        /// <param name="always">Set if the scan has already found out that this BIOS needs to be told again and again.</param>
        public Struggle(double? always)
        {
            _always = RepeatEvery = always;
        }

        /// <summary>How often to tell the BIOS everything again, in seconds; null if once is enough.</summary>
        public double? RepeatEvery { get; private set; }

        /// <summary>True if the last loss was the first for a long time, and so worth mentioning.</summary>
        public bool News { get; private set; }

        /// <summary>The fan is not where it should be. False once nothing has helped.</summary>
        /// <param name="kept">How many seconds it stayed after it was last told; 0 if unknown.</param>
        public bool Lose(double now, double kept)
        {
            News = now - _last > ForgetSeconds;
            if (News)
                Forget();
            _last = now;
            _losses++;
            _kept = Math.Min(_kept, kept);
            if (_losses <= Patient)
                return true;
            RepeatEvery = Math.Max(Quickest, Math.Min(RepeatEvery ?? Slowest, _kept / 2));
            return _losses <= Patient + Insistent;
        }

        /// <summary>A decision has been made, so the count starts over.</summary>
        public void Settle()
        {
            Forget();
            RepeatEvery = _always;
        }

        private void Forget()
        {
            _losses = 0;
            _kept = double.PositiveInfinity;
        }
    }
}
