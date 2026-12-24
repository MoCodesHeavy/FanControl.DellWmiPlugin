using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// The guard is a second, tiny program. If FanControl is killed or freezes while it has the fans, perhaps with the fans
    /// off, the guard gives them back to the BIOS.
    /// </summary>
    public class GuardTests
    {
        private static double Idle(int second) => 8;

        /// <summary>The guard's own logic, without the process and the pipe in between.</summary>
        internal sealed class NextDoor : IGuard
        {
            public readonly Watchdog Dog;
            public bool Reached = true;
            public NextDoor(SimLaptop sim, Func<ISmm> open = null) { Dog = new Watchdog(open ?? (() => sim), sim.Switch); }
            public void Beat(bool taken) { if (Reached) Dog.Hear(taken); }
            public void Dispose() { }
        }

        private static Desk Guarded(out NextDoor guard, Func<ISmm> open = null)
        {
            var d = new Desk(new SimLaptop(2)).NoScan();
            var g = guard = new NextDoor(d.Sim, open);
            d.StartGuard = () => g;
            d.Start();
            return d;
        }

        private static void Seconds(Desk d, NextDoor guard, int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                d.Sim.Step(1);
                guard.Dog.Tick(1);
            }
        }

        [Fact]
        public void Killed_fancontrol_does_not_leave_the_fans_off()
        {
            using (var d = Guarded(out var guard))
            {
                d.Run(30, Idle, () => 0);
                Assert.Equal(0, d.Sim.Rpm(0));
                Assert.True(guard.Dog.HangUp()); // Windows closes the pipe of a killed process at once
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Killed_during_the_scan_is_no_different()
        {
            using (var d = new Desk(new SimLaptop(1)))
            {
                var guard = new NextDoor(d.Sim);
                d.StartGuard = () => guard;
                d.Start();
                while (!d.Sim.Writes.Contains("fan0=1"))
                    d.Run(1, Idle);
                guard.Dog.HangUp();
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Fancontrol_that_closes_properly_needs_no_guard()
        {
            using (var d = Guarded(out var guard))
            {
                d.Run(30, Idle, () => 100);
                d.Close();
                d.Sim.Writes.Clear();
                Assert.True(guard.Dog.HangUp());
                Assert.Empty(d.Sim.Writes);
            }
        }

        [Fact]
        public void Frozen_fancontrol_loses_the_fans_after_a_minute_and_gets_them_back_when_it_thaws()
        {
            using (var d = Guarded(out var guard))
            {
                d.Run(30, Idle, () => 0);
                Seconds(d, guard, 45);
                Assert.False(d.Sim.BiosInControl);
                Seconds(d, guard, 30);
                Assert.True(d.Sim.BiosInControl);
                Assert.Equal(2, d.Sim.Writes.Count(w => w == "give")); // one at the start, one now
                Seconds(d, guard, 600);
                Assert.Equal(2, d.Sim.Writes.Count(w => w == "give")); // one at the start, one now
                d.Run(20, Idle, () => 100);
                Assert.False(d.Sim.BiosInControl);
                Assert.Equal(4900, d.Sim.Rpm(0), 1.0);
            }
        }

        [Fact]
        public void Second_freeze_is_handled_like_the_first()
        {
            using (var d = Guarded(out var guard))
                for (int i = 0; i < 3; i++)
                {
                    d.Run(40, Idle, () => 0);
                    Assert.False(d.Sim.BiosInControl);
                    Seconds(d, guard, 70);
                    Assert.True(d.Sim.BiosInControl, "freeze " + i);
                }
        }

        [Theory]
        [InlineData("crash")]
        [InlineData("freeze")]
        [InlineData("close")]
        [InlineData("sleep")]
        public void Nothing_that_happens_in_the_moment_of_waking_up_leaves_the_fans_alone(string what)
        {
            using (var d = Guarded(out var guard))
            {
                d.Run(30, Idle);
                Assert.True(d.Sim.BiosInControl);
                d.Sim.Step(3600);
                guard.Dog.Tick(3600);
                uint a, b;
                d.Sim.TryCall(d.Sim.Switch.Off, 0, out a, out b); // the BIOS has forgotten over it that the fans are its own
                if (what == "crash")
                    guard.Dog.HangUp();
                else if (what == "freeze")
                    Seconds(d, guard, 70);
                else if (what == "close")
                    d.Close();
                else
                    d.Sleep(true);
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Theory]
        [InlineData(6, true)]
        [InlineData(8, true)]
        [InlineData(9, true)]
        [InlineData(6, false)]
        [InlineData(8, false)]
        [InlineData(9, false)]
        public void Last_chance_before_sleep_or_the_end_does_not_wait_for_the_next_attempt_to_connect(int seconds, bool sleep)
        {
            using (var d = Guarded(out var guard))
            {
                d.Run(30, Idle, () => 0);
                d.Sim.BeforeCall = (eax, ebx) => throw new InvalidOperationException("WMI went away");
                d.Run(seconds, Idle, () => 0);
                d.Sim.BeforeCall = null; // back again, but the plugin has not noticed yet
                if (sleep)
                    d.Sleep(true);
                else
                    d.Close();
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Second_sleep_before_the_first_update_gives_the_fans_back_as_well()
        {
            using (var d = Guarded(out var guard))
            {
                d.Sleep(true);
                d.Sim.Step(3600);
                uint a, b;
                d.Sim.TryCall(d.Sim.Switch.Off, 0, out a, out b);
                d.Sleep(true);
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Sleep_is_not_mistaken_for_a_freeze()
        {
            using (var d = Guarded(out var guard))
            {
                d.Run(30, Idle, () => 100);
                d.Sim.Writes.Clear();
                Seconds(d, guard, 30);
                guard.Dog.Tick(3600);
                Seconds(d, guard, 40);
                Assert.Empty(d.Sim.Writes);
            }
        }

        [Fact]
        public void Plugin_that_cannot_reach_the_bios_lets_the_guard_try()
        {
            bool down = false;
            var sim = new SimLaptop(2);
            using (var d = new Desk(sim).NoScan())
            {
                var guard = new NextDoor(sim);
                d.StartGuard = () => guard;
                d.Start();
                d.Run(30, Idle, () => 0);
                d.Open = () => throw new InvalidOperationException("The RPC server is unavailable.");
                sim.BeforeCall = (eax, ebx) => { if (down) throw new InvalidOperationException("The RPC server is unavailable."); };
                down = true;
                for (int i = 0; i < 180; i++)
                {
                    d.Run(1, Idle, () => 0);
                    down = false; // the guard has its own connection
                    guard.Dog.Tick(1);
                    down = true;
                }
                Assert.True(sim.BiosInControl);
            }
        }

        [Fact]
        public void Guard_keeps_trying_while_wmi_is_down()
        {
            bool down = true;
            var sim = new SimLaptop(1);
            var dog = new Watchdog(() => down ? throw new InvalidOperationException("The RPC server is unavailable.") : sim, sim.Switch);
            uint a, b;
            sim.TryCall(sim.Switch.Off, 0, out a, out b);
            dog.Hear(true);
            Assert.False(dog.HangUp());
            for (int i = 0; i < 60; i++)
                Assert.False(dog.Tick(1));
            down = false;
            for (int i = 0; i < 10 && !dog.Tick(1); i++) { }
            Assert.True(sim.BiosInControl);
            Assert.True(dog.Tick(1)); // done
        }

        [Fact]
        public void Guard_does_not_stay_forever_where_nothing_helps()
        {
            var sim = new SimLaptop(1) { RejectsSwitch = true };
            var dog = new Watchdog(() => sim, sim.Switch);
            dog.Hear(true);
            dog.HangUp();
            int seconds = 0;
            while (!dog.Tick(1) && seconds < 10000)
                seconds++;
            Assert.InRange(seconds, 5, 1000);
            Assert.InRange(sim.Writes.Count, 3, 300);
        }

        [Fact]
        public void Guard_process_hears_every_beat_and_its_death_disturbs_nobody()
        {
            string folder = TempFolder.New(), heard = Path.Combine(folder, "heard.txt");
            // Something every Windows has, that writes down what it is told.
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec"), "/d /c findstr /r \".\" > \"" + heard + "\"");
            using (var guard = GuardProcess.Start(start))
            {
                guard.Beat(false);
                guard.Beat(true);
                guard.Beat(true);
            }
            Assert.True(System.Threading.SpinWait.SpinUntil(() => { try { return File.ReadAllLines(heard).Length == 3; } catch (IOException) { return false; } }, Patience.Limit));
            Assert.Equal(new[] { Watchdog.Given, Watchdog.Taken, Watchdog.Taken }, File.ReadAllLines(heard));

            using (var guard = GuardProcess.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec"), "/d /c exit")))
                for (int i = 0; i < 50; i++)
                {
                    guard.Beat(true);
                    System.Threading.Thread.Sleep(10);
                }
            Directory.Delete(folder, true);
        }
    }
}
