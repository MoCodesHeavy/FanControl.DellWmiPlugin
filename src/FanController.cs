using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Turns the percentages FanControl asks for into fan levels, and keeps them there.</summary>
    internal sealed class FanController
    {
        internal const float EmergencyTemp = 95;    // °C: top speed regardless of the curve...
        private const float EmergencyOverTemp = 90; // ...until it has cooled down to this
        private const double RescueAfter = 15;      // seconds that full speed gets to help before the BIOS may try...
        private const float RescuedTemp = 85;       // ...until it has cooled down to this...
        private const double RescueSettles = 3, RescueShare = 0.97, FastShare = 0.9; // ...or turns out to blow less...
        private const double RescueAgainSeconds = 1800;            // ...and then not again for a while
        private const double DriftSeconds = 20;     // reported stages lag behind for several seconds
        private const double HeldDriftSeconds = 10;
        private const double WrongSpeedSeconds = 60; // without getting any closer
        private const double StandstillSeconds = 20;
        private const float WrongRpm = 400, WrongShare = 0.25f, CloserRpm = 100;
        private const double PushSeconds = 4;
        private const double BarredSeconds = 600;
        private const int MaxRefusals = 5;          // in a row
        private const double FollowSeconds = 1.5, LongestAsk = 60;
        private const double ShortestPeace = 1800, LongestPeace = 4 * 3600;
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
            public double? WrongStageSince, WrongSpeedSince;
            public float LeastMiss = float.PositiveInfinity;
            public double SetAt;
            /// <summary>True if it has been where it should be since then.</summary>
            public bool Obeyed;
            /// <summary>True if it does not turn whatever is sent, although others do: it is broken, or not there at all.</summary>
            public bool Dead;
            /// <summary>True if it has run as it should at some time.</summary>
            public bool Ran;
            /// <summary>The fastest it has been seen at its top stage.</summary>
            public float TopSeen;
            public Struggle Struggle;
            public double PushUntil;
            public readonly HashSet<int> AcceptedStages = new HashSet<int>();
            public readonly Dictionary<FanLevel, float> AcceptedRpm = new Dictionary<FanLevel, float>();
            public readonly Dictionary<int, int> Refusals = new Dictionary<int, int>();
            public readonly Dictionary<int, double> BarredUntil = new Dictionary<int, double>();
            public int HoldFailures;
            public double? HeldSince;
            public SpeedGlide Glide;
            public double SmoothAgainAt;
            public double SmoothRest = SmoothRestSeconds;
        }

        private readonly FanHardware _hw;
        private readonly Action<string> _log;
        private readonly List<Channel> _channels;
        private bool _inControl;
        private bool _emergency;
        private bool _refusalLogged;
        private int _refusedTakes;
        private double _askAgainAt;
        private double? _strandedSince;
        private IEnumerator<bool> _hold;
        private List<SpeedHold.Target> _holdTargets;
        private double _now;
        private double _repeatedAt;
        private bool _repeatLogged;
        private double _aloneUntil = double.NegativeInfinity;
        private double _peace = ShortestPeace;
        private double? _hotSince, _rescuedSince;
        private double _rescueFrom = double.NegativeInfinity;
        private double _rescueRest = RescueAgainSeconds;
        private bool _rescueLogged;

        public FanController(FanHardware hw, ScanResult scan, Action<string> log, bool smooth = true)
        {
            _hw = hw;
            _log = log;
            _channels = hw.Fans.Select(f => new Channel
            {
                Fan = f,
                Plan = LevelPlanFor(f, scan, smooth),
                Struggle = new Struggle(scan != null && scan.Repeats ? Struggle.Quickest : (double?)null),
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

        /// <summary>A fan that used to run and can't be made to turn any more; null if all is well.</summary>
        public FanChannel Broken { get; private set; }

        /// <summary>Set if the whole laptop stands still for a moment at every call to the BIOS.</summary>
        public bool Slow { get; set; }

        /// <summary>True while something is so hot that the curve no longer counts.</summary>
        public bool Emergency => _emergency;

        /// <summary>True while the BIOS has the fans because full speed was not enough.</summary>
        public bool Rescuing => _rescuedSince.HasValue;

        /// <summary>True while a BIOS that would not let go of its fans is left alone.</summary>
        public bool LeftAlone { get; private set; }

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
                _rescuedSince = null;
                Idle();
                return;
            }
            if (_now < _aloneUntil)
            {
                _hw.GiveToBios();
                return;
            }
            LeftAlone = false;

            float? hottest = _hw.Hottest;
            if (hottest >= EmergencyTemp)
                _emergency = true;
            else if (hottest <= EmergencyOverTemp)
                _emergency = false;
            if (Rescue(hottest))
                return;

            CheckForDrift();
            if (LeftAlone)
                return;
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
                {
                    Repeat();
                    Glide();
                }
                return;
            }
            // A BIOS that never hands over is asked less and less often, but told at once if something changes.
            if (!_inControl && _now < _askAgainAt && _channels.All(c => wanted[c] == (c.Applied ?? c.Refused)))
                return;
            if (_hold != null)
            {
                // Cut off halfway: the BIOS may have control at this moment, and the other fans may be mid-swing.
                _hold = null;
                _inControl = false;
            }

            if (!_inControl)
            {
                bool follows = !Slow && _hw.RealFans.All(f => For(f).Applied != null && (f.State == For(f).Applied.Stage || f.State == For(f).Applied.ReadsAs));
                foreach (var c in _channels)
                    c.Applied = null; // so that a call failing below is made up for at the next update
                // If refused, the stages are sent all the same, as some BIOSes may listen to them, and all is repeated
                // at the next update.
                _inControl = _hw.TakeFromBios();
                if (!_inControl && !_refusalLogged)
                    _log("The BIOS rejected the command that hands over fan control.");
                _refusalLogged = !_inControl;
                _refusedTakes = _inControl ? 0 : _refusedTakes + 1;
                // Some BIOSes keep the switch to themselves, and still follow a stage until they think of something else.
                _askAgainAt = _refusedTakes < MaxRefusals ? 0 : _now + (follows ? FollowSeconds : Math.Min(LongestAsk, _refusedTakes));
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
                NoteAnswer(c, wanted[c].Stage, done);
                c.WrongStageSince = c.WrongSpeedSince = null;
                c.LeastMiss = float.PositiveInfinity;
                c.SetAt = now;
                c.Obeyed = false;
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

        /// <summary>
        /// Some BIOSes can run their fans faster than the fastest stage they offer. So if full speed does not get the heat down,
        /// they get the fans for as long as they do better with them. True while the BIOS has them.
        /// </summary>
        private bool Rescue(float? hottest)
        {
            if (_rescuedSince.HasValue)
            {
                bool slower = _now - _rescuedSince >= RescueSettles && _hw.RealFans.Any(f => !(f.Rpm >= RescueShare * For(f).TopSeen));
                if (hottest > RescuedTemp && !(slower && hottest >= EmergencyOverTemp))
                    return _hw.GiveToBios() || true;
                if (slower && hottest >= EmergencyOverTemp)
                {
                    _rescueFrom = _now + _rescueRest;
                    _rescueRest = Math.Min(LongestPeace, 2 * _rescueRest);
                }
                _rescuedSince = null;
                return false;
            }

            // Without a speed there is no telling who does better, and a fan on its way up has not shown yet what it can do.
            foreach (var c in _channels.Where(c => c.Applied == c.Plan.Top && _inControl && c.Fan.Rpm > c.TopSeen))
                c.TopSeen = c.Fan.Rpm.Value;
            bool allOut = _inControl && _channels.All(c => c.Applied == c.Plan.Top)
                && _hw.RealFans.All(f => f.Rpm >= FastShare * For(f).Plan.Top.Rpm);
            _hotSince = allOut && hottest >= EmergencyTemp ? _hotSince ?? _now : (double?)null;
            if (_hotSince == null || _now - _hotSince < RescueAfter || _now < _rescueFrom)
                return false;
            if (!_rescueLogged)
                _log("Full speed does not get it below " + EmergencyTemp + " °C, so the BIOS gets the fans until it is cooler, unless it runs them slower.");
            _rescueLogged = true;
            _rescuedSince = _now;
            _hotSince = null;
            Release();
            return true;
        }

        private FanLevel Wanted(Channel c)
        {
            if (_emergency || _now < c.PushUntil)
                return c.Plan.Top;
            float percent = PercentFor(c);
            var level = c.Plan.Pick(percent);
            // Off is for whoever asked for it. The other fan may cool something this curve knows nothing about.
            if (c.Requested == null && level == c.Plan.Levels[0])
                level = c.Plan.Levels[1];
            if (level.Smooth && c.HoldFailures >= MaxHoldFailures && _now >= c.SmoothAgainAt)
                c.HoldFailures = 0; // whatever kept the fan from following may be over, such as a slow wake from sleep
            // Repeating things does not go together with a speed that only lasts as long as nothing is said.
            if ((level.Held || level.Smooth) && c.HoldFailures >= MaxHoldFailures || (level.Held && RepeatEvery.HasValue))
                level = c.Plan.StageAbove(level);
            double until;
            while (!level.Held && !level.Smooth && level != c.Plan.Top && c.BarredUntil.TryGetValue(level.Stage, out until) && _now < until)
                level = c.Plan.StageAbove(level);
            return level;
        }

        /// <summary>A stage that the BIOS refuses again and again is left out for a while. The next faster one does no harm.</summary>
        private void NoteAnswer(Channel c, int stage, bool accepted)
        {
            int refusals;
            c.Refusals.TryGetValue(stage, out refusals);
            c.Refusals[stage] = accepted ? 0 : refusals + 1;
            if (accepted || refusals + 1 < MaxRefusals)
                return;
            c.Refusals[stage] = 0;
            c.BarredUntil[stage] = _now + BarredSeconds;
        }

        private double? RepeatEvery => _channels.Min(c => c.Struggle.RepeatEvery);

        private void Repeat()
        {
            if (_hold != null || !RepeatEvery.HasValue || _now - _repeatedAt < RepeatEvery.Value - 0.5)
                return;
            _repeatedAt = _now;
            if (!Slow)
                _hw.Repeat();
            // That would be a few seconds of standstill every time. A fan that isn't there does not count, though.
            else if (_channels.All(c => c.Fan.Stands) || _channels.Any(c => c.Struggle.RepeatEvery.HasValue && !c.Fan.Stands))
                LeaveAlone();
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
                if (c.Glide.Proven && _now - c.Glide.Since >= GoodHoldSeconds)
                    c.SmoothRest = SmoothRestSeconds;
                if (!c.Glide.Lost)
                    continue;

                c.HoldFailures++;
                c.Struggle.Lose(_now, c.Glide.Proven ? _now - c.Glide.Since : 0); // a BIOS that helps itself to the fans does so at any speed
                c.Glide = null;
                c.Applied = null;
                _inControl = false; // most likely the BIOS took the fans back, so take them again at the next update
                if (c.HoldFailures < MaxHoldFailures)
                {
                    if (c.Struggle.News)
                        _log("Fan " + (c.Fan.Index + 1) + " is not following any more; taking control again.");
                }
                else
                {
                    c.SmoothAgainAt = _now + c.SmoothRest;
                    _log("Fan " + (c.Fan.Index + 1) + " does not follow smooth speeds. Using the faster stage for " + c.SmoothRest / 60 + " minutes.");
                    c.SmoothRest = Math.Min(LongestPeace, 2 * c.SmoothRest);
                    if (RepeatEvery.HasValue)
                        c.Struggle.Settle(); // so repeating everything did not help either
                }
            }
        }

        private void CheckForDrift()
        {
            foreach (var c in _channels.Where(c => c.Applied != null && !c.Applied.Smooth))
            {
                var level = c.Applied;
                if (!level.Held)
                {
                    CheckStage(c, level);
                    if (!_inControl)
                        return; // all of them are told again anyway
                    continue;
                }
                bool off = _hold == null && !(c.Fan.Rpm.HasValue && BetweenScan.InGap(c.Fan.Rpm.Value, level.LowRpm, level.HighRpm));
                c.DriftingSince = off ? c.DriftingSince ?? _now : (double?)null;
                if (!off || _now - c.DriftingSince.Value < HeldDriftSeconds)
                    continue;
                HoldFailed(c);
                c.Applied = null;
                c.DriftingSince = null;
            }
        }

        /// <summary>
        /// Two things give away that the BIOS took a fan back: the stage it reports, and the speed. Some report the old stage
        /// all the same, so the speed counts as well where it is known what it should be.
        /// </summary>
        private void CheckStage(Channel c, FanLevel level)
        {
            var fan = c.Fan;
            if (c.Dead && fan.Stands)
                return;
            if (c.Dead && Broken == fan)
                Broken = null;
            c.Dead = false;
            bool wrongStage = fan.State.HasValue && fan.State != level.ReadsAs && fan.State != level.Stage && !c.AcceptedStages.Contains(fan.State.Value)
                && !(level.Stage == 0 && _now - c.SetAt < StopSeconds);
            float accepted, miss = 0;
            if (c.Plan.KnowsSpeeds && fan.Rpm.HasValue)
            {
                miss = Math.Abs(fan.Rpm.Value - level.Rpm);
                if (c.AcceptedRpm.TryGetValue(level, out accepted))
                    miss = Math.Min(miss, Math.Abs(fan.Rpm.Value - accepted));
            }
            bool wrongSpeed = miss > Math.Max(WrongRpm, WrongShare * level.Rpm);
            bool stands = wrongSpeed && fan.Stands;

            c.WrongStageSince = wrongStage ? c.WrongStageSince ?? _now : (double?)null;
            if (!wrongSpeed)
            {
                c.WrongSpeedSince = null;
                c.LeastMiss = float.PositiveInfinity;
            }
            else if (miss <= c.LeastMiss - CloserRpm || c.WrongSpeedSince == null)
            {
                c.WrongSpeedSince = _now; // still on its way
                c.LeastMiss = miss;
            }
            if (wrongStage || wrongSpeed)
                fan.Watched = WatchPolls;
            else
            {
                c.Obeyed = true;
                c.Ran |= c.Plan.KnowsSpeeds && level.Rpm > 0 && fan.Rpm.HasValue;
                c.Struggle.Calm(_now);
            }
            if (_now - c.WrongStageSince >= DriftSeconds || _now - c.WrongSpeedSince >= (stands ? StandstillSeconds : WrongSpeedSeconds))
                Lost(c, level, wrongStage, wrongSpeed, stands);
        }

        private void Lost(Channel c, FanLevel level, bool wrongStage, bool wrongSpeed, bool stands)
        {
            bool goOn = c.Struggle.Lose(_now, c.Obeyed ? Math.Min(c.WrongStageSince ?? _now, c.WrongSpeedSince ?? _now) - c.SetAt : 0);
            if (c.Struggle.News)
                _log("Fan " + (c.Fan.Index + 1) + " is not at its stage any more; taking control again."); // for example after sleep
            if (goOn)
            {
                if (RepeatEvery.HasValue && !_repeatLogged)
                    _log("The BIOS keeps taking its fans back, so the plugin repeats every " + Math.Round(RepeatEvery.Value) + " seconds what it wants.");
                _repeatLogged |= RepeatEvery.HasValue;
                if (stands)
                    c.PushUntil = _now + PushSeconds; // an old fan may need more to start than to keep going
                _inControl = false;
            }
            else if (c.Fan.Stands && _hw.Fans.Any(f => f.Rpm.HasValue && !f.Stands))
            {
                c.Dead = true;
                c.Struggle.Settle();
                if (c.Ran)
                    Broken = c.Fan;
                _log("Fan " + (c.Fan.Index + 1) + (c.Ran ? " does not turn any more, whatever the plugin does." : " has never turned, so it is probably not there."));
            }
            else if (!wrongStage || (c.Plan.KnowsSpeeds && !wrongSpeed && c.Fan.Rpm.HasValue))
            {
                // Either the speed or the stage is right, so this is simply how this fan is by now.
                if (wrongStage)
                    c.AcceptedStages.Add(c.Fan.State.Value);
                if (wrongSpeed)
                {
                    c.AcceptedRpm[level] = c.Fan.Rpm.Value;
                    _log("Fan " + (c.Fan.Index + 1) + " runs at " + Math.Round(c.Fan.Rpm.Value) + " RPM instead of " + Math.Round(level.Rpm) + ", and nothing changes that." +
                        (c.Plan.Measured ? " To measure it again, delete " + ScanStore.ScanFileName + " and restart FanControl." : ""));
                }
                c.Struggle.Settle();
            }
            else
                LeaveAlone();
            c.WrongStageSince = c.WrongSpeedSince = null;
            c.LeastMiss = float.PositiveInfinity;
        }

        /// <summary>Everything has been tried. It is the BIOS that keeps the laptop cool now, as it does without this plugin.</summary>
        private void LeaveAlone()
        {
            LeftAlone = true;
            _aloneUntil = _now + _peace;
            _log("This BIOS does not let go of its fans, whatever the plugin does. Leaving them to it for " + Math.Round(_peace / 60) + " minutes.");
            _peace = Math.Min(LongestPeace, 2 * _peace);
            _repeatLogged = false;
            foreach (var c in _channels)
                c.Struggle.Settle();
            Release();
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
