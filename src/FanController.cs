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
        private const int MaxHoldFailures = 3;

        private sealed class Channel
        {
            public FanChannel Fan;
            public LevelPlan Plan;
            public float? Requested;
            public FanLevel Applied;
            public double? DriftingSince;
            public int HoldFailures;
        }

        private readonly FanHardware _hw;
        private readonly int _holdSeconds;
        private readonly Action<string> _log;
        private readonly List<Channel> _channels;
        private bool _inControl;
        private bool _emergency;
        private IEnumerator<bool> _hold;
        private List<SpeedHold.Target> _holdTargets;
        private double _now;

        public FanController(FanHardware hw, ScanResult scan, Action<string> log)
        {
            _hw = hw;
            _log = log;
            _holdSeconds = scan?.HoldSeconds ?? 0;
            _channels = hw.Fans.Select(f => new Channel
            {
                Fan = f,
                Plan = LevelPlanFor(f, scan),
            }).ToList();
        }

        private static LevelPlan LevelPlanFor(FanChannel fan, ScanResult scan)
        {
            var measured = scan?.Fans.Find(f => f.Number == fan.Index + 1);
            return (measured != null ? LevelPlan.From(measured) : null) ?? LevelPlan.Unscanned(fan);
        }

        public LevelPlan PlanFor(FanChannel fan) => For(fan).Plan;
        public float? RequestedFor(FanChannel fan) => For(fan).Requested;
        private Channel For(FanChannel fan) => _channels.Find(c => c.Fan == fan);

        /// <summary>Asks for a percentage, or with null gives this fan up. Takes effect at the next <see cref="Tick"/>.</summary>
        public void Request(FanChannel fan, float? percent) => For(fan).Requested = percent;

        /// <summary>Gives all fans back to the BIOS, but remembers the requests.</summary>
        public void Release()
        {
            _hold = null;
            _hw.GiveToBios();
            _inControl = false;
            foreach (var c in _channels)
                c.Applied = null;
        }

        /// <summary>Call after every <see cref="FanHardware.Poll"/>, and after a request to apply it at once.</summary>
        public void Tick(double now)
        {
            _now = now;
            if (_channels.All(c => c.Requested == null))
            {
                if (_inControl)
                    Release();
                return;
            }

            float? cpu = _hw.CpuTemp?.Value;
            if (cpu >= EmergencyTemp)
                _emergency = true;
            else if (cpu <= EmergencyOverTemp)
                _emergency = false;

            CheckForDrift();
            var wanted = _channels.ToDictionary(c => c, Wanted);

            if (_hold != null && _channels.All(c => wanted[c] == c.Applied))
            {
                ContinueHold();
                return;
            }
            var changed = _channels.Where(c => wanted[c] != c.Applied).ToList();
            if (_inControl && changed.Count == 0)
                return;
            _hold = null;

            if (!_inControl)
            {
                if (!_hw.TakeFromBios())
                    _log("The BIOS rejected the command that hands over fan control.");
                _inControl = true;
                changed = _channels;
            }

            bool newHold = false;
            foreach (var c in changed)
            {
                var level = wanted[c];
                c.DriftingSince = null;
                if (level.Held)
                    newHold = true;
                else if (!_hw.SetStage(c.Fan, level.Stage))
                    continue; // tried again at the next update
                c.Applied = level;
            }
            if (newHold)
                StartHold();
        }

        private FanLevel Wanted(Channel c)
        {
            if (_emergency)
                return c.Plan.Top;
            // The BIOS switch covers every fan, so one without a control would be stuck at whatever it was doing.
            float percent = c.Requested ?? _channels.Max(o => o.Requested ?? 0);
            var level = c.Plan.Pick(percent);
            return level.Held && c.HoldFailures >= MaxHoldFailures ? c.Plan.StageAbove(level) : level;
        }

        private void CheckForDrift()
        {
            foreach (var c in _channels.Where(c => c.Applied != null))
            {
                var level = c.Applied;
                bool off = level.Held
                    ? _hold == null && !(c.Fan.Rpm.HasValue && BetweenScan.InGap(c.Fan.Rpm.Value, level.LowRpm, level.HighRpm))
                    : c.Fan.State.HasValue && c.Fan.State != level.ReadsAs;
                c.DriftingSince = off ? c.DriftingSince ?? _now : (double?)null;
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
            c.HoldFailures++;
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
                Aim = (c.Applied.LowRpm + c.Applied.HighRpm) / 2,
            }).ToList();
            var others = _channels.Where(c => c.Applied != null && !c.Applied.Held).ToDictionary(c => c.Fan, c => c.Applied.Stage);
            _hold = SpeedHold.Run(_hw, _holdTargets, others, _holdSeconds, () => _now).GetEnumerator();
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
                    continue;
                HoldFailed(c);
                c.Applied = null; // chosen again at the next update
            }
        }
    }
}
