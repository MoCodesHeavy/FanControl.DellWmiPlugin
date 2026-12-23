using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
        private readonly Func<ISmm> _openSmm;
        private readonly Func<Machine> _identify;
        private readonly Func<double> _clock;
        private readonly ScanStore _store;

        private readonly object _lock = new object();
        private ISmm _smm;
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

        public DellWmiPlugin() : this(null, null) { }

        public DellWmiPlugin(IPluginLogger logger) : this(logger, null) { }

        public DellWmiPlugin(IPluginLogger logger, IPluginDialog dialog)
            : this(logger, dialog, DellSmm.Open, Machine.Identify, OwnFolder(), SecondsSinceStart()) { }

        internal DellWmiPlugin(IPluginLogger logger, IPluginDialog dialog, Func<ISmm> openSmm, Func<Machine> identify, string folder, Func<double> clock)
        {
            _logger = logger;
            _dialog = dialog;
            _openSmm = openSmm;
            _identify = identify;
            _store = new ScanStore(folder);
            _clock = clock;
        }

        public string Name => "Dell WMI";

        public void Initialize()
        {
            Close();
            lock (_lock)
            {
                try
                {
                    _smm = _openSmm();
                    if (!VerifySignature(_smm))
                        throw new NotSupportedException("Dell SMM signature not returned over WMI.");

                    _machine = _identify();
                    _hw = new FanHardware(_smm, BiosSwitch.For(_machine.Model));
                    Log("Initialized on " + _machine + ": " + _hw.Fans.Count + " fan(s), " + _hw.Temps.Count + " temperature sensor(s).");
                    PrepareScan();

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
                    // Without a word, all the user would see is that there are no fans.
                    if (ex is NotSupportedException)
                        Tell("This laptop does not have the Dell interface that this plugin needs, so it can't read or control the fans here.\n\n" +
                            "To stop this message, close FanControl and delete the plugin's folder:\n" + _store.Folder);
                    else if (ex is UnauthorizedAccessException)
                        Tell("The Dell WMI plugin can't reach the fans without administrator rights. Please run FanControl as administrator.");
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
                container.ControlSensors.Add(new ControlSensor(this, fan));
            }
            foreach (var t in _hw.Temps)
                container.TempSensors.Add(new TempSensor(t));
        }

        public void Update()
        {
            lock (_lock)
            {
                if (_hw == null)
                {
                    ShowMessage();
                    return;
                }
                try
                {
                    _hw.Poll();
                    if (_scanner != null)
                        Scan();
                    if (!Scanning)
                        _control.Tick(_clock());
                    ClearMarker();
                    NoteWhoHasTheFans();
                    ReportStranded();
                    ShowMessage();
                }
                catch (Exception ex)
                {
                    Log("Update failed: " + ex.Message);
                    StopScan(ex.Message);
                }
            }
        }

        public void Close()
        {
            // All under one lock, so that no update gets in between and takes the fans again.
            lock (_lock)
            {
                if (_hw != null)
                    LetGo();
                CloseSmm();
            }
        }

        public void Dispose() => Close();

        // ---- scan ----------------------------------------------------------------

        private bool Scanning => _scanner != null && _scanner.State == ScanState.Running;

        private void PrepareScan()
        {
            _scanner = null;
            _marked = false;
            _smooth = _store.SmoothWanted;
            _taken = _store.WasTaken;
            if (_taken)
            {
                // They may be off, with nobody watching the temperature.
                _hw.RecoverFromCrash();
                Log("FanControl did not close properly last time. " + (_hw.WithBios ? "The fans are back under BIOS control." : "The BIOS does not take its fans back yet; trying on."));
            }
            string step = _store.TakeInterruptedStep();
            if (step != null)
            {
                if (step != FanScanner.Listening)
                    _hw.RecoverFromCrash();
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
            bool taken = !Scanning && !_hw.WithBios;
            if (taken != _taken)
                _store.NoteTaken(_taken = taken);
        }

        private void StopScan(string reason)
        {
            _scanner?.Stop(reason);
        }

        // ---- control -------------------------------------------------------------

        internal void Request(FanChannel fan, float? percent)
        {
            lock (_lock)
            {
                if (_control == null || !_control.Knows(fan) || _control.RequestedFor(fan) == percent)
                    return;
                _control.Request(fan, percent);
                if (Scanning)
                    return; // applied when the scan is over
                try
                {
                    _control.Apply(_clock());
                    NoteWhoHasTheFans();
                }
                catch (Exception ex)
                {
                    Log("Setting fan " + (fan.Index + 1) + " failed: " + ex.Message);
                }
            }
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
            if (_control != null && !_control.Release())
            {
                Log("The BIOS does not take its fans back. They stay at full speed until the laptop is restarted.");
                try { _control.FullSpeed(); }
                catch (Exception ex) { Log("Setting full speed failed: " + ex.Message); }
            }
            ClearMarker();
            NoteWhoHasTheFans();
        }

        private void ReportStranded()
        {
            if (_control.Stranded && !_strandedTold)
                Tell("The BIOS does not take its fans back. To be safe, they run at full speed until it does. " +
                    "If they stay loud, restart the laptop, and please report this as an issue.");
            _strandedTold = _control.Stranded;
        }

        // ---- housekeeping --------------------------------------------------------

        private void CloseSmm()
        {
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

        private static string OwnFolder()
        {
            string dll = typeof(DellWmiPlugin).Assembly.Location;
            return string.IsNullOrEmpty(dll) ? AppContext.BaseDirectory : Path.GetDirectoryName(dll);
        }

        private static Func<double> SecondsSinceStart()
        {
            // On Windows this keeps counting while the laptop sleeps, which is how the scan notices sleep.
            var clock = Stopwatch.StartNew();
            return () => clock.Elapsed.TotalSeconds;
        }

        private void Log(string message)
        {
            try { _logger?.Log("[Dell WMI] " + message); } catch { }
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
