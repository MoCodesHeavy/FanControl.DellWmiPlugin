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
        private const double WorthIt = 30;               // seconds; a fan that stays that long is worth going after again
        private const double ForgetSeconds = 1800, LongestRelax = 4 * 3600;
        public const double Quickest = 2, Slowest = 10;  // seconds between repetitions

        private readonly double? _always;
        private int _losses, _quickLosses;               // the latter in a row
        private double _last = double.NegativeInfinity;
        private double _kept = double.PositiveInfinity;
        private double _calmFrom, _relaxAfter = ForgetSeconds;
        private double? _relaxed;                        // what it was repeated at before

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
        /// <param name="kept">How many seconds it did as it was told; 0 if it never did.</param>
        public bool Lose(double now, double kept)
        {
            News = now - _last > ForgetSeconds;
            if (News)
                Forget();
            _last = _calmFrom = now;
            if (_relaxed.HasValue)
            {
                // It was too early to stop repeating, so go straight back to it, and wait longer next time.
                RepeatEvery = _relaxed;
                _relaxed = null;
                _relaxAfter = Math.Min(LongestRelax, 2 * _relaxAfter);
                News = false;
                return true;
            }
            _losses++;
            _quickLosses = kept < WorthIt ? _quickLosses + 1 : 0;
            _kept = Math.Min(_kept, kept);
            if (_losses <= Patient)
                return true;
            RepeatEvery = Math.Max(Quickest, Math.Min(RepeatEvery ?? Slowest, _kept / 2));
            return _quickLosses <= Patient + Insistent;
        }

        /// <summary>Call while everything is as it should be. After a long time of that, it tries to do without repeating.</summary>
        public void Calm(double now)
        {
            if (!RepeatEvery.HasValue)
            {
                if (now - _calmFrom > ForgetSeconds)
                    _relaxed = null; // it really is over
                return;
            }
            if (_always.HasValue || now - _calmFrom < _relaxAfter)
                return;
            _relaxed = RepeatEvery;
            RepeatEvery = null;
            _calmFrom = now;
        }

        /// <summary>A decision has been made, so the count starts over.</summary>
        public void Settle()
        {
            Forget();
            RepeatEvery = _always;
            _relaxed = null;
        }

        private void Forget()
        {
            _losses = _quickLosses = 0;
            _kept = double.PositiveInfinity;
        }
    }
}
