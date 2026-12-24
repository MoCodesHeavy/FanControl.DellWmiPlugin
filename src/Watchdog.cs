using System;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// What the guard thinks. It hears once a second from the plugin whether the fans are taken from the BIOS. If they are
    /// and it hears nothing any more, it gives them back over a connection of its own.
    /// </summary>
    internal sealed class Watchdog
    {
        public const string Taken = "taken", Given = "given";

        private const double SilenceSeconds = 60;
        private const double LongestTick = 10;    // more than that, and the laptop was asleep
        private const double RetrySeconds = 5;
        private const double PatienceSeconds = 900; // with WMI down, after FanControl is gone
        private const int MaxRefusals = 10;

        private readonly Func<ISmm> _open;
        private readonly BiosSwitch _switch;
        private bool _taken, _alone;
        private bool _slept; // since it last heard something, so the BIOS may have forgotten that the fans are its own
        private double _quiet, _retryIn, _tried;
        private int _refusals;

        public Watchdog(Func<ISmm> open, BiosSwitch biosSwitch)
        {
            _open = open;
            _switch = biosSwitch;
        }

        /// <summary>True if the BIOS accepted its fans the last time this guard tried.</summary>
        public bool Gave { get; private set; }

        public void Hear(bool taken)
        {
            _taken = taken;
            _slept = false;
            _quiet = _retryIn = _tried = 0;
            _refusals = 0;
        }

        /// <summary>FanControl is gone. Acts at once; true if nothing is left to do.</summary>
        public bool HangUp()
        {
            _alone = true;
            _retryIn = 0;
            return Tick(0);
        }

        /// <summary>Call about once a second. True if FanControl is gone and nothing is left to do.</summary>
        /// <param name="seconds">Time since the last call.</param>
        public bool Tick(double seconds)
        {
            if (seconds > LongestTick)
            {
                seconds = _quiet = 0; // FanControl was asleep as well
                _slept = !_alone;
            }
            if (_slept && (_alone || _quiet + seconds >= SilenceSeconds))
            {
                _slept = false;
                _taken = true;
            }
            _quiet += seconds;
            _retryIn -= seconds;
            if (_taken && (_alone || _quiet >= SilenceSeconds) && _retryIn <= 0)
            {
                _retryIn = RetrySeconds;
                GiveToBios();
            }
            if (_alone && _taken && (_tried += seconds) > PatienceSeconds)
                _taken = false;
            return _alone && !_taken;
        }

        private void GiveToBios()
        {
            Gave = false;
            try
            {
                using (var smm = _open())
                {
                    uint eax, edx;
                    for (int i = 0; i < 3 && !Gave; i++)
                        Gave = smm.TryCall(_switch.On, 0, out eax, out edx);
                }
            }
            catch (Exception)
            {
                return; // WMI trouble; there will be another chance
            }
            if (Gave || ++_refusals >= MaxRefusals)
                _taken = false;
        }
    }
}
