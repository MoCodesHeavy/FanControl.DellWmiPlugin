using System;
using System.IO;
using System.Linq;
using System.Threading;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>What goes wrong between the plugin and the BIOS on other people's laptops.</summary>
    public class TroubleTests
    {
        private static double Idle(int second) => 8;

        /// <summary>A connection that can break. A new one works again, unless WMI itself is down.</summary>
        private sealed class Wmi
        {
            private sealed class Line : ISmm
            {
                public Wmi Wmi;
                public bool Broken;
                public bool TryCall(uint eax, uint ebx, out uint eaxOut, out uint edxOut)
                {
                    if (Broken || Wmi.Down)
                        throw new InvalidOperationException("The RPC server is unavailable.");
                    return Wmi.Sim.TryCall(eax, ebx, out eaxOut, out edxOut);
                }
                public void Dispose() { Broken = true; }
            }

            public SimLaptop Sim;
            public bool Down;
            public int Opened;
            private Line _line;
            public void Break() => _line.Broken = true;
            public ISmm Open()
            {
                Opened++;
                return Down ? throw new InvalidOperationException("The RPC server is unavailable.") : _line = new Line { Wmi = this };
            }
        }

        // ---- every call to the BIOS stops the whole processor for a moment --------

        [Fact]
        public void An_ordinary_second_asks_the_bios_for_little()
        {
            var sim = new SimLaptop(2) { HidesTempTypes = true }; // like the Latitude 5540
            sim.Others.AddRange(new Func<double, double>[] { t => 41, t => 40, t => 39, t => 35 });
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(20, Idle, () => 50);
                int before = sim.Calls;
                d.Run(100, Idle, () => 50);
                Assert.InRange(sim.Calls - before, 200, 500);
            }
        }

        [Fact]
        public void Cool_sensors_take_turns_and_hot_ones_are_read_every_second()
        {
            double other = 38;
            var sim = new SimLaptop(1);
            sim.Others.AddRange(new Func<double, double>[] { t => 41, t => 40, t => other, t => 35 });
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                var sensor = d.TempSensors.Single(s => s.Id == "DellWmi/Temp5");
                d.Run(20, Idle);
                Assert.Equal(38, sensor.Value);
                other = 66;
                d.Run(6, Idle);
                Assert.Equal(66, sensor.Value);
                for (; other < 90; other++)
                {
                    d.Run(1, Idle);
                    Assert.Equal((float)other, sensor.Value);
                }
            }
        }

        [Fact]
        public void Bios_that_takes_half_a_second_per_call_is_mostly_left_in_peace()
        {
            var sim = new SimLaptop(2) { CallSeconds = 0.5 };
            using (var d = new Desk(sim))
            {
                d.Start();
                double since = sim.Time;
                int before = sim.Calls;
                d.Run(600, Idle, () => 50);
                Assert.InRange((sim.Calls - before) * 0.5 / (sim.Time - since), 0, 0.25);
                Assert.False(File.Exists(Path.Combine(d.Folder, "DellWmi.scan.txt"))); // a scan would freeze it for minutes
                Assert.Contains("slow", Assert.Single(d.Dialogs));
                d.Run(60, Idle, () => 100);
                Assert.Equal(4900, sim.Rpm(0), 1.0);
            }
        }

        // ---- WMI going away --------------------------------------------------------

        [Fact]
        public void Broken_connection_is_opened_again()
        {
            var wmi = new Wmi { Sim = new SimLaptop(1) };
            using (var d = new Desk(wmi.Sim) { Open = wmi.Open }.NoScan())
            {
                d.Start();
                d.Run(20, Idle, () => 40);
                wmi.Break();
                d.Run(20, Idle, () => 100);
                Assert.Equal(2, wmi.Opened);
                Assert.Equal(4900, wmi.Sim.Rpm(0), 1.0);
            }
        }

        [Fact]
        public void Wmi_that_stays_away_fills_no_log_and_shows_no_old_temperatures()
        {
            var wmi = new Wmi { Sim = new SimLaptop(1) };
            using (var d = new Desk(wmi.Sim) { Open = wmi.Open }.NoScan())
            {
                d.Start();
                d.Run(20, Idle, () => 40);
                int lines = d.Lines.Count;
                wmi.Down = true;
                d.Run(900, Idle, () => 40);
                Assert.InRange(d.Lines.Count - lines, 1, 4);
                Assert.InRange(wmi.Opened, 2, 200);
                Assert.Null(d.TempSensors[0].Value); // a curve on a temperature from half an hour ago would do harm
                Assert.Null(d.FanSensors[0].Value);
                Assert.Equal(100, d.Sensor("Dell Autopilot Balanced (fan %)").Value);

                wmi.Down = false;
                d.Run(20, Idle, () => 100);
                Assert.NotNull(d.TempSensors[0].Value);
                Assert.Equal(4900, wmi.Sim.Rpm(0), 1.0);
                Assert.Contains(d.Lines, l => l.Contains("answers again"));
            }
        }

        [Fact]
        public void Close_does_not_wait_forever_for_a_call_that_hangs()
        {
            var sim = new SimLaptop(1);
            using (var over = new ManualResetEventSlim())
            using (var hanging = new ManualResetEventSlim())
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(5, Idle, () => 40);
                sim.BeforeCall = (eax, ebx) => { hanging.Set(); over.Wait(); };
                var update = new Thread(d.Update);
                update.Start();
                hanging.Wait();
                var close = new Thread(d.Close);
                close.Start();
                bool closed = close.Join(15000);
                sim.BeforeCall = null;
                over.Set();
                update.Join();
                close.Join();
                Assert.True(closed);
                Assert.Contains(d.Lines, l => l.Contains("hangs"));
            }
        }

        // ---- starting together with Windows ---------------------------------------

        [Fact]
        public void Wmi_that_is_not_ready_yet_gets_another_chance()
        {
            int tries = 0;
            var sim = new SimLaptop(1);
            using (var d = new Desk(sim).NoScan())
            {
                d.Open = () => ++tries < 3 ? throw new NotSupportedException("Invalid namespace") : sim;
                d.Start();
                Assert.Single(d.ControlSensors);
                Assert.InRange(d.Waited, 0.5, 3);
            }
        }

        [Fact]
        public void Laptop_that_worked_before_is_waited_for_and_not_called_unsupported()
        {
            using (var d = new Desk()) // has a saved scan
            {
                d.Open = () => throw new NotSupportedException("Invalid namespace");
                d.Start();
                d.Update();
                Assert.InRange(d.Waited, 5, 15);
                Assert.True(SpinWait.SpinUntil(() => d.Dialogs.Count > 0, 5000));
                Assert.DoesNotContain("does not have", d.Dialogs[0]);
                Assert.Contains("worked before", d.Dialogs[0]);
            }
        }

        [Fact]
        public void Fans_of_an_unknown_model_are_shown_but_never_touched()
        {
            // The wrong pair of commands can do harm, and which one is right depends on the model.
            var sim = new SimLaptop(1);
            using (var d = new Desk(sim) { Identify = () => new Machine(null, null) })
            {
                File.WriteAllText(Path.Combine(d.Folder, "DellWmi.fans.taken"), "");
                d.Start();
                d.Run(300, Idle);
                d.Close();
                Assert.Empty(sim.Writes);
                Assert.Empty(d.ControlSensors);
                Assert.Single(d.FanSensors);
                Assert.Contains("which model", Assert.Single(d.Dialogs));
            }
        }

        [Fact]
        public void Model_can_be_found_without_wmi()
        {
            var machine = Machine.FromRegistry();
            Assert.True(machine.Known);
            Assert.NotEqual("", machine.Model);
        }
    }
}
