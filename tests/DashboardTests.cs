using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>The dashboard as the plugin sees it: it shows what is going on, and passes on what the user picks.</summary>
    public class DashboardTests
    {
        /// <summary>Somebody in front of the dashboard.</summary>
        internal sealed class Screen : IDashboard
        {
            public readonly Queue<string> Clicks = new Queue<string>();
            public readonly List<string> Lines = new List<string>();
            public bool Closed, Ended;
            public Action<string> Heard;
            public Status Last => Status.Parse(Lines.Last());
            public void Show(string status) => Lines.Add(status);
            public bool TryHear(out string command)
            {
                command = Clicks.Count > 0 ? Clicks.Dequeue() : null;
                if (command != null)
                    Heard?.Invoke(command);
                return command != null;
            }
            public bool Gone => Ended;
            public void Dispose() => Closed = true;
        }

        private static double Idle(int second) => 8;
        private static double Work(int second) => 24;

        private static Desk Watched(out Screen screen, Desk desk = null)
        {
            var d = desk ?? new Desk(smooth: false);
            var s = screen = new Screen();
            d.StartDashboard = welcome => s;
            d.Start();
            return d;
        }

        [Fact]
        public void Dashboard_that_is_only_looked_at_changes_nothing()
        {
            Func<Desk, List<string>> day = d =>
            {
                using (d)
                {
                    d.Run(200, Idle, () => 0);
                    d.Run(200, Work, () => 60);
                    d.Run(100, Idle, () => 100);
                    d.Run(60, Idle);
                    return d.Sim.Writes.ToList();
                }
            };
            var without = new Desk(smooth: false);
            without.Start();
            var with = Watched(out var screen);
            Assert.Equal(day(without), day(with));
            Assert.Equal(560, screen.Lines.Count);
        }

        [Fact]
        public void Picked_mode_takes_over_from_the_curve_and_gives_it_back()
        {
            using (var d = Watched(out var screen))
            {
                d.Run(60, Idle, () => 0);
                Assert.Equal(0, d.Sim.Rpm(0));
                screen.Clicks.Enqueue("always Ultra");
                d.Run(120, Work, () => 0);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
                Assert.Equal(Pick.Ultra, screen.Last.Pick);
                Assert.Equal(50, screen.Last.Target);
                Assert.Equal(100, screen.Last.Fans[0].Percent);
                Assert.Equal(100, d.ControlSensors[0].Value); // FanControl shows what really happens
                screen.Clicks.Enqueue("always Curve");
                d.Run(120, Idle, () => 0);
                Assert.Equal(0, d.Sim.Rpm(0));
                Assert.Equal(Pick.Curve, screen.Last.Pick);
                Assert.Null(screen.Last.Target);
            }
        }

        [Fact]
        public void Fan_that_fancontrol_leaves_to_the_bios_stays_there()
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always Ultra");
                screen.Clicks.Enqueue("brief Full 600");
                d.Run(120, Work);
                Assert.True(d.Sim.BiosInControl);
                Assert.DoesNotContain("take", d.Sim.Writes);
                Assert.True(screen.Last.Idle);
                Assert.Contains("BIOS", screen.Last.Why);
                d.Run(60, Work, () => 0); // switched on in FanControl
                Assert.False(d.Sim.BiosInControl);
                Assert.False(screen.Last.Idle);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
                d.Run(10, Work); // and off again
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Full_speed_for_a_while_ends_by_itself()
        {
            using (var d = Watched(out var screen))
            {
                d.Run(60, Idle, () => 0);
                screen.Clicks.Enqueue("brief Full 600");
                d.Run(60, Idle, () => 0);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
                Assert.InRange(screen.Last.SecondsLeft, 535, 545);
                Assert.Contains("full speed", screen.Last.Why, StringComparison.OrdinalIgnoreCase);
                d.Run(600, Idle, () => 0);
                Assert.Equal(0, d.Sim.Rpm(0));
                Assert.Equal(0, screen.Last.SecondsLeft);
            }
        }

        [Fact]
        public void Battery_can_have_its_own_mode()
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always Ultra");
                screen.Clicks.Enqueue("battery Quiet");
                d.Run(120, Idle, () => 50);
                Assert.Equal(Pick.Ultra, screen.Last.Pick);
                Assert.True(d.Sim.Rpm(0) > 1000);
                d.Power = new PowerSource { OnBattery = true, Charge = 71 };
                d.Run(300, Idle, () => 50);
                Assert.Equal(Pick.Quiet, screen.Last.Pick);
                Assert.True(screen.Last.OnBattery);
                Assert.Equal(71, screen.Last.Charge);
                Assert.Equal(0, d.Sim.Rpm(0));
            }
        }

        [Fact]
        public void Emergency_counts_more_than_any_mode()
        {
            using (var d = Watched(out var screen, new Desk(new SimLaptop(2)).NoScan()))
            {
                screen.Clicks.Enqueue("always Quiet");
                d.Run(60, Idle, () => 0);
                d.Sim.Others[0] = t => 97; // not the processor
                d.Run(20, Idle, () => 0);
                Assert.Equal(4900, d.Sim.Rpm(0), 1.0);
                Assert.Contains("95 °C", screen.Last.Why);
            }
        }

        [Fact]
        public void Pick_is_kept_for_the_next_start_and_dropped_with_the_dashboard()
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always Ultra");
                d.Run(5, Idle, () => 0);
                d.Close();
                Assert.True(screen.Closed);

                d.Start();
                d.Run(120, Work, () => 0);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
                d.Close();

                // Without the dashboard there would be no way to undo it.
                d.StartDashboard = welcome => null;
                d.Start();
                d.Run(120, Idle, () => 0);
                Assert.Equal(0, d.Sim.Rpm(0));
            }
        }

        [Fact]
        public void Only_the_first_start_ever_opens_the_window()
        {
            var welcomes = new List<bool>();
            using (var d = new Desk(smooth: false))
            {
                var screen = new Screen();
                d.StartDashboard = welcome => { welcomes.Add(welcome); return screen; };
                d.Start();
                screen.Clicks.Enqueue("seen");
                d.Run(3, Idle);
                d.Close();
                d.Start();
            }
            Assert.Equal(new[] { true, false }, welcomes);
        }

        [Fact]
        public void Dashboard_that_does_not_start_or_breaks_does_not_disturb_the_fans()
        {
            using (var d = new Desk(smooth: false))
            {
                d.StartDashboard = welcome => throw new System.ComponentModel.Win32Exception(5);
                d.Start();
                d.Run(60, Work, () => 100);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
                Assert.Single(d.Lines, l => l.Contains("dashboard"));
            }
            using (var d = new Desk(smooth: false))
            {
                d.StartDashboard = welcome => new Broken();
                d.Start();
                d.Run(60, Work, () => 100);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
                Assert.Single(d.Lines, l => l.Contains("dashboard"));
            }
        }

        private sealed class Broken : IDashboard
        {
            public void Show(string status) => throw new InvalidOperationException("no");
            public bool Gone => false;
            public bool TryHear(out string command) => throw new InvalidOperationException("no");
            public void Dispose() => throw new InvalidOperationException("no");
        }

        [Fact]
        public void Picked_mode_goes_on_after_sleep()
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always Ultra");
                d.Run(60, Work, () => 0);
                d.Sleep(true);
                Assert.True(d.Sim.BiosInControl);
                d.Sim.Step(3600);
                d.Sleep(false);
                d.Run(60, Work, () => 0);
                Assert.False(d.Sim.BiosInControl);
                Assert.Equal(4000, d.Sim.Rpm(0), 50.0);
            }
        }

        [Fact]
        public void Status_shows_the_laptop_as_it_is()
        {
            using (var d = Watched(out var screen))
            {
                d.Run(600, i => i / 60 % 2 == 0 ? 8 : 22, () => 100);
                var s = screen.Last;
                Assert.Equal("Latitude 5540", s.Model);
                Assert.InRange(s.Temp.Value, d.Heat.Temp - 2, d.Heat.Temp + 2);
                Assert.Equal(22, s.Watts.Value, 0.1);
                Assert.Equal(4000, s.Fans.Single().Rpm.Value, 60.0);
                Assert.Equal(4000, s.Fans.Single().TopRpm.Value, 60.0);
                Assert.Equal("Board", s.Parts.Single().Name);
                Assert.Equal(38, s.Parts.Single().Temp);
                Assert.True(s.HasModes);
                Assert.True(s.Learned);
                Assert.Equal(4, s.Ahead.Count);
                Assert.Null(s.CoolingWorse);
                Assert.InRange(s.CoolingDaysMissing, 11, 12);
                Assert.Equal(Pick.Curve, s.Always);
                Assert.Contains("100%", s.Why); // and not that it follows Ultra, which wants the same most of the time
                Assert.Null(s.CurveFollows);
            }
        }

        [Fact]
        public void Forecast_that_is_shown_comes_true()
        {
            using (var d = Watched(out var screen))
            {
                d.Run(1500, i => i / 90 % 2 == 0 ? 8 : 24, () => 60);
                d.Run(20, Idle, () => 60);
                float expected = screen.Last.Ahead.Last();
                d.Run(20, Idle, () => 60);
                Assert.Equal(d.Heat.Temp, expected, 2.5);
            }
        }

        [Fact]
        public void Without_power_readings_there_is_no_forecast_but_the_modes_work()
        {
            using (var d = Watched(out var screen, new Desk(smooth: false) { HasMeter = false }))
            {
                screen.Clicks.Enqueue("always Balanced");
                d.Run(300, Work, () => 0);
                Assert.Empty(screen.Last.Ahead);
                Assert.Null(screen.Last.Watts);
                Assert.True(screen.Last.HasModes);
                Assert.True(d.Sim.Rpm(0) > 1000);
            }
        }

        [Fact]
        public void Scan_is_explained_and_a_pick_waits_for_it()
        {
            using (var d = Watched(out var screen, new Desk(new SimLaptop(1))))
            {
                while (!d.Sim.Writes.Contains("fan0=2"))
                    d.Run(1, Idle);
                screen.Clicks.Enqueue("always Ultra");
                int writes = d.Sim.Writes.Count;
                d.Run(3, Idle, () => 0);
                Assert.Contains("measur", screen.Last.Why);
                for (int i = 0; i < 400 && !File.Exists(Path.Combine(d.Folder, "DellWmi.report.html")); i++)
                    d.Run(1, Idle, () => 0);
                d.Run(120, Work, () => 0);
                Assert.Equal(6600, d.Sim.Rpm(0), 1.0);
            }
        }

        // ---- the sentence that says why --------------------------------------------

        private static string Why(string pick, Func<int, double> watts, int seconds, int before = 0)
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always " + pick);
                d.Run(1200, i => i / 90 % 2 == 0 ? 8 : 24, () => 50); // so that it knows the laptop
                d.Run(600, i => 6, () => 50);
                d.Run(before, i => 24, () => 50);
                d.Run(seconds, watts, () => 50);
                return screen.Last.Why;
            }
        }

        [Fact]
        public void Why_the_fan_stands() => Assert.Contains("without the fan", Why("Quiet", i => 5, 10));

        [Fact]
        public void Why_the_fan_speeds_up() => Assert.Contains("24 W", Why("Ultra", Work, 6));

        [Fact]
        public void Why_the_fan_is_flat_out() => Assert.Matches(@"\d\d °C.*50 °C.*Ultra|Ultra.*50 °C", Why("Ultra", i => 30, 240));

        [Fact]
        public void Why_the_fan_is_still_loud_after_the_work() => Assert.Contains("in case the work comes back", Why("Ultra", i => 6, 45, before: 60));

        [Fact]
        public void Why_another_part_makes_the_fan_run()
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always Balanced");
                d.Run(300, i => 6, () => 50);
                d.Sim.Others[0] = t => 88;
                d.Run(30, i => 6, () => 50);
                Assert.True(d.Sim.Rpm(0) > 2000);
                Assert.Contains("board", screen.Last.Why);
                Assert.Contains("88 °C", screen.Last.Why);
            }
        }

        [Fact]
        public void Curve_that_follows_an_autopilot_is_recognised()
        {
            using (var d = Watched(out var screen))
            {
                var ultra = d.Sensor("Dell Autopilot Ultra (fan %)");
                d.Run(50, Idle, () => ultra.Value);
                Assert.Null(screen.Last.CurveFollows); // too early to tell
                d.Run(1200, i => i / 150 % 2 == 0 ? 24 : 5, () => ultra.Value);
                Assert.Equal(Pick.Curve, screen.Last.Pick);
                Assert.Equal(Pick.Ultra, screen.Last.CurveFollows);
                Assert.StartsWith("Your curve in FanControl follows Ultra. ", screen.Last.Why);
                d.Run(400, Idle, () => 30); // another curve
                Assert.Null(screen.Last.CurveFollows);
                Assert.Contains("30%", screen.Last.Why);
                d.Run(5, Idle);
                Assert.Null(screen.Last.CurveFollows);
            }
        }

        [Fact]
        public void Curve_of_your_own_is_not_taken_for_an_autopilot()
        {
            using (var d = Watched(out var screen))
            {
                var temp = d.TempSensors.First(s => s.Name.Contains("CPU"));
                d.Run(1200, i => i / 100 % 3 == 0 ? 24 : 7, () => Math.Max(0, Math.Min(100, ((temp.Value ?? 40) - 40) * 3)));
                Assert.All(screen.Lines, l => Assert.Null(Status.Parse(l).CurveFollows));
            }
        }

        [Fact]
        public void Dashboard_that_is_gone_leaves_the_fans_to_the_curves()
        {
            using (var d = Watched(out var screen))
            {
                screen.Clicks.Enqueue("always Ultra");
                d.Run(120, Idle, () => 0);
                Assert.True(d.Sim.Rpm(0) > 1000);
                screen.Ended = true; // in Task Manager, for example; there would be no way to pick something else
                d.Run(120, Idle, () => 0);
                Assert.Equal(0, d.Sim.Rpm(0));
                Assert.True(screen.Closed);
                Assert.Single(d.Lines, l => l.Contains("dashboard"));
            }
        }

        [Fact]
        public void Look_ahead_waits_until_it_has_proved_right_since_the_start()
        {
            using (var d = Watched(out var screen))
            {
                Func<int, double> day = i => i / 150 % 2 == 0 ? 24 : 6;
                d.Run(1500, day, () => 50);
                Assert.Equal(4, screen.Last.Ahead.Count);
                d.Close();
                d.Start();
                int from = screen.Lines.Count;
                d.Run(300, day, () => 50);
                var since = screen.Lines.Skip(from).Select(Status.Parse).ToList();
                Assert.All(since.Take(60), s => Assert.Empty(s.Ahead)); // where the heat sits in there is only a guess at first
                Assert.All(since.Skip(180), s => Assert.Equal(4, s.Ahead.Count));
            }
        }

        [Fact]
        public void One_fan_is_not_called_fans()
        {
            using (var one = Watched(out var screen))
            using (var two = Watched(out var other, new Desk(new SimLaptop(2)).NoScan()))
                foreach (var x in new[] { new { D = one, S = screen, Many = false }, new { D = two, S = other, Many = true } })
                {
                    x.D.Run(30, Idle);
                    Assert.Equal(x.Many, x.S.Last.Why.Contains("fans"));
                    x.S.Clicks.Enqueue("brief Full 600");
                    x.D.Run(30, Idle, () => 0);
                    Assert.Equal(x.Many ? "The fans run at full speed because you asked for it." : "The fan runs at full speed because you asked for it.", x.S.Last.Why);
                }
        }

        // ---- the process -------------------------------------------------------------

        [Fact]
        public void What_the_dashboard_program_says_is_heard()
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec"), "/d /c echo always Ultra&echo brief over");
            using (var dash = DashboardProcess.Start(start))
            {
                string first = null, second = null;
                Assert.True(System.Threading.SpinWait.SpinUntil(() => dash.TryHear(out first), Patience.Limit));
                Assert.True(System.Threading.SpinWait.SpinUntil(() => dash.TryHear(out second), Patience.Limit));
                Assert.Equal("always Ultra", first);
                Assert.Equal("brief over", second);
                Assert.False(dash.TryHear(out _));
                Assert.True(System.Threading.SpinWait.SpinUntil(() => dash.Gone, Patience.Limit));
                for (int i = 0; i < 50; i++)
                    dash.Show("it is gone, and nobody minds");
            }
        }

        [Fact]
        public void What_the_plugin_shows_arrives_as_utf8()
        {
            string folder = TempFolder.New(), seen = Path.Combine(folder, "seen.txt");
            using (var dash = DashboardProcess.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec"), "/d /c findstr /r \".\" > \"" + seen + "\"")))
            {
                dash.Show("57 °C");
                dash.Show("58 °C");
            }
            Assert.True(System.Threading.SpinWait.SpinUntil(() => { try { return File.ReadAllLines(seen).Length == 2; } catch (IOException) { return false; } }, Patience.Limit));
            Assert.Equal(new[] { "57 °C", "58 °C" }, File.ReadAllLines(seen));
            Directory.Delete(folder, true);
        }
    }
}
