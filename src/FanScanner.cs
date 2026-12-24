using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    internal enum ScanState { Waiting, Running, Finished, GaveUp }

    /// <summary>
    /// Runs every fan stage once and measures what it does. Advanced by <see cref="Tick"/> about once a second,
    /// after <see cref="FanHardware.Poll"/>. The caller must leave the fans alone while it is running.
    /// </summary>
    internal sealed class FanScanner
    {
        /// <summary>The first step. Only listens: the fans are still with the BIOS.</summary>
        public const string Listening = "BIOS control";
        public const float StopTemp = 85;
        private const float StartTemp = 70;
        private const double SettleInSeconds = 15;
        private const double CoolSeconds = 10;
        private const double RetrySeconds = 600;
        private const double LongestPause = 10;
        private const int MaxAttempts = 3;
        private const float MinGapRpm = 800;
        private const float MinGapRatio = 1.3f;

        private readonly FanHardware _hw;
        private readonly Func<bool> _letGo;
        private readonly Action<string> _checkpoint;
        private readonly Action<string> _log;
        private readonly bool _smooth;

        private IEnumerator<bool> _steps;
        private List<TempChannel> _guarded;
        private double _now;
        private double _started;
        private double? _firstTick;
        private double? _coolSince;
        private double _notBefore;
        private int _attempts;
        private int _missedCpu;
        private string _spoiled;
        private bool _repeating;
        private double _repeatedAt;

        public ScanState State { get; private set; }
        public ScanResult Result { get; private set; }

        /// <param name="letGo">Called right before a scan starts; whoever drives the fans gives them back to the BIOS here. False if that failed.</param>
        /// <param name="checkpoint">
        /// Called with the name of each step before it is taken. When the scan has ended, the BIOS normally has its fans
        /// back, but see <see cref="FanHardware.WithBios"/>: the caller has to keep trying if it hasn't.
        /// </param>
        /// <param name="smooth">Also try to glide between the stages; see <see cref="SpeedGlide"/>.</param>
        public FanScanner(FanHardware hw, Func<bool> letGo, Action<string> checkpoint, Action<string> log, bool smooth = false)
        {
            _smooth = smooth;
            _hw = hw;
            _letGo = letGo;
            _checkpoint = checkpoint;
            _log = log;
        }

        public ScanState Tick(double now)
        {
            double pause = _firstTick.HasValue ? now - _now : 0;
            _now = now;
            _firstTick = _firstTick ?? now;

            if (State == ScanState.Waiting && ReadyToStart())
                Start();
            else if (State == ScanState.Running)
                Advance(pause);
            return State;
        }

        /// <summary>Stops a running scan and gives the fans back to the BIOS. Safe to call at any time.</summary>
        public void Stop(string reason)
        {
            if (State != ScanState.Running)
                return;
            _hw.GiveToBios();
            _steps = null;
            Result = null;
            _coolSince = null;
            _notBefore = _now + RetrySeconds;
            State = _attempts < MaxAttempts ? ScanState.Waiting : ScanState.GaveUp;
            _log("Fan scan stopped: " + reason + (State == ScanState.Waiting ? " It will be tried again later." : " It will be tried again at the next start."));
        }

        private bool ReadyToStart()
        {
            float? cpu = _hw.CpuTemp?.Value;
            if (_hw.Fans.Count == 0 || !cpu.HasValue || cpu.Value > StartTemp)
            {
                _coolSince = null;
                return false;
            }
            _coolSince = _coolSince ?? _now;
            return _now - _coolSince.Value >= CoolSeconds && _now - _firstTick.Value >= SettleInSeconds && _now >= _notBefore;
        }

        private void Start()
        {
            if (!_letGo())
                return;
            _attempts++;
            _started = _now;
            _missedCpu = 0;
            _spoiled = null;
            _repeating = false;
            // A sensor already past the limit on a cool, idle laptop is stuck, not hot.
            _guarded = _hw.Temps.Where(t => !(t.Value >= StopTemp)).ToList();
            Result = new ScanResult { Switch = _hw.Switch.Name };
            foreach (var fan in _hw.Fans)
                Result.Fans.Add(new FanScan { Number = fan.Index + 1 });
            State = ScanState.Running;
            _log("Fan scan started. The fans will change speed for a few minutes.");
            _steps = Steps().GetEnumerator();
            Advance(0);
        }

        private void Advance(double pause)
        {
            var hot = _guarded.FirstOrDefault(t => t.Value >= StopTemp);
            _missedCpu = _hw.CpuTemp.Value.HasValue ? 0 : _missedCpu + 1;
            if (hot != null)
                Stop(hot.Label + " reached " + hot.Value + " °C.");
            else if (_missedCpu >= 3)
                Stop("the CPU temperature can't be read.");
            else if (pause > LongestPause)
                Stop("the laptop was asleep.");
            else
            {
                Result.Trace.Add(new TracePoint { Second = (int)Math.Round(_now - _started), Rpm = _hw.Fans.Select(f => (int?)f.Rpm).ToArray() });
                if (_repeating && _now - _repeatedAt >= Struggle.Quickest - 0.5)
                {
                    _repeatedAt = _now;
                    _hw.Repeat();
                }
                if (_steps.MoveNext())
                    return;
                if (_spoiled != null)
                {
                    Stop(_spoiled);
                    return;
                }
                _hw.GiveToBios();
                State = ScanState.Finished;
            }
        }

        private void Step(string name)
        {
            _checkpoint(name);
            // The step starts with the reading just taken; two steps in one update share it.
            var point = Result.Trace[Result.Trace.Count - 1];
            point.Step = point.Step == null ? name : point.Step + ", " + name;
        }

        private IEnumerable<bool> Steps()
        {
            var fans = _hw.Fans;
            Func<FanChannel, FanScan> scanOf = f => Result.Fans[fans.IndexOf(f)];

            Step(Listening);
            var watch = new SettleWatch(fans, _now);
            while (!watch.Done(_now))
                yield return true;
            foreach (var f in fans)
                scanOf(f).BiosRpm = watch.Speed(f);

            Step("Taking control");
            Result.SwitchAccepted = Insist(_hw.TakeFromBios);
            if (Result.SwitchAccepted && fans.Any(f => IsBetweenListed(f, scanOf(f).BiosRpm)))
            {
                watch = new SettleWatch(fans, _now);
                do
                    yield return true;
                while (!watch.Done(_now));
                foreach (var f in fans)
                    scanOf(f).BiosRpmHeld = watch.Speed(f);
            }

            foreach (var f in fans)
                for (int s = 0; s <= (f.NominalRpm != null ? f.NominalRpm.Length - 1 : f.TopStage); s++)
                    scanOf(f).Stages.Add(new StageScan { Stage = s, Listed = f.Listed(s) });
            if (!Result.SwitchAccepted)
                yield break;

            foreach (var step in Stages(fans, scanOf, ""))
                yield return step;
            if (_spoiled != null)
                yield break;
            if (fans.All(f => LevelPlan.From(scanOf(f)) == null))
            {
                // Nothing followed. Either it can't, or the BIOS took everything back before it could.
                _repeating = true;
                foreach (var step in Stages(fans, scanOf, " again"))
                    yield return step;
                if (_spoiled != null)
                    yield break;
                Result.Repeats = _repeating = fans.Any(f => LevelPlan.From(scanOf(f)) != null);
            }

            if (_smooth)
            {
                Result.SmoothTested = true;
                var tests = fans.Select(f => Glides(f, scanOf(f)).GetEnumerator()).ToList();
                if (tests.Count(t => t.MoveNext()) > 0)
                {
                    // All fans at once: unlike the BIOS switch, a stage concerns only one fan.
                    do
                    {
                        yield return true;
                        tests.RemoveAll(t => !t.MoveNext());
                    }
                    while (tests.Count > 0);
                }
                // Gliding gives every speed in the gap, so one more level in it would add nothing.
                if (Result.Fans.Any(f => f.SmoothGaps().Any()))
                    yield break;
            }
            if (Result.Repeats)
                yield break; // no speed can be held on a BIOS that has to be told everything again and again

            foreach (var step in HeldSpeeds(fans, scanOf))
                yield return step;
        }

        /// <summary>Runs one stage after another, on all fans that have it at the same time.</summary>
        private IEnumerable<bool> Stages(List<FanChannel> fans, Func<FanChannel, FanScan> scanOf, string again)
        {
            SettleWatch watch;
            for (int n = 1; n <= fans.Max(f => f.TopStage); n++)
            {
                int s = n;
                Step("Stage " + s + again);
                var running = fans.Where(f => s <= f.TopStage && Insist(() => _hw.SetStage(f, s))).ToList();
                watch = new SettleWatch(running, _now);
                do
                    yield return true;
                while (!watch.Done(_now));
                foreach (var f in running)
                {
                    scanOf(f).Stage(s).Measured = watch.Speed(f);
                    scanOf(f).Stage(s).State = f.State;
                }
                if (s > FanHardware.AssumedTopStage && _hw.CpuTemp.Value > StartTemp)
                {
                    // If this stage hands back to the BIOS, a busy BIOS can happen to run the fan at just the listed speed.
                    _spoiled = "the CPU got too warm to judge stage " + s + ".";
                    yield break;
                }
            }
        }

        /// <summary>Tries to catch a fan at a speed between two stages.</summary>
        private IEnumerable<bool> HeldSpeeds(List<FanChannel> fans, Func<FanChannel, FanScan> scanOf)
        {
            SettleWatch watch;
            foreach (int biosSeconds in new[] { 0, 1 })
            {
                var targets = GapTargets(scanOf);
                if (targets.Count == 0)
                    yield break;
                Step("Back to stage " + targets[0].LowStage);
                foreach (var t in targets)
                    _hw.SetStage(t.Fan, t.LowStage);
                watch = new SettleWatch(targets.Select(t => t.Fan), _now);
                do
                    yield return true;
                while (!watch.Done(_now));

                Step("Holding a speed in between");
                // A fan that took no stage before won't take one now; it just keeps doing what it does.
                var others = fans.Where(f => targets.All(t => t.Fan != f) && scanOf(f).Stage(1).Measured.HasValue).ToDictionary(f => f, f => 1);
                foreach (var step in SpeedHold.Run(_hw, targets, others, biosSeconds, () => _now))
                    yield return step;

                foreach (var t in targets)
                    scanOf(t.Fan).Holds.Add(new BetweenScan { BiosSeconds = biosSeconds, Low = t.LowStage, High = t.HighStage, Aimed = t.Aim, Held = t.Held });
                if (targets.Any(t => LevelPlan.From(scanOf(t.Fan)).Levels.Any(l => l.Held)))
                    yield break;
            }
        }

        /// <summary>Tries every wide gap of one fan, fastest first because that is where the fan is by now.</summary>
        private IEnumerable<bool> Glides(FanChannel fan, FanScan scan)
        {
            var gaps = WideGaps(LevelPlan.From(scan));
            if (gaps.Count > 0)
                Step("Gliding between stages");
            foreach (var gap in gaps.OrderByDescending(g => g.Low.Rpm))
                foreach (var step in GlideTest.Run(_hw, fan, gap.Low, gap.High, scan, () => _now))
                    yield return step;
            if (scan.Stage(1)?.Measured != null)
                _hw.SetStage(fan, 1); // quiet while the others are still at it
        }

        /// <summary>Neighbouring stages far enough apart for a speed in between to be worth having.</summary>
        internal static List<(FanLevel Low, FanLevel High)> WideGaps(LevelPlan plan)
        {
            if (plan == null)
                return new List<(FanLevel, FanLevel)>();
            return plan.Levels.Skip(1).Zip(plan.Levels.Skip(2), (low, high) => (Low: low, High: high))
                .Where(g => g.High.Rpm - g.Low.Rpm >= MinGapRpm && g.High.Rpm >= MinGapRatio * g.Low.Rpm).ToList();
        }

        /// <summary>One refusal may be a hiccup, and the result of the scan is kept for good.</summary>
        private static bool Insist(Func<bool> command) => command() || command() || command();

        private static bool IsBetweenListed(FanChannel fan, float? rpm)
        {
            if (!(rpm > 0) || fan.NominalRpm == null)
                return false;
            return rpm < fan.NominalRpm[fan.TopStage] && fan.NominalRpm.All(listed => !FanScan.Close(listed, rpm.Value));
        }

        /// <summary>For each fan that has one, the widest gap between two neighbouring levels.</summary>
        private List<SpeedHold.Target> GapTargets(Func<FanChannel, FanScan> scanOf)
        {
            var targets = new List<SpeedHold.Target>();
            foreach (var fan in _hw.Fans)
            {
                var (low, high) = WideGaps(LevelPlan.From(scanOf(fan))).OrderByDescending(g => g.High.Rpm - g.Low.Rpm).FirstOrDefault();
                if (low == null)
                    continue;

                float aim = (low.Rpm + high.Rpm) / 2;
                float? bios = scanOf(fan).BiosRpm;
                // Aim away from the BIOS's own speed, or holding could not be told apart from the BIOS steering.
                if (bios.HasValue && Math.Abs(bios.Value - aim) < 0.12f * aim)
                    aim = low.Rpm + (bios.Value > aim ? 0.35f : 0.65f) * (high.Rpm - low.Rpm);
                targets.Add(new SpeedHold.Target { Fan = fan, LowStage = low.Stage, HighStage = high.Stage, LowRpm = low.Rpm, HighRpm = high.Rpm, Aim = (float)Math.Round(aim) });
            }
            return targets;
        }
    }
}
