using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanControl.Plugins;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>The whole plugin, driven through FanControl's own interfaces.</summary>
    public sealed class PluginTests : IDisposable
    {
        private sealed class Host : IPluginLogger, IPluginDialog, IPluginSensorsContainer
        {
            public readonly List<string> Lines = new List<string>();
            public readonly List<string> Dialogs = new List<string>();
            public readonly ManualResetEventSlim Shown = new ManualResetEventSlim();
            public readonly ManualResetEventSlim TestOver = new ManualResetEventSlim();
            public void Log(string message) { lock (Lines) Lines.Add(message); }
            public Task ShowMessageDialog(string message)
            {
                Dialogs.Add(message);
                Shown.Set();
                TestOver.Wait(); // a dialog nobody closes
                return Task.CompletedTask;
            }
            public List<IPluginControlSensor> ControlSensors { get; } = new List<IPluginControlSensor>();
            public List<IPluginSensor> FanSensors { get; } = new List<IPluginSensor>();
            public List<IPluginSensor> TempSensors { get; } = new List<IPluginSensor>();
        }

        private readonly string _folder = TempFolder.New();
        private readonly Host _host = new Host();
        private SimLaptop _sim = new SimLaptop();
        private DellWmiPlugin _plugin;
        private string _model = "Inspiron 13 5320";

        public void Dispose()
        {
            _plugin?.Dispose();
            _host.TestOver.Set();
            Directory.Delete(_folder, true);
        }

        private string[] Files() => Directory.GetFiles(_folder).Select(Path.GetFileName).OrderBy(f => f).ToArray();

        private void Start(string bios = "1.35.0", string folder = null)
        {
            _host.ControlSensors.Clear();
            _plugin = new DellWmiPlugin(_host, _host, new Surroundings { OpenBios = () => _sim, Identify = () => new Machine(_model, bios), Folder = folder ?? _folder, Clock = () => _sim.Time, Wait = s => { } });
            _plugin.Initialize();
            _plugin.Load(_host);
        }

        private void Run(int seconds, Func<bool> until = null)
        {
            for (int i = 0; i < seconds; i++)
            {
                if (until != null && until())
                    return;
                _sim.Step(1);
                _plugin.Update();
                foreach (var s in _host.ControlSensors.Concat(_host.FanSensors).Concat(_host.TempSensors))
                    s.Update();
            }
            Assert.True(until == null, "did not happen within " + seconds + " s");
        }

        private void RunUntilScanned() => Run(200, () => File.Exists(Path.Combine(_folder, "DellWmi.report.html")));
        private void RunIntoScan() => Run(200, () => _sim.Writes.Contains("fan0=2"));

        [Fact]
        public void Fans_left_behind_are_given_back_even_if_the_next_start_fails()
        {
            Start();
            RunUntilScanned();
            _host.ControlSensors.First().Set(0);
            Run(20); // and FanControl is killed here, with the fans off
            Assert.False(_sim.BiosInControl);
            _sim.BeforeCall = (eax, ebx) => throw new InvalidOperationException("WMI is not there yet");
            Start();
            Assert.Empty(_host.ControlSensors);
            Run(60);
            Assert.False(_sim.BiosInControl);
            _sim.BeforeCall = null;
            Run(10);
            Assert.True(_sim.BiosInControl);
            int calls = _sim.Calls;
            Run(300);
            Assert.Equal(calls, _sim.Calls); // done
        }

        [Fact]
        public void Report_says_how_long_the_bios_takes_to_answer()
        {
            _sim.CallSeconds = 0.018;
            Start();
            RunUntilScanned();
            string text = File.ReadAllText(Path.Combine(_folder, "DellWmi.scan.txt"));
            Assert.Contains("\nbios calls: 18 ms\n", text);
            Assert.Equal(text, ScanText.Write(ScanText.Parse(text)));
        }

        [Fact]
        public void First_start_scans_reports_and_drives_by_the_result()
        {
            Start();
            RunUntilScanned();
            Assert.Equal(new[] { "DellWmi.report.html", "DellWmi.scan.txt" }, Files());
            Run(2); // carries on although the dialog is never closed
            Assert.True(_host.Shown.Wait(Patience.Limit));
            Assert.Contains("Fan 1: off below 19%, 2500 RPM to 56%, 4900 RPM to 87%, 6600 RPM above", _host.Dialogs.Single());

            _host.ControlSensors[0].Set(100);
            _host.ControlSensors[1].Set(38);
            Run(20);
            Assert.Equal(6600, _sim.Rpm(0), 1.0);
            Assert.Equal(2500, _sim.Rpm(1), 1.0);
            Assert.Equal(100, _host.ControlSensors[0].Value);
        }

        [Fact]
        public void Second_start_uses_the_saved_scan()
        {
            Start();
            RunUntilScanned();
            _plugin.Close();
            _sim = new SimLaptop();
            Start();
            Run(300);
            Assert.Equal(new[] { "give" }, _sim.Writes); // the one of every start
            _host.ControlSensors[0].Set(100);
            Run(20);
            Assert.Equal(6600, _sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Bios_update_scans_again()
        {
            Start();
            RunUntilScanned();
            _plugin.Close();
            _sim = new SimLaptop();
            Start("1.36.0");
            Run(120);
            Assert.NotEmpty(_sim.Writes);
        }

        [Fact]
        public void Curve_that_is_already_active_waits_for_the_scan_and_then_continues()
        {
            Start();
            foreach (var c in _host.ControlSensors)
                c.Set(80);
            Assert.Equal(new[] { "take", "fan0=2" }, _sim.Writes.Take(2)); // v1.0 behaviour until then, at once
            Run(200, () => File.Exists(Path.Combine(_folder, "DellWmi.scan.running")));
            Run(5);
            Assert.True(_sim.BiosInControl);
            foreach (var c in _host.ControlSensors)
                c.Set(100); // asked for in the middle of the scan
            Assert.True(_sim.BiosInControl);
            RunUntilScanned();
            Run(20);
            Assert.Equal(6600, _sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Closing_during_the_scan_cleans_up()
        {
            Start();
            RunIntoScan();
            _plugin.Close();
            Assert.True(_sim.BiosInControl);
            Assert.Empty(Files());
        }

        [Fact]
        public void Crash_during_the_scan_is_noticed_and_not_repeated()
        {
            Start();
            RunIntoScan(); // and FanControl is killed here
            _sim.Writes.Clear();
            var crashed = _sim;
            _plugin = null;

            Start();
            Assert.Equal(new[] { "give" }, crashed.Writes);
            Run(300);
            Assert.Equal(new[] { "give" }, crashed.Writes);
            Assert.Equal(new[] { "DellWmi.scan.interrupted" }, Files());
            Assert.True(_host.Shown.Wait(Patience.Limit));
            Assert.Contains("\"Stage 2\"", _host.Dialogs.Single());

            _plugin.Close();
            Start();
            Run(300);
            Assert.Equal(new[] { "give", "give" }, crashed.Writes); // one per start
            Assert.Single(_host.Dialogs); // said once, not at every start

            _plugin.Close();
            File.Delete(Path.Combine(_folder, "DellWmi.scan.interrupted"));
            Start();
            RunUntilScanned();
        }

        [Fact]
        public void No_scan_if_a_crash_could_not_be_noticed()
        {
            Start(folder: Path.Combine(_folder, "missing"));
            Run(300);
            Assert.DoesNotContain(_sim.Writes, w => w != "give"); // giving the fans back is always fine
            _host.ControlSensors[0].Set(100); // still usable
            Run(20);
            Assert.Equal(4900, _sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Failing_wmi_call_at_any_point_of_the_scan_gives_the_fans_back()
        {
            for (int bad = 1; bad <= 14; bad++)
            {
                _sim = new SimLaptop { OnTake = OnTake.KeepSpeed };
                Start();
                int n = bad, writes = 0;
                bool failed = false;
                _sim.BeforeCall = (eax, ebx) =>
                {
                    if ((eax == DellSmm.SetFanState || eax == _sim.Switch.Off || eax == _sim.Switch.On) && ++writes == n)
                    {
                        failed = true;
                        throw new InvalidOperationException("WMI went away");
                    }
                };
                Run(120, () => failed);
                // A failed hand-back is simply repeated and the scan goes on; anything else ends it on the spot.
                Run(120, () => !Files().Contains("DellWmi.scan.running"));
                Assert.True(_sim.BiosInControl, "write " + bad);
                _plugin.Close();
                foreach (string f in Directory.GetFiles(_folder))
                    File.Delete(f);
            }
        }

        [Fact]
        public void Damaged_scan_file_is_replaced()
        {
            File.WriteAllText(Path.Combine(_folder, "DellWmi.scan.txt"), "garbage");
            Start();
            RunUntilScanned();
            Assert.Contains(_host.Lines, l => l.Contains("Ignoring the saved fan scan"));
        }

        // ---- smooth speeds -------------------------------------------------------

        private string SmoothFile => Path.Combine(_folder, "DellWmi.smooth.txt");
        private string Saved => File.ReadAllText(Path.Combine(_folder, "DellWmi.scan.txt"));
        private static SimLaptop Real() => new SimLaptop().Sluggish();

        [Fact]
        public void Asking_for_smooth_speeds_scans_once_more_and_then_uses_them()
        {
            _sim = Real();
            Start();
            Run(600, () => File.Exists(Path.Combine(_folder, "DellWmi.scan.txt")));
            _plugin.Close();

            File.WriteAllText(SmoothFile, "");
            _sim = Real();
            Start();
            SetAll(100);
            Run(1);
            Assert.Contains("fan0=3", _sim.Writes); // the old scan does its job until the new one is there
            foreach (var c in _host.ControlSensors)
                c.Reset();
            Run(900, () => Saved.Contains("smooth speeds: tested"));
            Assert.Contains(_host.Lines, l => l.Contains("smoothly up to"));
            SetAll(55);
            Run(60);
            Assert.InRange(_sim.Rpm(0), 3400, 3860);

            _plugin.Close();
            _sim = Real();
            Start();
            Run(300);
            Assert.Equal(new[] { "give" }, _sim.Writes); // the one of every start // not scanned a third time
        }

        [Fact]
        public void Taking_the_smooth_file_away_goes_back_to_stages_without_a_scan()
        {
            File.WriteAllText(SmoothFile, "");
            _sim = Real();
            Start();
            Run(900, () => File.Exists(Path.Combine(_folder, "DellWmi.scan.txt")));
            _plugin.Close();
            File.Delete(SmoothFile);
            _sim = Real();
            Start();
            SetAll(50);
            Run(300);
            Assert.Equal(new[] { "take", "fan0=1", "fan1=1" }, _sim.Writes);
        }

        [Fact]
        public void Laptop_on_which_smooth_speeds_do_not_work_is_told_so_and_not_scanned_again()
        {
            File.WriteAllText(SmoothFile, "");
            Start(); // fans too quick for it
            Run(900, () => File.Exists(Path.Combine(_folder, "DellWmi.scan.txt")));
            Assert.Contains(_host.Lines, l => l.Contains("Smooth speeds do not work on this laptop"));
            _plugin.Close();
            _sim = new SimLaptop();
            Start();
            Run(300);
            Assert.Equal(new[] { "give" }, _sim.Writes); // the one of every start
        }

        [Theory]
        [InlineData("DellWmi.smooth")]
        [InlineData("DellWmi.smooth.txt")]
        [InlineData("DellWmi.smooth.txt.txt")] // Windows hides the ending, so this happens easily
        [InlineData("dellwmi.Smooth.TXT")]
        public void Smooth_file_is_found_under_the_names_people_end_up_with(string name)
        {
            File.WriteAllText(Path.Combine(_folder, name), "");
            _sim = Real();
            Start();
            Run(900, () => File.Exists(Path.Combine(_folder, "DellWmi.scan.txt")));
            Assert.Contains("smooth speeds: tested", Saved);
        }

        // ---- laptops the plugin can do nothing for -------------------------------

        [Fact]
        public void Laptop_without_the_interface_is_told_so_in_plain_words()
        {
            _plugin = new DellWmiPlugin(_host, _host, new Surroundings { OpenBios = () => throw new NotSupportedException("Invalid namespace"), Identify = () => new Machine(_model, "1"), Folder = _folder, Clock = () => _sim.Time, Wait = s => { } });
            _plugin.Initialize();
            _plugin.Load(_host);
            Run(3);
            Assert.True(_host.Shown.Wait(Patience.Limit));
            Assert.Contains("does not have the Dell interface", _host.Dialogs.Single());
            Assert.Contains(_host.Lines, l => l.Contains("Invalid namespace"));
            Assert.Empty(_host.ControlSensors);
            Assert.Empty(Files());
        }

        [Fact]
        public void Missing_administrator_rights_are_named_as_the_reason()
        {
            _plugin = new DellWmiPlugin(_host, _host, new Surroundings { OpenBios = () => throw new UnauthorizedAccessException("Access denied"), Identify = () => new Machine(_model, "1"), Folder = _folder, Clock = () => _sim.Time, Wait = s => { } });
            _plugin.Initialize();
            Run(3);
            Assert.True(_host.Shown.Wait(Patience.Limit));
            Assert.Contains("as administrator", _host.Dialogs.Single());
        }

        [Fact]
        public void Bios_that_reports_no_fans_is_not_scanned()
        {
            _sim = new SimLaptop(0);
            Start();
            Run(300);
            Assert.Empty(_sim.Writes);
            Assert.Empty(Files());
            Assert.Contains(_host.Lines, l => l.Contains("reports no fans"));
            Assert.Empty(_host.Dialogs); // it would come up at every start, also for those who only want the temperatures
        }

        // ---- crashes while a curve is in charge ----------------------------------

        [Theory]
        [InlineData(0)]
        [InlineData(38)]
        public void Fans_left_behind_by_a_killed_fancontrol_are_given_back_at_the_next_start(float percent)
        {
            SkipScan();
            Start();
            SetAll(percent);
            Run(20); // and FanControl is killed here, perhaps with the fans off
            Assert.False(_sim.BiosInControl);
            _plugin = null;

            Start(); // without a curve this time
            Run(3);
            Assert.True(_sim.BiosInControl);
            Assert.Contains(_host.Lines, l => l.Contains("did not close properly"));
            int gives = _sim.Writes.Count(w => w == "give");
            _plugin.Close();
            Start();
            Run(30);
            Assert.Equal(gives + 1, _sim.Writes.Count(w => w == "give")); // the one of every start
        }

        [Fact]
        public void Closing_properly_leaves_no_trace()
        {
            SkipScan();
            Start();
            SetAll(74);
            Run(5);
            Assert.Contains("DellWmi.fans.taken", Files());
            _plugin.Close();
            Assert.Equal(new[] { "DellWmi.scan.interrupted" }, Files());
        }

        [Fact]
        public void Giving_up_the_controls_clears_the_note()
        {
            SkipScan();
            Start();
            SetAll(74);
            Run(5);
            foreach (var c in _host.ControlSensors)
                c.Reset();
            Run(2);
            Assert.Equal(new[] { "DellWmi.scan.interrupted" }, Files());
        }

        // ---- the BIOS or WMI misbehaving ------------------------------------------

        private bool IsGive(uint eax) => eax == _sim.Switch.On;
        private void SkipScan() => File.WriteAllText(Path.Combine(_folder, "DellWmi.scan.interrupted"), "Stage 1");
        private bool Marked => Files().Contains("DellWmi.scan.running");

        private void SetAll(float percent)
        {
            foreach (var c in _host.ControlSensors)
                c.Set(percent);
        }

        [Fact]
        public void Scan_is_not_fooled_by_fans_that_a_killed_fancontrol_left_behind()
        {
            SkipScan();
            Start();
            SetAll(40);
            Run(10); // 2500 RPM, and FanControl is killed here
            File.Delete(Path.Combine(_folder, "DellWmi.scan.interrupted"));
            Start();
            RunUntilScanned();
            Assert.Contains("  bios control: 32", File.ReadAllText(Path.Combine(_folder, "DellWmi.scan.txt")));
        }

        [Fact]
        public void Hand_back_refused_for_a_while_is_repeated_until_it_works()
        {
            SkipScan();
            Start();
            SetAll(0);
            Run(20);
            double until = _sim.Time + 8;
            _sim.Refuse = (eax, ebx) => IsGive(eax) && _sim.Time < until;
            foreach (var c in _host.ControlSensors)
                c.Reset();
            Run(12);
            Assert.True(_sim.BiosInControl);
        }

        [Fact]
        public void Fans_the_bios_never_takes_back_run_at_full_speed_and_the_user_is_told()
        {
            Start();
            _sim.Refuse = (eax, ebx) => IsGive(eax);
            RunUntilScanned();
            Run(30);
            Assert.Equal(6600, _sim.Rpm(0), 1.0);
            Assert.Equal(6600, _sim.Rpm(1), 1.0);
            Assert.True(Marked, "after a crash now, the next start still has fans to give back");
            Assert.Single(_host.Lines, l => l.Contains("does not take its fans back"));

            _sim.Refuse = (eax, ebx) => false;
            Run(2);
            Assert.True(_sim.BiosInControl);
            Assert.False(Marked);
        }

        [Fact]
        public void Fans_that_cannot_be_given_back_on_exit_are_left_at_full_speed()
        {
            SkipScan();
            Start();
            SetAll(0);
            Run(10);
            _sim.Refuse = (eax, ebx) => IsGive(eax);
            _plugin.Close();
            _sim.Step(10);
            Assert.Equal(4900, _sim.Rpm(0), 1.0);
            Assert.Equal(4900, _sim.Rpm(1), 1.0);
        }

        [Fact]
        public void Scan_stopped_by_heat_while_the_bios_refuses_is_still_cleaned_up()
        {
            double cpu = 50;
            _sim.Cpu = t => cpu;
            Start();
            RunIntoScan();
            double until = _sim.Time + 6;
            _sim.Refuse = (eax, ebx) => IsGive(eax) && _sim.Time < until;
            cpu = 86;
            Run(2);
            Assert.True(Marked);
            Run(8);
            Assert.True(_sim.BiosInControl);
            Assert.False(Marked);
        }

        [Fact]
        public void Failed_hand_back_on_exit_during_a_scan_is_made_up_for_at_the_next_start()
        {
            Start();
            RunIntoScan();
            _sim.BeforeCall = (eax, ebx) => { if (IsGive(eax)) throw new InvalidOperationException("WMI went away"); };
            _plugin.Close();
            Assert.False(_sim.BiosInControl);
            _sim.BeforeCall = null;
            Start();
            Assert.True(_sim.BiosInControl);
        }

        [Fact]
        public void Locked_marker_file_does_not_prevent_recovery()
        {
            Start();
            RunIntoScan();
            _sim.Writes.Clear();
            using (new FileStream(Path.Combine(_folder, "DellWmi.scan.running"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Start();
                Assert.True(_sim.BiosInControl);
                Assert.Equal(2, _host.ControlSensors.Count);
                Run(200);
                Assert.Equal(new[] { "give" }, _sim.Writes); // and no new scan
            }
        }

        [Fact]
        public void Nothing_touches_the_fans_after_closing()
        {
            SkipScan();
            Start();
            SetAll(74);
            Run(5);
            _plugin.Close();
            _plugin.Update();
            _host.ControlSensors[0].Set(0);
            Assert.True(_sim.BiosInControl);
            Assert.Equal("give", _sim.Writes.Last());
        }

        [Fact]
        public void Update_waiting_for_a_close_in_progress_does_not_take_the_fans_again()
        {
            SkipScan();
            for (int i = 0; i < 300; i++)
            {
                _sim = new SimLaptop();
                Start();
                _host.ControlSensors[0].Set(38);
                _plugin.Update();
                using (var closing = new ManualResetEventSlim())
                {
                    _sim.BeforeCall = (eax, ebx) => { if (IsGive(eax)) closing.Set(); };
                    var update = new Thread(() => { closing.Wait(); _plugin.Update(); });
                    update.Start();
                    _plugin.Close();
                    update.Join();
                }
                Assert.True(_sim.BiosInControl, "close " + i);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void One_failed_call_in_a_hold_does_not_leave_the_other_fan_slow(bool throws)
        {
            _sim = new SimLaptop { OnTake = OnTake.KeepSpeed, BiosTarget = t => 2500 };
            Start();
            RunUntilScanned();
            Run(20);
            int sets = 0;
            _sim.Refuse = (eax, ebx) =>
            {
                if (eax != DellSmm.SetFanState || ebx != 0x301 || ++sets != 2)
                    return false;
                return throws ? throw new InvalidOperationException("WMI went away") : true;
            };
            _host.ControlSensors[1].Set(100);
            _host.ControlSensors[0].Set(56);
            Run(80);
            Assert.True(sets > 2);
            Assert.Equal(6600, _sim.Rpm(1), 1.0);
            Assert.InRange(_sim.Rpm(0), 2900, 4500);
        }

        [Fact]
        public void Refused_switch_is_repeated_but_less_and_less_often()
        {
            SkipScan();
            int takes = 0;
            _sim.Refuse = (eax, ebx) => eax == _sim.Switch.Off && ++takes == 1;
            Start();
            SetAll(50); // stage 1, which is also what the BIOS reports, so no drift would ever be seen
            Run(10);
            Assert.False(_sim.BiosInControl);

            _plugin.Close();
            _sim = new SimLaptop();
            _sim.Refuse = (eax, ebx) => eax == _sim.Switch.Off;
            Start();
            _host.Lines.Clear();
            SetAll(100);
            Run(50);
            Assert.InRange(_sim.Writes.Count(w => w == "fan0=2"), 8, 20); // some BIOSes may listen to the stage alone
            Assert.InRange(_host.Lines.Count, 0, 1);
        }

        [Fact]
        public void Fan_without_a_control_is_never_switched_off()
        {
            SkipScan();
            Start();
            _host.ControlSensors[0].Set(0);
            Run(20);
            Assert.Equal(0, _sim.Rpm(0));
            Assert.Equal(2500, _sim.Rpm(1), 1.0);
        }

        [Fact]
        public void Fan_that_cannot_be_set_does_not_disturb_a_held_one()
        {
            _sim = new SimLaptop { OnTake = OnTake.KeepSpeed };
            _sim.Refuse = (eax, ebx) => eax == DellSmm.SetFanState && (ebx & 0xFF) == 1;
            Start();
            RunUntilScanned();
            _sim.Writes.Clear();
            _host.ControlSensors[0].Set(56);
            Run(300);
            Assert.InRange(_sim.Writes.Count(w => w == "take"), 1, 3);
            Assert.InRange(_sim.Rpm(0), 2900, 4500);
        }

        [Fact]
        public void One_refused_call_does_not_spoil_the_scan()
        {
            int takes = 0, sets = 0;
            _sim.Refuse = (eax, ebx) => (eax == _sim.Switch.Off && ++takes == 1) || (eax == DellSmm.SetFanState && ebx == 0x300 && ++sets == 1);
            Start();
            RunUntilScanned();
            Assert.Contains(_host.Lines, l => l.Contains("Fan 1: off below 19%, 2500 RPM to 56%, 4900 RPM to 87%, 6600 RPM above"));
        }

        [Fact]
        public void Scan_with_an_odd_model_name_or_a_slow_unlisted_fan_is_found_again()
        {
            _sim = new SimLaptop { ListsNothing = true, BiosTarget = t => 900 };
            _sim.Step(30);
            _model = "Latitude  5540\u0001";
            Start();
            RunUntilScanned();
            _plugin.Close();
            _sim = new SimLaptop();
            Start();
            Assert.DoesNotContain(_host.Lines, l => l.Contains("Ignoring"));
            Run(200);
            Assert.Equal(new[] { "give" }, _sim.Writes);
        }

        [Fact]
        public void Sensor_names_and_ids_are_those_of_v1()
        {
            Start();
            Assert.Equal(new[] { "DellWmi/Control1", "DellWmi/Control2" }, _host.ControlSensors.Select(s => s.Id));
            Assert.Equal(new[] { "DellWmi/Fan1", "DellWmi/Fan2" }, _host.FanSensors.Select(s => s.Id));
            Assert.Equal(new[] { "DellWmi/Temp1", "DellWmi/Temp2", "DellWmi/AutopilotQuiet", "DellWmi/AutopilotBalanced", "DellWmi/AutopilotCool", "DellWmi/AutopilotUltra" }, _host.TempSensors.Select(s => s.Id));
            Assert.Equal("Dell CPU 1", _host.TempSensors[0].Name);
        }
    }

    public class ReportTests
    {
        [Fact]
        public void Report_escapes_whatever_the_bios_calls_itself()
        {
            string html = ReportHtml.Write(ScanTextTests.Scan(new SimLaptop(), "</script><script>alert(1)</script>\"' onclick=x"));
            Assert.DoesNotContain("<script>alert", html);
            Assert.DoesNotContain("{{", html);
        }

        [Fact]
        public void Report_explains_smooth_speeds()
        {
            string html = ReportHtml.Write(ScanTextTests.Scan(new ScanRig(new SimLaptop(1) { Listed = new[] { 0, 2400, 4000 } }.Sluggish(), smooth: true).Finish()));
            Assert.Contains("Your fan has 2 speeds, and runs smoothly at nearly any speed in between.", html);
            Assert.Contains("Follows the curve", html);
            Assert.Contains(">Glide</text>", html);
            Assert.DoesNotContain("{{", html);
            string link = html.Substring(html.IndexOf("https://github.com/"));
            Assert.InRange(link.IndexOf((char)34), 100, 7600);

            Assert.DoesNotContain("DellWmi.smooth.txt", html); // has it already

            html = ReportHtml.Write(ScanTextTests.Scan(new ScanRig(new SimLaptop(), smooth: true).Finish()));
            Assert.Contains("too unevenly", html);
            Assert.DoesNotContain("DellWmi.smooth.txt", html); // was tried, does not work here

            html = ReportHtml.Write(ScanTextTests.Scan(new ScanRig(new SimLaptop()).Finish()));
            Assert.Contains("DellWmi.smooth.txt", html);
        }

        [Theory]
        [MemberData(nameof(ScannerTests.Laptops), MemberType = typeof(ScannerTests))]
        internal void Every_laptop_gets_a_report_with_a_link_github_accepts(string name, string levels, SimLaptop sim)
        {
            string html = ReportHtml.Write(ScanTextTests.Scan(sim, name));
            string link = html.Substring(html.IndexOf("https://github.com/"));
            Assert.InRange(link.IndexOf('"'), 100, 7600);
            Assert.Equal(levels == "none", html.Contains("did not follow the stages, so"));
        }
    }
}
