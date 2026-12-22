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

        private readonly string _folder = Directory.CreateTempSubdirectory("dellwmi").FullName;
        private readonly Host _host = new Host();
        private SimLaptop _sim = new SimLaptop();
        private DellWmiPlugin _plugin;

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
            _plugin = new DellWmiPlugin(_host, _host, () => _sim, () => new Machine("Inspiron 13 5320", bios), folder ?? _folder, () => _sim.Time);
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
        public void First_start_scans_reports_and_drives_by_the_result()
        {
            Start();
            RunUntilScanned();
            Assert.Equal(new[] { "DellWmi.report.html", "DellWmi.scan.txt" }, Files());
            Run(2); // carries on although the dialog is never closed
            Assert.True(_host.Shown.Wait(5000));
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
            Assert.Empty(_sim.Writes);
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
            Assert.True(_host.Shown.Wait(5000));
            Assert.Contains("\"Stage 2\"", _host.Dialogs.Single());

            _plugin.Close();
            Start();
            Run(300);
            Assert.Equal(new[] { "give" }, crashed.Writes);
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
            Assert.Empty(_sim.Writes);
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

        [Fact]
        public void Sensor_names_and_ids_are_those_of_v1()
        {
            Start();
            Assert.Equal(new[] { "DellWmi/Control1", "DellWmi/Control2" }, _host.ControlSensors.Select(s => s.Id));
            Assert.Equal(new[] { "DellWmi/Fan1", "DellWmi/Fan2" }, _host.FanSensors.Select(s => s.Id));
            Assert.Equal(new[] { "DellWmi/Temp1", "DellWmi/Temp2" }, _host.TempSensors.Select(s => s.Id));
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
