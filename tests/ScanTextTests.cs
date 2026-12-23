using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    public class ScanTextTests
    {
        internal static ScanResult Scan(SimLaptop sim, string model = "Inspiron 13 5320") => Scan(new ScanRig(sim).Finish(), model);

        internal static ScanResult Scan(ScanResult scan, string model = "Inspiron 13 5320")
        {
            scan.Model = model;
            scan.Bios = "1.35.0";
            scan.Plugin = "1.1.0";
            scan.Date = "2026-12-22";
            return scan;
        }

        [Theory]
        [MemberData(nameof(ScannerTests.Laptops), MemberType = typeof(ScannerTests))]
        internal void Every_scan_survives_saving(string name, string levels, SimLaptop sim)
        {
            string text = ScanText.Write(Scan(sim, name));
            var back = ScanText.Parse(text);
            Assert.Equal(text, ScanText.Write(back));
            Assert.Equal(levels == "none", LevelPlan.From(back.Fans[0]) == null);
        }

        [Fact]
        public void Pasted_from_github_with_fences_and_windows_line_ends_still_reads()
        {
            string text = ScanText.Write(Scan(new SimLaptop()));
            Assert.Equal(text, ScanText.Write(ScanText.Parse("```\r\n" + text.Replace("\n", "\r\n") + "```\r\n")));
        }

        [Fact]
        public void Regional_settings_do_not_matter()
        {
            string expected = ScanText.Write(Scan(new SimLaptop { OnTake = OnTake.KeepSpeed }));
            var before = CultureInfo.CurrentCulture;
            try
            {
                foreach (string name in new[] { "de-DE", "ar-SA", "tr-TR", "fa-IR" })
                {
                    CultureInfo.CurrentCulture = new CultureInfo(name);
                    string text = ScanText.Write(Scan(new SimLaptop { OnTake = OnTake.KeepSpeed }));
                    Assert.Equal(expected, text);
                    Assert.Equal(expected, ScanText.Write(ScanText.Parse(text)));
                }
            }
            finally { CultureInfo.CurrentCulture = before; }
        }

        [Theory]
        [InlineData("format 1", "format 2")]
        [InlineData("listed 4900", "listed 49000")]
        [InlineData("listed 4900", "listed -1")]
        [InlineData("listed 4900", "listed 4.9")]
        [InlineData("  stage 2:", "  stage 5:")]
        [InlineData("fan 2", "fan 1")]
        [InlineData("fan 2", "fan 9")]
        [InlineData("after 0 s", "after 900 s")]
        [InlineData("between 1 and 2", "between 1 and 6")]
        [InlineData("between 1 and 2", "between 2 and 1")]
        [InlineData("date:", "surprise:")]
        public void Damaged_file_is_refused_not_guessed_at(string from, string to)
        {
            string text = ScanText.Write(Scan(new SimLaptop { OnTake = OnTake.KeepSpeed }));
            Assert.Contains(from, text);
            Assert.Throws<FormatException>(() => ScanText.Parse(text.Replace(from, to)));
        }

        [Fact]
        public void File_cut_short_anywhere_never_crashes()
        {
            string text = ScanText.Write(Scan(new SimLaptop { OnTake = OnTake.KeepSpeed }));
            for (int i = 0; i < text.Length; i++)
            {
                try
                {
                    foreach (var fan in ScanText.Parse(text.Substring(0, i)).Fans)
                        LevelPlan.From(fan);
                }
                catch (FormatException) { }
            }
        }

        [Fact]
        public void Odd_model_names_stay_on_one_line()
        {
            var scan = Scan(new SimLaptop(), "Evil\r\nfan 3\u0000\t  Laptop ");
            Assert.Equal("Evil fan 3 Laptop", ScanText.Parse(ScanText.Write(scan)).Model);
        }

        public static IEnumerable<object[]> Reports() =>
            Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "reports"), "*.txt").Select(f => new object[] { Path.GetFileName(f) });

        /// <summary>Reports from issues: the current rules must still give the verdicts written in the file.</summary>
        [Theory]
        [MemberData(nameof(Reports))]
        public void Report_still_gets_the_same_verdicts(string file)
        {
            string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reports", file)).Replace("\r", "");
            Assert.Equal(text, ScanText.Write(ScanText.Parse(text)));
        }
    }

    public sealed class ScanStoreTests : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("dellwmi").FullName;
        private ScanStore Store => new ScanStore(_folder);
        public void Dispose() => Directory.Delete(_folder, true);

        [Fact]
        public void Scan_is_reused_only_on_the_same_laptop_and_bios()
        {
            string problem;
            Assert.Null(Store.Load("Inspiron 13 5320", "1.35.0", out problem));
            Assert.Null(problem);
            Store.Save(ScanTextTests.Scan(new SimLaptop()), "<html>");
            Assert.NotNull(Store.Load("Inspiron 13 5320", "1.35.0", out problem));
            Assert.Null(Store.Load("Inspiron 13 5320", "1.36.0", out problem));
            Assert.Contains("1.35.0", problem);
            Assert.Null(Store.Load("Latitude 5540", "1.35.0", out problem));
        }

        [Fact]
        public void Interrupted_scan_is_remembered_with_its_step()
        {
            Assert.Null(Store.TakeInterruptedStep());
            Store.Checkpoint("Stage 1");
            Store.Checkpoint("Stage 3");
            Assert.Equal("Stage 3", Store.TakeInterruptedStep());
            Assert.True(Store.WasInterrupted);
            Assert.Null(Store.TakeInterruptedStep());
        }

        [Fact]
        public void Finished_scan_leaves_no_marker()
        {
            Store.Checkpoint("Stage 1");
            Store.ClearCheckpoint();
            Store.ClearCheckpoint();
            Assert.Null(Store.TakeInterruptedStep());
            Assert.False(Store.WasInterrupted);
        }
    }
}
