using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>What the user picks in the dashboard, and the line that the dashboard gets every second.</summary>
    public class SteeringTests
    {
        [Fact]
        public void Without_a_pick_the_curve_decides()
        {
            var s = new Steering();
            Assert.Equal(Pick.Curve, s.Now(0, false));
            Assert.Equal(Pick.Curve, s.Now(0, true));
            Assert.Equal(0, s.SecondsLeft(0));
        }

        [Fact]
        public void Pick_holds_plugged_in_and_on_battery_until_battery_gets_its_own()
        {
            var s = new Steering();
            Assert.True(s.Obey("always Ultra", 0));
            Assert.Equal(Pick.Ultra, s.Now(0, true));
            Assert.True(s.Obey("battery Quiet", 0));
            Assert.Equal(Pick.Quiet, s.Now(0, true));
            Assert.Equal(Pick.Ultra, s.Now(0, false));
            Assert.True(s.Obey("battery same", 0));
            Assert.Equal(Pick.Ultra, s.Now(0, true));
        }

        [Fact]
        public void Pick_for_a_while_ends_by_itself()
        {
            var s = new Steering();
            s.Obey("always Balanced", 0);
            Assert.True(s.Obey("brief Full 600", 1000));
            Assert.Equal(Pick.Full, s.Now(1599, false));
            Assert.Equal(1, s.SecondsLeft(1599));
            Assert.Equal(Pick.Balanced, s.Now(1600, false));
            Assert.Equal(0, s.SecondsLeft(1600));
        }

        [Theory]
        [InlineData("brief over")]
        [InlineData("always Cool")] // otherwise a click on a mode would seem to do nothing
        public void Pick_for_a_while_can_be_ended(string command)
        {
            var s = new Steering();
            s.Obey("always Cool", 0);
            s.Obey("brief Quiet 1800", 0);
            Assert.True(s.Obey(command, 5));
            Assert.Equal(Pick.Cool, s.Now(6, false));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("always")]
        [InlineData("always Turbo")]
        [InlineData("always 3")]
        [InlineData("always 77")]
        [InlineData("battery")]
        [InlineData("brief Full")]
        [InlineData("brief Full -5")]
        [InlineData("brief Full 99999999")]
        [InlineData("brief Full soon")]
        [InlineData("format C:")]
        public void Nonsense_changes_nothing(string command)
        {
            var s = new Steering();
            s.Obey("always Cool", 0);
            Assert.False(s.Obey(command, 0));
            Assert.Equal(Pick.Cool, s.Now(1, false));
        }

        [Fact]
        public void Picks_are_remembered_but_not_the_ones_for_a_while()
        {
            var s = new Steering();
            Assert.False(s.Seen);
            s.Obey("always Ultra", 0);
            s.Obey("battery Quiet", 0);
            s.Obey("brief Full 600", 0);
            s.Obey("seen", 0);
            var again = Steering.Parse(s.Write());
            Assert.Equal(Pick.Ultra, again.Now(0, false));
            Assert.Equal(Pick.Quiet, again.Now(0, true));
            Assert.True(again.Seen);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("rubbish\nalways Ultra")]
        [InlineData("Dell WMI dashboard choices, format 1\nalways Warp\nbattery ?\n\n")]
        public void Damaged_file_means_the_curve_decides(string text)
        {
            Assert.Equal(Pick.Curve, Steering.Parse(text).Now(0, false));
        }

        private static Status Full() => new Status
        {
            Model = "Latitude 5540",
            Temp = 57,
            Ahead = { 57.5f, 58.5f, 60, 61.5f },
            Watts = 7.25f,
            Target = 50,
            Fans = { new Status.Fan { Number = 1, Rpm = 2360, TopRpm = 4000, Percent = 60 }, new Status.Fan { Number = 2 } },
            Parts = { new Status.Part { Name = "Memory", Temp = 34 }, new Status.Part { Name = "Board", Temp = 41.5f } },
            Pick = Pick.Quiet,
            Always = Pick.Ultra,
            Battery = Pick.Cool,
            CurveFollows = Pick.Balanced,
            SecondsLeft = 599,
            OnBattery = true,
            Charge = 83,
            HasModes = true,
            Idle = false,
            Learned = true,
            CoolingWorse = -4,
            CoolingDaysMissing = 0,
            Why = "Because: it is so = true; 100%.",
        };

        [Theory]
        [InlineData("en-US")]
        [InlineData("de-DE")] // writes 7,25
        [InlineData("ar-SA")]
        public void Status_arrives_as_it_was_sent(string culture)
        {
            var before = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo(culture);
                string line = Full().Write();
                Assert.DoesNotContain("\n", line);
                var s = Status.Parse(line);
                Assert.Equal(line, s.Write());
                Assert.Equal("Latitude 5540", s.Model);
                Assert.Equal(57, s.Temp);
                Assert.Equal(new[] { 57.5f, 58.5f, 60, 61.5f }, s.Ahead);
                Assert.Equal(7.25f, s.Watts);
                Assert.Equal(50, s.Target);
                Assert.Equal(2360, s.Fans[0].Rpm);
                Assert.Equal(4000, s.Fans[0].TopRpm);
                Assert.Equal(60, s.Fans[0].Percent);
                Assert.Equal(2, s.Fans[1].Number);
                Assert.Null(s.Fans[1].Rpm);
                Assert.Equal(new[] { "Memory", "Board" }, s.Parts.Select(p => p.Name));
                Assert.Equal(41.5f, s.Parts[1].Temp);
                Assert.Equal(Pick.Quiet, s.Pick);
                Assert.Equal(Pick.Ultra, s.Always);
                Assert.Equal(Pick.Cool, s.Battery);
                Assert.Equal(Pick.Balanced, s.CurveFollows);
                Assert.Equal(599, s.SecondsLeft);
                Assert.True(s.OnBattery);
                Assert.Equal(83, s.Charge);
                Assert.True(s.HasModes);
                Assert.False(s.Idle);
                Assert.True(s.Learned);
                Assert.Equal(-4, s.CoolingWorse);
                Assert.Equal("Because: it is so = true; 100%.", s.Why);
            }
            finally { Thread.CurrentThread.CurrentCulture = before; }
        }

        [Fact]
        public void Status_with_nothing_to_say_stays_empty()
        {
            var s = Status.Parse(new Status().Write());
            Assert.Null(s.Temp);
            Assert.Null(s.Watts);
            Assert.Null(s.Battery);
            Assert.Null(s.Charge);
            Assert.Null(s.CoolingWorse);
            Assert.Empty(s.Ahead);
            Assert.Empty(s.Fans);
        }

        [Fact]
        public void Text_from_the_bios_cannot_break_the_line()
        {
            var sent = new Status { Model = "Odd\tname\r\nwhy=no", Why = "one\ntwo" };
            string line = sent.Write();
            Assert.Single(line.Split('\n'));
            var s = Status.Parse(line);
            Assert.Equal("one two", s.Why);
            Assert.StartsWith("Odd name", s.Model);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("temp=57")]
        [InlineData("something else entirely")]
        public void Line_that_is_no_status_is_ignored(string line) => Assert.Null(Status.Parse(line));

        [Fact]
        public void What_a_newer_plugin_adds_does_no_harm()
        {
            var s = Status.Parse(new Status { Temp = 40 }.Write() + "\tnews=1\tfan=x:y\tpart=\tahead=a,b\twatts=lots");
            Assert.Equal(40, s.Temp);
            Assert.Null(s.Watts);
            Assert.Empty(s.Fans);
        }
    }
}
