using System;
using System.Collections.Generic;

namespace FanControl.DellWmiPlugin
{
    /// <summary>How a fan moves between two stages, as measured halfway between them.</summary>
    internal sealed class FanMotion
    {
        /// <summary>Seconds before the fan reacts to a new stage.</summary>
        public float Lag;
        /// <summary>RPM per second on the way to the faster stage.</summary>
        public float Up;
        /// <summary>RPM per second on the way to the slower stage.</summary>
        public float Down;
    }

    /// <summary>
    /// Keeps a fan at any speed between two stages by switching between them every few seconds. Laptop fans take many
    /// seconds to change speed, so they even it out by themselves. As they also react late, the stage is not chosen by
    /// the speed the fan has, but by the speed it will have once everything already sent has taken effect.
    /// Needs nothing from the BIOS but the two stages, unlike <see cref="SpeedHold"/>.
    /// </summary>
    internal sealed class SpeedGlide
    {
        // Between two switches. Two short ones never follow each other, so there are at most 40 a minute.
        private const double ShortSeconds = 1;
        private const double LongSeconds = 2;
        private const float Band = 0.01f;        // of the wanted speed; closer than this, leave the stage as it is
        private const float NearShare = 0.2f;    // of the gap between the stages
        private const float MaxTrimShare = 0.1f;
        private const float TrimPerSecond = 0.04f;
        private const float MovedRpm = 100;      // more than readings jitter
        private const double LostSeconds = 10;
        private const float LostRpm = 400;       // that it should have moved, while it did not even do MovedRpm
        private const int ProvenSwitches = 6;
        private const int MaxMissing = 5;        // readings in a row
        private const double OldestReading = 3;  // seconds; beyond that, the fan is simply that steady

        private readonly FanHardware _hw;
        private readonly FanChannel _fan;
        private readonly int _lowStage, _highStage;
        private readonly float _low, _high;
        private readonly FanMotion _motion;

        private readonly List<(double At, bool Fast)> _sent = new List<(double, bool)>();
        private bool? _fast;
        private double _switched;
        private bool _short;
        private double? _last;
        private float _trim;
        private float _markRpm;
        private double _markAt;
        private float _due;
        private int _missing;
        private float _reading;
        private double _readAt;

        /// <summary>The wanted speed. May change at any time.</summary>
        public float Aim;
        public int Switches { get; private set; }
        /// <summary>When it started.</summary>
        public double Since { get; private set; } = double.NaN;
        /// <summary>True if the fan has stopped following: most likely the BIOS took it back.</summary>
        public bool Lost { get; private set; }
        /// <summary>True once the fan has shown that it goes where it is sent.</summary>
        public bool Proven => Switches >= ProvenSwitches && !Lost;

        public SpeedGlide(FanHardware hw, FanChannel fan, int lowStage, int highStage, float lowRpm, float highRpm, FanMotion motion)
        {
            _hw = hw;
            _fan = fan;
            _lowStage = lowStage;
            _highStage = highStage;
            _low = lowRpm;
            _high = highRpm;
            _motion = motion;
        }

        /// <summary>Call after every <see cref="FanHardware.Poll"/>. False if the BIOS refused the stage; it is sent again next time.</summary>
        public bool Tick(double now)
        {
            if (double.IsNaN(Since))
                Since = now;
            if (!_fan.Rpm.HasValue)
            {
                // Better loud than hot. A single missed reading is nothing special, though.
                _missing++;
                return _fast == true || (_fast.HasValue && _missing < MaxMissing) || Send(true, _high, now);
            }
            _missing = 0;
            float rpm = _fan.Rpm.Value;
            double passed = _last.HasValue ? Math.Min(3, now - _last.Value) : 0;
            _last = now;

            if (Math.Abs(Aim - rpm) <= NearShare * (_high - _low))
            {
                // Whatever the measured motion got wrong shows up as a lasting error, and is taken out here.
                float most = MaxTrimShare * (_high - _low);
                _trim = Math.Max(-most, Math.Min(most, _trim + TrimPerSecond * (Aim - rpm) * (float)passed));
            }
            WatchProgress(rpm, now, passed);
            // Real readings jitter, so one that is exactly the same as before is the old one.
            if (rpm != _reading)
            {
                _reading = rpm;
                _readAt = now;
            }

            float coming = Coming(rpm, now), wanted = Aim + _trim;
            bool fast = _fast ?? coming < wanted;
            if (_fast.HasValue && now - _switched >= (_short ? LongSeconds : ShortSeconds) - 0.5)
            {
                if (coming < wanted - Band * Aim)
                    fast = true;
                else if (coming > wanted + Band * Aim)
                    fast = false;
            }
            return fast == _fast || Send(fast, rpm, now);
        }

        private bool Send(bool fast, float rpm, double now)
        {
            if (!_hw.SetStage(_fan, fast ? _highStage : _lowStage))
                return false;
            if (_fast.HasValue)
                Switches++;
            _short = _fast.HasValue && now - _switched < LongSeconds - 0.5;
            _fast = fast;
            _switched = now;
            _sent.Add((now, fast));
            _markRpm = rpm;
            _markAt = now;
            _due = 0;
            return true;
        }

        /// <summary>The speed the fan is heading for: its present one, plus what the stages of the last few seconds will still do.</summary>
        private float Coming(float rpm, double now)
        {
            double from = Math.Max(_readAt, now - OldestReading) - _motion.Lag;
            while (_sent.Count > 1 && _sent[1].At <= from)
                _sent.RemoveAt(0);
            for (int i = 0; i < _sent.Count; i++)
            {
                double start = Math.Max(from, _sent[i].At), end = i + 1 < _sent.Count ? _sent[i + 1].At : now;
                if (end > start)
                    rpm += (float)(end - start) * Rate(_sent[i].Fast, rpm);
            }
            return rpm;
        }

        /// <summary>Fans slow down as they get close to the speed of their stage.</summary>
        private float Rate(bool fast, float rpm)
        {
            float half = (_high - _low) / 2;
            float share = Math.Max(0, Math.Min(1.5f, (fast ? _high - rpm : rpm - _low) / half));
            return share * (fast ? _motion.Up : -_motion.Down);
        }

        private void WatchProgress(float rpm, double now, double passed)
        {
            // Fans crawl when they are close to the speed of their stage, so it takes more than time to tell.
            _due += _fast.HasValue ? (float)passed * Math.Abs(Rate(_fast.Value, rpm)) : 0;
            // Being near the wanted speed proves nothing: the BIOS may happen to run the fan there.
            if (!_fast.HasValue || (_fast.Value ? rpm >= _markRpm + MovedRpm : rpm <= _markRpm - MovedRpm))
            {
                _markRpm = rpm;
                _markAt = now;
                _due = 0;
            }
            else
                // It coasts on for a moment after every switch; what counts is how far it got since it turned round.
                _markRpm = _fast.Value ? Math.Min(_markRpm, rpm) : Math.Max(_markRpm, rpm);
            Lost = now - _markAt >= LostSeconds + _motion.Lag && _due >= LostRpm;
        }
    }
}
