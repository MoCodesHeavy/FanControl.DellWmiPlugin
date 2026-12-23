using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Turns the percentages FanControl asks for into fan levels, and keeps them there.</summary>
    internal sealed class FanController
    {
        private const float EmergencyTemp = 95;    // °C: top speed regardless of the curve...
        private const float EmergencyOverTemp = 90; // ...until it has cooled down to this
        private const double DriftSeconds = 20;     // reported stages lag behind for several seconds
        private const double HeldDriftSeconds = 10;
        private const double StopSeconds = 60;      // a fan may take most of a minute to stop, and reports a stage until then
        private const int MaxHoldFailures = 3;
        private const int WatchPolls = 10;          // after setting a stage, and while something looks wrong
        private const double StrandedSeconds = 10;
        private const double SmoothRestSeconds = 600;
        private const double GoodHoldSeconds = 600; // one that lasted this long proves that holding works

        private sealed class Channel
        {
            public FanChannel Fan;
            public LevelPlan Plan;
            public float? Requested;
            public FanLevel Applied;
            public FanLevel Refused;
            public double? DriftingSince;
            public double SetAt;
            public int HoldFailures;
            public double? HeldSince;
            public SpeedGlide Glide;
            public double SmoothAgainAt;
        }

        private readonly FanHardware _hw;
        private readonly Action<string> _log;
        private readonly List<Channel> _channels;
        private bool _inControl;
        private bool _emergency;
        private bool _refusalLogged;
        private double? _strandedSince;
        private IEnumerator<bool> _hold;
        private List<SpeedHold.Target> _holdTargets;
        private double _now;

        public FanController(FanHardware hw, ScanResult scan, Action<string> log, bool smooth = true)
        {
            _hw = hw;
            _log = log;
            _channels = hw.Fans.Select(f => new Channel
            {
                Fan = f,
                Plan = LevelPlanFor(f, scan, smooth),
            }).ToList();
        }

        private static LevelPlan LevelPlanFor(FanChannel fan, ScanResult scan, bool smooth)
        {
            var measured = scan?.Fans.Find(f => f.Number == fan.Index + 1);
            return (measured != null ? LevelPlan.From(measured, smooth) : null) ?? LevelPlan.Unscanned(fan);
        }

        public LevelPlan PlanFor(FanChannel fan) => For(fan).Plan;
        public float? RequestedFor(FanChannel fan) => For(fan).Requested;
        private Channel For(FanChannel fan) => _channels.Find(c => c.Fan == fan);

        public bool Knows(FanChannel fan) => For(fan) != null;

        /// <summary>Asks for a percentage, or with null gives this fan up. Takes effect at the next <see cref="Tick"/> or <see cref="Apply"/>.</summary>
        public void Request(FanChannel fan, float? percent) => For(fan).Requested = percent;

        /// <summary>True while a curve is in charge of the fans.</summary>
        public bool Driving => _inControl;

        /// <summary>True if the BIOS has been refusing to take its fans back, and they were set to full speed instead.</summary>
        public bool Stranded { get; private set; }

        /// <summary>Gives all fans back to the BIOS, but remembers the requests. False if the BIOS hasn't taken them.</summary>
        public bool Release()
        {
            _hold = null;
            _inControl = false;
            foreach (var c in _channels)
            {
                c.Applied = null;
                c.Glide = null;
            }
            return _hw.GiveToBios();
        }

        /// <summary>For fans that neither a curve nor the BIOS looks after.</summary>
        public void FullSpeed()
        {
            foreach (var c in _channels)
                if (c.Applied != c.Plan.Top && _hw.SetStage(c.Fan, c.Plan.Top.Stage))
                    c.Applied = c.Plan.Top;
        }

        /// <summary>Nobody asks for anything, so the fans belong to the BIOS. Makes sure that it has them.</summary>
        private void Idle()
        {
            if (_inControl ? Release() : _hw.GiveToBios())
            {
                _strandedSince = null;
                Stranded = false;
                return;
            }
            _strandedSince = _strandedSince ?? _now;
            if (_now - _strandedSince.Value < StrandedSeconds)
                return;
            Stranded = true;
            FullSpeed();
        }

        /// <summary>Call after every <see cref="FanHardware.Poll"/>.</summary>
        public void Tick(double now) => Update(now, true);

        /// <summary>Applies new requests at once, without waiting for the next <see cref="Tick"/>.</summary>
        public void Apply(double now) => Update(now, false);

        private void Update(double now, bool freshReadings)
        {
            _now = now;
            if (_channels.All(c => c.Requested == null))
            {
                Idle();
                return;
            }

            float? cpu = _hw.CpuTemp?.Value;
            if (cpu >= EmergencyTemp)
                _emergency = true;
            else if (cpu <= EmergencyOverTemp)
                _emergency = false;

            CheckForDrift();
            var wanted = _channels.ToDictionary(c => c, Wanted);

            if (_hold != null && _channels.All(c => wanted[c] == (c.Applied ?? c.Refused)))
            {
                if (freshReadings) // it judges speeds by consecutive readings
                    ContinueHold();
                return;
            }
            var changed = _channels.Where(c => wanted[c] != c.Applied).ToList();
            if (_inControl && changed.Count == 0)
            {
                if (freshReadings)
                    Glide();
                return;
            }
            if (_hold != null)
            {
                // Cut off halfway: the BIOS may have control at this moment, and the other fans may be mid-swing.
                _hold = null;
                _inControl = false;
            }

            if (!_inControl)
            {
                foreach (var c in _channels)
                    c.Applied = null; // so that a call failing below is made up for at the next update
                // If refused, the stages are sent all the same, as some BIOSes may listen to them, and all is repeated
                // at the next update.
                _inControl = _hw.TakeFromBios();
                if (!_inControl && !_refusalLogged)
                    _log("The BIOS rejected the command that hands over fan control.");
                _refusalLogged = !_inControl;
                changed = _channels;
            }

            foreach (var c in changed)
                c.Glide = null;
            foreach (var c in changed.Where(c => !wanted[c].Held && !wanted[c].Smooth))
            {
                // A refused stage is tried again at the next update, or when a running hold is over.
                bool done = _hw.SetStage(c.Fan, wanted[c].Stage);
                c.Applied = done ? wanted[c] : null;
                c.Refused = done ? null : wanted[c];
                c.DriftingSince = null;
                c.SetAt = now;
                c.Fan.Watched = WatchPolls;
            }
            foreach (var c in changed.Where(c => wanted[c].Smooth))
            {
                var level = wanted[c];
                c.Glide = new SpeedGlide(_hw, c.Fan, level.Stage, level.HighStage, level.LowRpm, level.HighRpm, level.Motion);
                c.Applied = level;
                c.DriftingSince = null;
            }
            Glide();
            var toHold = changed.Where(c => wanted[c].Held).ToList();
            if (toHold.Count == 0 || !_inControl)
                return;
            foreach (var c in toHold)
            {
                c.Applied = wanted[c];
                c.DriftingSince = null;
            }
            StartHold();
        }

        private FanLevel Wanted(Channel c)
        {
            if (_emergency)
                return c.Plan.Top;
            float percent = PercentFor(c);
            var level = c.Plan.Pick(percent);
            // Off is for whoever asked for it. The other fan may cool something this curve knows nothing about.
            if (c.Requested == null && level == c.Plan.Levels[0])
                level = c.Plan.Levels[1];
            if (level.Smooth && c.HoldFailures >= MaxHoldFailures && _now >= c.SmoothAgainAt)
                c.HoldFailures = 0; // whatever kept the fan from following may be over, such as a slow wake from sleep
            return (level.Held || level.Smooth) && c.HoldFailures >= MaxHoldFailures ? c.Plan.StageAbove(level) : level;
        }

        /// <summary>The BIOS switch covers every fan, so one without a control would be stuck at whatever it was doing.</summary>
        private float PercentFor(Channel c) => c.Requested ?? _channels.Max(o => o.Requested ?? 0);

        /// <summary>Keeps every fan with a smooth level near the speed its curve asks for at this moment.</summary>
        private void Glide()
        {
            foreach (var c in _channels.Where(c => c.Glide != null && c.Applied != null))
            {
                c.Glide.Aim = c.Plan.AimFor(PercentFor(c), c.Applied);
                c.Glide.Tick(_now);
                if (c.Glide.Proven)
                    c.HoldFailures = 0;
                if (!c.Glide.Lost)
                    continue;

                c.HoldFailures++;
                c.Glide = null;
                c.Applied = null;
                _inControl = false; // most likely the BIOS took the fans back, so take them again at the next update
                if (c.HoldFailures < MaxHoldFailures)
                    _log("Fan " + (c.Fan.Index + 1) + " is not following any more; taking control again.");
                else
                {
                    c.SmoothAgainAt = _now + SmoothRestSeconds;
                    _log("Fan " + (c.Fan.Index + 1) + " does not follow smooth speeds. Using the faster stage for " + SmoothRestSeconds / 60 + " minutes.");
                }
            }
        }

        private void CheckForDrift()
        {
            foreach (var c in _channels.Where(c => c.Applied != null && !c.Applied.Smooth))
            {
                var level = c.Applied;
                bool off = level.Held
                    ? _hold == null && !(c.Fan.Rpm.HasValue && BetweenScan.InGap(c.Fan.Rpm.Value, level.LowRpm, level.HighRpm))
                    : c.Fan.State.HasValue && c.Fan.State != level.ReadsAs && c.Fan.State != level.Stage
                        && !(level.Stage == 0 && _now - c.SetAt < StopSeconds);
                c.DriftingSince = off ? c.DriftingSince ?? _now : (double?)null;
                if (off)
                    c.Fan.Watched = WatchPolls;
                if (!off || _now - c.DriftingSince.Value < (level.Held ? HeldDriftSeconds : DriftSeconds))
                    continue;

                if (level.Held)
                {
                    HoldFailed(c);
                    c.Applied = null;
                }
                else
                {
                    // The BIOS took the fans back, for example after sleep.
                    _log("Fan " + (c.Fan.Index + 1) + " is not at its stage any more; taking control again.");
                    _inControl = false;
                }
                c.DriftingSince = null;
            }
        }

        private void HoldFailed(Channel c)
        {
            c.HoldFailures = _now - c.HeldSince >= GoodHoldSeconds ? 1 : c.HoldFailures + 1;
            c.HeldSince = null;
            _log("Fan " + (c.Fan.Index + 1) + " did not keep the speed between its stages (" + c.HoldFailures + " of " + MaxHoldFailures + ").");
        }

        private void StartHold()
        {
            var held = _channels.Where(c => c.Applied != null && c.Applied.Held).ToList();
            _holdTargets = held.Select(c => new SpeedHold.Target
            {
                Fan = c.Fan,
                LowStage = c.Applied.Stage,
                HighStage = c.Applied.HighStage,
                LowRpm = c.Applied.LowRpm,
                HighRpm = c.Applied.HighRpm,
                Aim = c.Applied.Aim,
            }).ToList();
            var others = _channels.Where(c => c.Applied != null && !c.Applied.Held).ToDictionary(c => c.Fan, c => c.Applied.Stage);
            _hold = SpeedHold.Run(_hw, _holdTargets, others, held.Max(c => c.Applied.BiosSeconds), () => _now).GetEnumerator();
            ContinueHold();
        }

        private void ContinueHold()
        {
            if (_hold.MoveNext())
                return;
            _hold = null;
            foreach (var t in _holdTargets)
            {
                var c = For(t.Fan);
                if (t.Held.HasValue && BetweenScan.InGap(t.Held.Value, c.Applied.LowRpm, c.Applied.HighRpm))
                {
                    c.HeldSince = _now;
                    continue;
                }
                HoldFailed(c);
                _inControl = false; // it may have ended at any point, so set every fan again at the next update
            }
        }
    }
}
