namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Tells from the rhythm of the updates whether the laptop is really awake. Windows does not always say when it stops
    /// programs, and right after waking up nobody knows what state the fans are in.
    /// </summary>
    internal sealed class Rhythm
    {
        private const double LongestBeat = 10; // seconds; normal is 1
        private const int Steady = 5;          // beats in a row
        private const int StillHere = 60;      // beats after a warning; if it hasn't slept by then, it won't

        private double? _last;
        private int _beats = Steady;
        private bool _warned;

        /// <summary>True if the updates have been coming regularly for a while.</summary>
        public bool Regular => _beats >= (_warned ? StillHere : Steady);

        /// <summary>How many times there was a break, or a reason to think so.</summary>
        public int Breaks { get; private set; }

        public void Beat(double now)
        {
            if (_last.HasValue && now - _last.Value > LongestBeat)
                Afresh();
            else
                _beats++;
            _last = now;
        }

        /// <summary>Windows is about to stop everything, though it may take a few more seconds.</summary>
        public void FallAsleep()
        {
            _beats = 0;
            _warned = true;
        }

        /// <summary>Something happened that the fans may not have survived as they were.</summary>
        public void Afresh()
        {
            _beats = 0;
            _warned = false;
            Breaks++;
        }
    }
}
