using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanControl.Plugins;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// FanControl plugin for Dell machines whose SMM BIOS is only reachable over ACPI-WMI
    /// (the stock Dell plugin uses the legacy I/O-port interface, which these models lack).
    /// Exposes fan RPM, BIOS temperature sensors and a control per fan. The first time it runs on a
    /// laptop it measures what each fan stage does, and drives the fans by what it found.
    /// </summary>
    public sealed class DellWmiPlugin : IPlugin2, IDisposable
    {
        private readonly IPluginLogger _logger;
        private readonly IPluginDialog _dialog;
        private readonly Surroundings _world;
        private readonly Func<double> _clock;
        private readonly ScanStore _store;

        private readonly object _lock = new object();
        private SteadySmm _smm;
        private Machine _machine;
        private FanHardware _hw;
        private FanController _control;
        private FanScanner _scanner;
        private bool _exitHookAdded;
        private string _message;
        private bool _marked;
        private bool _strandedTold;
        private bool _smooth;
        private bool _taken;
        private HeatWatch _heat;
        private IReadOnlyList<int> _choices;
        private bool _heatFailed;
        private bool _stuckTold;
        private bool _aloneTold;
        private bool _brokenTold;
        private int _choicesFrom;
        private double _heatSavedAt;
        private double _restUntil;
        private double? _slowSince;
        private int _failures;
        private double _failingSince;
        private Rhythm _rhythm = new Rhythm();
        private int _breaks;
        private bool _leftBehind;
        private Watchdog _heir;
        private double _heirAt;
        private IDisposable _sleep;
        private IGuard _guard;
        private bool _guardTold;
        private IDashboard _dashboard;
        private Steering _steering = new Steering();
        private readonly Dictionary<FanChannel, float?> _curve = new Dictionary<FanChannel, float?>(); // what FanControl asks for
        private readonly Dictionary<string, Repeated> _repeated = new Dictionary<string, Repeated>();

        public DellWmiPlugin() : this(null, null) { }

        public DellWmiPlugin(IPluginLogger logger) : this(logger, null) { }

        public DellWmiPlugin(IPluginLogger logger, IPluginDialog dialog)
            : this(logger, dialog, Surroundings.Real()) { }

        internal DellWmiPlugin(IPluginLogger logger, IPluginDialog dialog, Surroundings world)
        {
            _logger = logger;
            _dialog = dialog;
            _world = world;
            _clock = world.Clock;
            _store = new ScanStore(world.Folder);
        }

        public string Name => "Dell WMI";

        public void Initialize()
        {
            if (!TryClose())
                return;
            lock (_lock)
            {
                try
                {
                    _restUntil = double.NegativeInfinity;
                    _slowSince = null;
                    _failures = 0;
                    _leftBehind = false;
                    _heir = null;
                    _rhythm = new Rhythm();
                    _breaks = -1;
                    Connect();
                    _machine = _world.Identify();
                    _hw = new FanHardware(_smm, BiosSwitch.For(_machine.Model));
                    Log("Initialized on " + _machine + ": " + _hw.Fans.Count + " fan(s), " + _hw.Temps.Count + " temperature sensor(s).");
                    PrepareScan();
                    PrepareHeatWatch();
                    PrepareForTheWorst();
                    PrepareDashboard();

                    if (!_exitHookAdded)
                    {
                        AppDomain.CurrentDomain.ProcessExit += (s, e) => Close();
                        _exitHookAdded = true;
                    }
                }
                catch (Exception ex)
                {
                    Log("Initialize failed: " + ex.Message);
                    CloseSmm();
                    _leftBehind = !(ex is UnauthorizedAccessException) && _store.WasTaken;
                    // Without a word, all the user would see is that there are no fans.
                    if (!(ex is UnauthorizedAccessException) && _store.WorkedBefore)
                        Tell("The Dell WMI plugin can't reach the fans, although it worked before on this laptop. Please restart FanControl, and if that doesn't help, the laptop.\n\nThe reason given is: " + ex.Message);
                    else if (ex is NotSupportedException)
                        Tell("This laptop does not have the Dell interface that this plugin needs, so it can't read or control the fans here.\n\n" +
                            "To stop this message, close FanControl and delete the plugin's folder:\n" + _store.Folder);
                    else if (ex is UnauthorizedAccessException)
                        Tell("The Dell WMI plugin can't reach the fans without administrator rights. Please run FanControl as administrator.");
                }
            }
        }

        /// <summary>FanControl may start before WMI does, so one failure means little. Least of all where it worked before.</summary>
        private void Connect()
        {
            int tries = _store.WorkedBefore ? 10 : 3;
            for (int n = 1; ; n++)
            {
                try
                {
                    _smm = new SteadySmm(_world.OpenBios, _clock);
                    if (VerifySignature(_smm))
                        return;
                    throw new NotSupportedException("Dell SMM signature not returned over WMI.");
                }
                catch (Exception ex) when (n < tries && !(ex is UnauthorizedAccessException))
                {
                    _smm?.Dispose();
                    _smm = null;
                    _world.Wait(1);
                }
            }
        }

        public void Load(IPluginSensorsContainer container)
        {
            if (_hw == null)
                return;

            foreach (var fan in _hw.Fans)
            {
                container.FanSensors.Add(new FanSensor(fan));
                if (_machine.Known)
                    container.ControlSensors.Add(new ControlSensor(this, fan));
            }
            foreach (var t in _hw.Temps)
                container.TempSensors.Add(new TempSensor(t));
            if (_heat == null)
                return;

            // FanControl can use any temperature sensor for a curve, whatever its value stands for.
            var heat = _heat;
            if (heat.HasMeter)
            {
                container.TempSensors.Add(new HeatSensor("Power", "Dell CPU Power (W)", () => heat.Watts));
                container.TempSensors.Add(new HeatSensor("Forecast", "Dell Heat Forecast", () => heat.Forecast));
            }
            foreach (var p in heat.Pilots)
                container.TempSensors.Add(new HeatSensor("Autopilot" + p.Name, "Dell Autopilot " + p.Name + " (fan %)", () => p.Percent.HasValue ? Math.Max(1, p.Percent.Value) : (float?)null));
        }

        public void Update()
        {
            lock (_lock)
            {
                if (_hw == null)
                {
                    LookAfterLeftBehind();
                    ShowMessage();
                    return;
                }
                HearDashboard();
                double started = _clock();
                _rhythm.Beat(started);
                // A plugin that can't reach the BIOS keeps quiet, so that the guard tries it its own way.
                if (_failures == 0)
                    _guard?.Beat(!_hw.WithBios);
                if (_breaks < 0 && !_hw.WithBios)
                    _breaks = _rhythm.Breaks; // a curve was quicker than the first update
                bool interrupted = _rhythm.Breaks != _breaks;
                if (started < _restUntil && !interrupted)
                {
                    TellDashboard();
                    return;
                }
                try
                {
                    // Some BIOSes wake up without knowing that the fans are theirs. And at the start, who knows what was before.
                    if (interrupted && _hw.WithBios && _machine.Known && _hw.Fans.Count > 0)
                        _hw.BeUnsure();
                    _breaks = _rhythm.Breaks;
                    if (interrupted || !_rhythm.Regular)
                        LeaveToBios();
                    _hw.Poll(Scanning, _smm.Slow);
                    if (_failures > 0)
                    {
                        _failures = 0;
                        LogNow("The BIOS answers again.", "update");
                        if (started - _failingSince > LongOutage)
                            _rhythm.Afresh(); // the guard may have given the fans back in the meantime
                    }
                    if (_rhythm.Regular)
                    {
                        if (_scanner != null && !TooSlowToScan(started))
                            Scan();
                        _control.Slow = _smm.Slow;
                        if (!Scanning)
                            _control.Tick(_clock());
                    }
                    WatchHeat();
                    Steer();
                    ClearMarker();
                    NoteWhoHasTheFans();
                    ReportStranded();
                    ShowMessage();
                }
                catch (Exception ex)
                {
                    LogRarely("update", "Update failed: " + ex.Message);
                    StopScan(ex.Message);
                    if (_failures == 0)
                        _failingSince = started;
                    if (++_failures >= BlindAfter)
                    {
                        _hw.Forget();
                        WatchHeat(); // so that the autopilots know that they see nothing
                        Steer();
                    }
                }
                if (_smm.Slow && !_hw.Alarming)
                    _restUntil = _clock() + Math.Min(LongestRest, RestShare * (_clock() - started));
                TellDashboard();
            }
        }

        // Each call to the BIOS stops the whole laptop until it is done. Where that takes long, the plugin asks less often.
        private const double RestShare = 9, LongestRest = 8, SlowPatience = 60;
        private const int BlindAfter = 3;
        private const double LongOutage = 30;
        private static readonly TimeSpan ClosePatience = TimeSpan.FromSeconds(5);

        // ---- sleep, crashes and freezes ------------------------------------------

        private void PrepareForTheWorst()
        {
            if (_hw.Fans.Count == 0 || !_machine.Known)
                return; // there is nothing that could be left behind
            try { _sleep = _world.WatchSleep?.Invoke(OnSleep); }
            catch (Exception ex) { Log("Windows does not announce sleep here (" + ex.Message + "). The plugin notices it afterwards."); }
            try
            {
                _guard = _world.StartGuard?.Invoke();
                Log(_guard != null ? "The guard is on duty. If FanControl crashes or freezes, it gives the fans back to the BIOS."
                    : "There is no " + Surroundings.GuardFileName + " next to the plugin, so nobody gives the fans back if FanControl crashes.");
            }
            catch (Exception ex) { Log("The guard could not be started: " + ex.Message); }
        }

        /// <summary>Called by Windows on a thread of its own. It doesn't wait for long, so neither can this.</summary>
        private void OnSleep(bool asleep)
        {
            if (!Monitor.TryEnter(_lock, SleepPatience))
                return;
            try
            {
                if (_hw == null)
                    return;
                if (!asleep)
                {
                    _rhythm.Afresh();
                    return;
                }
                NoticeBreak();
                _smm.Hurry();
                _rhythm.FallAsleep();
                LeaveToBios();
                _guard?.Beat(!_hw.WithBios);
            }
            catch (Exception ex) { LogRarely("sleep", "Giving the fans back before sleep failed: " + ex.Message); }
            finally { Monitor.Exit(_lock); }
        }

        private static readonly TimeSpan SleepPatience = TimeSpan.FromSeconds(1.5);

        /// <summary>For what can happen before the first update after waking up.</summary>
        private void NoticeBreak()
        {
            _rhythm.Beat(_clock());
            if (_breaks < 0 && _rhythm.Breaks == 0)
                return; // nothing has happened yet
            if (_rhythm.Breaks != _breaks && _hw.WithBios && _machine.Known && _hw.Fans.Count > 0)
                _hw.BeUnsure();
        }

        /// <summary>For the time around sleep. The requests are remembered, so the curves go on by themselves afterwards.</summary>
        private void LeaveToBios()
        {
            StopScan("the laptop was asleep.");
            _control.Release();
            ClearMarker();
            NoteWhoHasTheFans();
        }

        // ---- slow BIOSes ---------------------------------------------------------

        private bool TooSlowToScan(double now)
        {
            if (Scanning || !_smm.Slow)
            {
                _slowSince = null;
                return false;
            }
            _slowSince = _slowSince ?? now;
            if (now - _slowSince >= SlowPatience)
            {
                _scanner = null;
                Tell("This laptop's BIOS is slow: it stops everything for about " + Math.Round(_smm.CallSeconds * 1000) + " milliseconds whenever it is asked about the fans. " +
                    "So the plugin asks only every few seconds, and does not measure the fans. They run at the speeds that the BIOS lists.");
            }
            return true;
        }

        public void Close() => TryClose();

        /// <summary>False if the plugin is stuck in a call to the BIOS. Then nothing can be done, and FanControl must not get stuck as well.</summary>
        private bool TryClose()
        {
            // All under one lock, so that no update gets in between and takes the fans again.
            if (!Monitor.TryEnter(_lock, ClosePatience))
            {
                Log("A call to the BIOS hangs, so the fans could not be given back. The next start makes up for it.");
                return false;
            }
            try
            {
                if (_hw != null)
                    LetGo();
                SaveHeat();
                CloseSmm();
                return true;
            }
            finally { Monitor.Exit(_lock); }
        }

        public void Dispose() => Close();

        // ---- scan ----------------------------------------------------------------

        private bool Scanning => _scanner != null && _scanner.State == ScanState.Running;

        private void PrepareScan()
        {
            _scanner = null;
            _marked = false;
            _smooth = _store.SmoothWanted;
            if (!_machine.Known)
            {
                UsePlansFrom(null);
                Tell("The Dell WMI plugin can't find out which model this laptop is. Some need other commands than the rest, so it only shows the fans here and doesn't control them. Restarting FanControl may help.");
                return;
            }
            _taken = _store.WasTaken;
            if (_taken)
            {
                // They may be off, with nobody watching the temperature.
                Recover();
                Log("FanControl did not close properly last time. " + (_hw.WithBios ? "The fans are back under BIOS control." : "The BIOS does not take its fans back yet; trying on."));
            }
            string step = _store.TakeInterruptedStep();
            if (step != null)
            {
                if (step != FanScanner.Listening)
                    Recover();
                Tell("The last fan scan was cut off during \"" + step + "\". " + (_hw.WithBios ? "The fans are back under BIOS control. " : "") +
                    "The plugin will not scan again by itself.\n\nTo try again, delete this file and restart FanControl:\n" + _store.InterruptedFile +
                    "\n\nIf the laptop froze or restarted during the scan, please report the step named above instead.");
            }

            string problem;
            var scan = _store.Load(_machine.Model, _machine.Bios, out problem);
            if (problem != null)
                Log("Ignoring the saved fan scan: " + problem + ".");
            UsePlansFrom(scan);
            if (_hw.Fans.Count == 0)
            {
                Log("The BIOS reports no fans, so there is nothing to control. The temperatures can still be used.");
                return;
            }
            if (_smooth && scan != null && scan.SwitchAccepted && !scan.SmoothTested)
            {
                Log("Smooth speeds are wanted, but the saved fan scan did not test them.");
                scan = null; // its plans stay in use until there is a new one
            }

            if (scan == null && (step != null || _store.WasInterrupted))
                Log("No fan scan, because an earlier one was cut off. Delete " + _store.InterruptedFile + " to allow it.");
            else if (scan == null)
                _scanner = new FanScanner(_hw, LetGoForScan, Mark, Log, _smooth);
        }

        /// <summary>
        /// This start failed, and an earlier FanControl may have left the fans off. Curves need a restart, but the BIOS can
        /// have its fans as soon as it answers.
        /// </summary>
        private void LookAfterLeftBehind()
        {
            if (!_leftBehind)
                return;
            try
            {
                double now = _clock();
                bool done;
                if (_heir == null)
                {
                    var machine = _world.Identify();
                    if (!machine.Known)
                        return;
                    _heir = new Watchdog(_world.OpenBios, BiosSwitch.For(machine.Model));
                    _heir.Hear(true);
                    done = _heir.HangUp();
                }
                else
                    done = _heir.Tick(now - _heirAt);
                _heirAt = now;
                if (!done)
                    return;
                _leftBehind = false;
                if (!_heir.Gave)
                    return;
                _store.NoteTaken(false);
                Log("An earlier FanControl had left the fans behind. They are back under BIOS control.");
            }
            catch (Exception ex) { LogRarely("heir", "The BIOS does not answer yet: " + ex.Message); }
        }

        private void Recover()
        {
            _hw.RecoverFromCrash();
            if (_hw.WithBios)
                _breaks = _rhythm.Breaks; // so there is nothing left to be unsure about
        }

        /// <summary>A FanControl that was killed earlier may have left the fans at a stage, so the BIOS is told either way.</summary>
        private bool LetGoForScan()
        {
            if (_hw.WithBios)
                _hw.BeUnsure();
            return _control.Release();
        }

        private void Scan()
        {
            var state = _scanner.Tick(_clock());
            if (state == ScanState.Finished)
            {
                var scan = _scanner.Result;
                _scanner = null;
                Finish(scan);
            }
            else if (state == ScanState.GaveUp)
                _scanner = null;
        }

        private void Finish(ScanResult scan)
        {
            scan.Model = _machine.Model;
            scan.Bios = _machine.Bios;
            scan.CallMilliseconds = (int)Math.Round(_smm.CallSeconds * 1000);
            scan.Plugin = typeof(DellWmiPlugin).Assembly.GetName().Version.ToString(3);
            scan.Date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            UsePlansFrom(scan);

            string where;
            try
            {
                _store.Save(scan, ReportHtml.Write(scan));
                where = "Full report, which you can also share to help other owners of this laptop:\n" + _store.ReportFile;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                where = "The report could not be saved (" + ex.Message + "), so the scan will run again next time.";
            }

            if (!scan.SwitchAccepted)
                Tell("This laptop's BIOS refused to hand over fan control, so the fans were not scanned.\n\n" + where);
            else if (scan.Fans.All(f => LevelPlan.From(f) == null))
                Tell("The fans did not follow the stages set during the scan. The plugin keeps to its standard settings.\n\n" + where);
            else
                Tell("Your fans have been measured. Curves now work like this:\n\n" +
                    string.Join("\n", _hw.Fans.Select(f => "Fan " + (f.Index + 1) + ": " + _control.PlanFor(f).Describe())) +
                    (_smooth && !_hw.Fans.Any(f => _control.PlanFor(f).Levels.Any(l => l.Smooth)) ? "\n\nSmooth speeds do not work on this laptop, so the fans keep to their stages. The report says why." : "") +
                    "\n\nIf you already had a curve, please check that it still does what you want.\n\n" + where);
        }

        private void UsePlansFrom(ScanResult scan)
        {
            _choices = null;
            var old = _control;
            _control = new FanController(_hw, scan, Log, _smooth);
            if (old != null)
                foreach (var fan in _hw.Fans)
                    _control.Request(fan, old.RequestedFor(fan));
        }

        private void Mark(string step)
        {
            _marked = true;
            _store.Checkpoint(step);
        }

        /// <summary>The marker outlives the scan until somebody looks after the fans again: the BIOS or a curve.</summary>
        private void ClearMarker()
        {
            if (!_marked || Scanning || !(_hw.WithBios || _control.Driving))
                return;
            try
            {
                _store.ClearCheckpoint();
                _marked = false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { /* locked; next time */ }
        }

        /// <summary>A scan has its own marker; this one is for the hours and days in which a curve has the fans.</summary>
        private void NoteWhoHasTheFans()
        {
            if (_hw.WithBios == _guardTold)
                _guard?.Beat(_guardTold = !_hw.WithBios); // it also gets this with every update, but that may be too late
            bool taken = !Scanning && !_hw.WithBios;
            if (taken != _taken)
                _store.NoteTaken(_taken = taken);
        }

        private void StopScan(string reason)
        {
            _scanner?.Stop(reason);
        }

        // ---- heat ----------------------------------------------------------------

        private const double HeatSaveSeconds = 600;

        private void PrepareHeatWatch()
        {
            _heatFailed = false;
            _heatSavedAt = _clock();
            if (_hw.CpuTemp == null || _hw.Fans.Count == 0)
                return; // nothing to steer by, or nothing to steer
            IPowerMeter meter = null;
            try { meter = _world.OpenMeter?.Invoke(); }
            catch (Exception ex) { Log("The power meter does not work: " + ex.Message); }
            _heat = new HeatWatch(meter, _machine.Model, _store.LoadHeat());
            Log(meter == null ? "This laptop does not say how much power its processor draws, so the autopilot goes by temperature alone."
                : "The processor reports its power." + (_heat.Model.Lessons > 0 ? " Carrying on with what was learned about this laptop." : " Learning how this laptop warms up and cools down."));
        }

        /// <summary>Must not get in the way of fan control, so it fails on its own, and to the safe side.</summary>
        private void WatchHeat()
        {
            if (_heat == null || _heatFailed)
                return;
            try
            {
                var fans = _hw.RealFans; // others say nothing about cooling
                if (fans.Count != _choicesFrom)
                    _choices = null;
                _choicesFrom = fans.Count;
                var plans = fans.Select(f => _control.PlanFor(f)).ToList();
                _choices = _choices ?? plans.Select(p => p.Choices()).OrderByDescending(c => c.Count).First();
                var air = fans.Select((f, i) => plans[i].PercentOf(f.Rpm)).Where(p => p.HasValue).Select(p => p.Value / 100).ToList();
                double now = _clock();
                _heat.Tick(now, _hw.CpuTemp.Value, air.Count > 0 ? air.Average() : (float?)null, _choices,
                    percent => plans.Average(p => p.AirAt(percent)), Scanning ? null : fans.Max(f => _control.RequestedFor(f)), _hw.OtherParts.ToList());
                if (_heat.Stuck && !_stuckTold)
                    Tell("The processor's temperature sensor seems to be stuck at " + _hw.CpuTemp.Value + " °C: it stays there however hard the processor works. " +
                        "Until it moves again, the autopilots ask for full speed.\n\nA curve of your own that uses this sensor can't react either, so better pick another temperature for it. Restarting the laptop often helps.");
                _stuckTold |= _heat.Stuck;
                if (now - _heatSavedAt >= HeatSaveSeconds)
                    SaveHeat();
            }
            catch (Exception ex)
            {
                _heatFailed = true;
                foreach (var p in _heat.Pilots)
                    p.FullSpeed();
                Log("The autopilot failed and asks for full speed until FanControl is restarted: " + ex.Message);
            }
        }

        private void SaveHeat()
        {
            if (_heat == null || _heatFailed)
                return;
            _heatSavedAt = _clock();
            if (_heat.NoteCooling(_world.Today()))
                Tell("This laptop cools worse than it used to: at the same fan speed, each watt now heats it about " + Math.Round((_heat.Health.Ratio.Value - 1) * 100) +
                    "% more than in its best week since the plugin started measuring.\n\nThe usual reason is dust in the fan and its vents, so cleaning them often helps. A blocked vent, for example from a blanket or a stand, does the same.");
            string text = _heat.Write();
            if (text != null)
                _store.SaveHeat(text);
        }

        // ---- control -------------------------------------------------------------

        internal void Request(FanChannel fan, float? percent)
        {
            lock (_lock)
            {
                if (_control == null || !_control.Knows(fan))
                    return;
                _curve[fan] = percent;
                Steer();
            }
        }

        /// <summary>
        /// Passes on what is wanted of each fan: what its curve says, or what the user has picked in the dashboard. A fan that
        /// is switched off in FanControl belongs to the BIOS, whatever was picked.
        /// </summary>
        private void Steer()
        {
            var pick = Picked;
            float? percent = pick == Pick.Full ? 100 : PilotFor(pick)?.Percent; // null leaves it to the curve
            var changed = new List<FanChannel>();
            foreach (var fan in _hw.Fans)
            {
                float? curve = CurveFor(fan), wanted = curve.HasValue ? percent ?? curve : null;
                if (_control.RequestedFor(fan) == wanted)
                    continue;
                _control.Request(fan, wanted);
                changed.Add(fan);
            }
            if (changed.Count == 0 || Scanning || !_rhythm.Regular)
                return; // applied when the scan is over, or the laptop awake
            try
            {
                _control.Apply(_clock());
                NoteWhoHasTheFans();
            }
            catch (Exception ex)
            {
                LogRarely("set", "Setting fan " + (changed[0].Index + 1) + " failed: " + ex.Message);
            }
        }

        private float? CurveFor(FanChannel fan)
        {
            float? percent;
            return _curve.TryGetValue(fan, out percent) ? percent : null;
        }

        private Pick Picked => _steering.Now(_clock(), _power.OnBattery);
        private Autopilot PilotFor(Pick pick) => _heat?.Pilots.FirstOrDefault(p => p.Name == pick.ToString());

        // ---- dashboard -----------------------------------------------------------

        private PowerSource _power;
        private Likeness _likeness = new Likeness();

        private void PrepareDashboard()
        {
            _curve.Clear();
            _likeness = new Likeness();
            _steering = new Steering();
            _power = new PowerSource();
            var saved = Steering.Parse(_store.LoadChoices());
            try { _dashboard = _world.StartDashboard?.Invoke(!saved.Seen); }
            catch (Exception ex) { Log("The dashboard could not be started: " + ex.Message); }
            if (_dashboard != null)
                _steering = saved;
            else if (saved.Always != Pick.Curve || saved.Battery.HasValue)
                Log("What was picked in the dashboard does not count while there is no " + Surroundings.DashboardFileName + " next to the plugin. The curves decide.");
        }

        private void HearDashboard()
        {
            if (_dashboard == null)
                return;
            try
            {
                if (_dashboard.Gone)
                {
                    DropDashboard("The dashboard has ended, so the curves decide until FanControl is restarted.");
                    return;
                }
                if (_world.Power != null)
                    _power = _world.Power();
                string command, before = _steering.Write();
                while (_dashboard.TryHear(out command))
                    _steering.Obey(command, _clock());
                string after = _steering.Write();
                if (after != before)
                    _store.SaveChoices(after);
            }
            catch (Exception ex) { DropDashboard(Failure(ex)); }
        }

        private void TellDashboard()
        {
            if (_dashboard == null)
                return;
            try { _dashboard.Show(TakeStock().Write()); }
            catch (Exception ex) { DropDashboard(Failure(ex)); }
        }

        private static string Failure(Exception ex) => "The dashboard failed and is left out until FanControl is restarted: " + ex.Message;

        /// <summary>It is a convenience, so it must never get in the way of the fans. Without it, the curves decide.</summary>
        private void DropDashboard(string message)
        {
            Log(message);
            var broken = _dashboard;
            _dashboard = null;
            _steering = new Steering();
            try { broken.Dispose(); }
            catch (Exception) { /* nothing more to lose */ }
        }

        private Status TakeStock()
        {
            double now = _clock();
            var pick = Picked;
            if (_heat != null && !Scanning)
                _likeness.Note(_heat.Pilots, _hw.Fans.Max(f => CurveFor(f)));
            var s = new Status
            {
                Model = _machine.Model,
                Temp = _hw.CpuTemp?.Value,
                Pick = pick,
                Always = _steering.Always,
                Battery = _steering.Battery,
                CurveFollows = Status.PickFrom(_likeness.Found?.Name),
                SecondsLeft = _steering.SecondsLeft(now),
                OnBattery = _power.OnBattery,
                Charge = _power.Charge,
                HasModes = _heat != null && _machine.Known,
                Idle = _hw.Fans.All(f => CurveFor(f) == null),
                Parts = Reasons.Parts(_hw.Temps.Where(t => t != _hw.CpuTemp)).ToList(),
                Why = Explain(pick),
            };
            if (!s.Idle)
                s.Target = PilotFor(pick)?.Target;
            foreach (var fan in _hw.RealFans)
            {
                var plan = _control.PlanFor(fan);
                s.Fans.Add(new Status.Fan { Number = fan.Index + 1, Rpm = fan.Rpm, TopRpm = plan.KnowsSpeeds ? plan.Top.Rpm : (float?)null, Percent = _control.RequestedFor(fan) ?? plan.PercentOf(fan.Rpm) });
            }
            if (_heat == null)
                return s;
            s.Watts = _heat.Watts;
            s.Ahead = _heat.Ahead.ToList();
            s.Learned = _heat.Ahead.Count > 0;
            s.CoolingDaysMissing = _heat.Health.DaysMissing;
            if (_heat.Health.Ratio.HasValue)
                s.CoolingWorse = (int)Math.Round((_heat.Health.Ratio.Value - 1) * 100);
            return s;
        }

        private string Explain(Pick pick)
        {
            if (_hw.Fans.Count == 0)
                return "This laptop's BIOS reports no fans.";
            bool one = _hw.RealFans.Count() == 1;
            string fans = one ? "fan" : "fans", run = one ? "fan runs" : "fans run";
            if (!_machine.Known)
                return "The plugin can't find out which model this laptop is, so it only shows the " + fans + ".";
            if (_failures > 0)
                return "The BIOS does not answer at the moment. The plugin keeps trying.";
            if (Scanning)
                return "The plugin is measuring what your " + fans + " can do, so the speed changes a few times. After that, your choice counts again.";
            if (_hw.Fans.All(f => CurveFor(f) == null))
                return "The BIOS has the " + fans + ", because " + (one ? "its control is" : "their controls are") + " switched off in FanControl.";
            if (!_rhythm.Regular)
                return "FanControl has just started or the laptop has just woken up, so the BIOS has the " + fans + " for a few more seconds.";
            if (_control.LeftAlone)
                return "This laptop's BIOS does not let go of the " + fans + ". The plugin tries again later.";
            if (_control.Rescuing)
                return "Full speed was not enough, so the BIOS has the " + fans + " until it is cooler.";
            if (_control.Emergency)
                return "A part has reached 95 °C, so the " + run + " at full speed, whatever was picked.";
            if (pick == Pick.Full)
                return "The " + run + " at full speed because you asked for it.";

            float asked = _hw.Fans.Max(f => CurveFor(f) ?? 0);
            string start = "";
            var pilot = PilotFor(pick);
            if (pilot == null)
            {
                pilot = _likeness.Found;
                if (pilot == null)
                    return "Your curve in FanControl asks for " + Reasons.N(asked) + "%.";
                start = "Your curve in FanControl follows " + pilot.Name + ". ";
            }
            var plans = _hw.RealFans.Select(f => _control.PlanFor(f)).ToList();
            return start + Reasons.For(pilot, _hw.CpuTemp?.Value, _heat.Watts, _hw.OtherParts.OrderByDescending(t => t.Lasting).FirstOrDefault(),
                pilot.Percent.HasValue && plans.All(p => p.Pick(pilot.Percent.Value) == p.Top));
        }

        internal float? PercentFor(FanChannel fan)
        {
            lock (_lock)
            {
                if (_control == null || !_control.Knows(fan))
                    return null;
                return _control.RequestedFor(fan) ?? _control.PlanFor(fan).PercentOf(fan.Rpm);
            }
        }

        private void LetGo()
        {
            StopScan("FanControl is closing.");
            NoticeBreak();
            _smm?.Hurry();
            if (_control != null && !_control.Release())
            {
                Log("The BIOS does not take its fans back. They stay at full speed until the laptop is restarted.");
                try { _control.FullSpeed(); }
                catch (Exception ex) { Log("Setting full speed failed: " + ex.Message); }
            }
            ClearMarker();
            NoteWhoHasTheFans();
            _guard?.Beat(!_hw.WithBios);
        }

        private void ReportStranded()
        {
            if (_control.Stranded && !_strandedTold)
                Tell("The BIOS does not take its fans back. To be safe, they run at full speed until it does. " +
                    "If they stay loud, restart the laptop, and please report this as an issue.");
            _strandedTold = _control.Stranded;
            if (_control.LeftAlone && !_aloneTold)
                Tell("This laptop's BIOS does not let go of its fans: it takes them back at once, whatever the plugin does. So it keeps them for now, and they run as they would without FanControl. " +
                    "The plugin tries again every now and then.\n\nSome laptops have a BIOS setting for this, for example \"Fan Control Override\" or a thermal mode. Another program that controls the fans, such as Dell Power Manager, Alienware Command Center or a second Dell plugin, can also be the reason.");
            _aloneTold |= _control.LeftAlone;
            if (_control.Broken != null && !_brokenTold)
                Tell("Fan " + (_control.Broken.Index + 1) + " does not turn any more, although the plugin has told it to several times. It may be blocked or broken. " +
                    "Please have a look at it soon: without it, the laptop gets hotter and slower.");
            _brokenTold |= _control.Broken != null;
        }

        // ---- housekeeping --------------------------------------------------------

        private void CloseSmm()
        {
            _sleep?.Dispose();
            _sleep = null;
            _guard?.Dispose();
            _guard = null;
            _dashboard?.Dispose();
            _dashboard = null;
            _heat?.Dispose();
            _heat = null;
            _smm?.Dispose();
            _smm = null;
            _hw = null;
            _control = null;
            _scanner = null;
        }

        private static bool VerifySignature(ISmm smm)
        {
            foreach (var cmd in new[] { DellSmm.GetSignature1, DellSmm.GetSignature2 })
            {
                uint eax, edx;
                if (smm.TryCall(cmd, 0, out eax, out edx) && eax == 0x44494147u && edx == 0x44454C4Cu) // "DIAG" / "DELL"
                    return true;
            }
            return false;
        }

        private void Log(string message)
        {
            try { _logger?.Log("[Dell WMI] " + message); } catch { }
        }

        private sealed class Repeated
        {
            public double At;
            public int Skipped;
        }

        private const double LogAgainSeconds = 1800;

        /// <summary>For what may go wrong every second, all night long.</summary>
        private void LogRarely(string what, string message)
        {
            double now = _clock();
            Repeated last;
            if (_repeated.TryGetValue(what, out last) && now - last.At < LogAgainSeconds)
            {
                last.Skipped++;
                return;
            }
            Log(message + (last?.Skipped > 0 ? " (" + last.Skipped + " more times since the last such line)" : ""));
            _repeated[what] = new Repeated { At = now };
        }

        /// <summary>The trouble is over, so the next one is news again.</summary>
        private void LogNow(string message, string what)
        {
            Log(message);
            _repeated.Remove(what);
        }

        private void Tell(string message)
        {
            Log(message.Replace("\n\n", " ").Replace('\n', ' '));
            _message = message; // shown at the next update: during start-up FanControl has no window yet
        }

        private void ShowMessage()
        {
            string message = _message;
            _message = null;
            if (_dialog == null || message == null)
                return;
            // On another thread, so a dialog left open can never hold up fan control.
            Task.Run(async () =>
            {
                try { await _dialog.ShowMessageDialog(message); }
                catch (Exception ex) { Log("Could not show a message: " + ex.Message); }
            });
        }
    }

    internal sealed class FanSensor : IPluginSensor
    {
        private readonly FanChannel _fan;
        public FanSensor(FanChannel fan) { _fan = fan; }
        public string Id => "DellWmi/Fan" + (_fan.Index + 1);
        public string Name => "Dell Fan " + (_fan.Index + 1);
        public float? Value { get; private set; }
        public void Update() => Value = _fan.Rpm;
    }

    internal sealed class TempSensor : IPluginSensor
    {
        private readonly TempChannel _t;
        public TempSensor(TempChannel t) { _t = t; }
        public string Id => "DellWmi/Temp" + (_t.Index + 1);
        public string Name => "Dell " + _t.Label;
        public float? Value { get; private set; }
        public void Update() => Value = _t.Value;
    }

    /// <summary>Something worked out from heat and power, offered as a temperature.</summary>
    internal sealed class HeatSensor : IPluginSensor
    {
        private readonly Func<float?> _read;
        public HeatSensor(string id, string name, Func<float?> read)
        {
            Id = "DellWmi/" + id;
            Name = name;
            _read = read;
        }
        public string Id { get; }
        public string Name { get; }
        public float? Value { get; private set; }
        public void Update() => Value = _read();
    }

    internal sealed class ControlSensor : IPluginControlSensor2
    {
        private readonly DellWmiPlugin _plugin;
        private readonly FanChannel _fan;

        public ControlSensor(DellWmiPlugin plugin, FanChannel fan)
        {
            _plugin = plugin;
            _fan = fan;
        }

        public string Id => "DellWmi/Control" + (_fan.Index + 1);
        public string Name => "Dell Fan Control " + (_fan.Index + 1);
        public string PairedFanSensorId => "DellWmi/Fan" + (_fan.Index + 1);
        public float? Value { get; private set; }

        public void Update() => Value = _plugin.PercentFor(_fan);
        public void Set(float val) => _plugin.Request(_fan, val);
        public void Reset() => _plugin.Request(_fan, null);
    }
}
