using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Everything the plugin needs from the computer it runs on. The tests put a simulated one here.</summary>
    internal sealed class Surroundings
    {
        public Func<ISmm> OpenBios;
        public Func<Machine> Identify;
        /// <summary>Where the plugin's own files are.</summary>
        public string Folder;
        /// <summary>Seconds; has to go on while the laptop sleeps.</summary>
        public Func<double> Clock;
        public Func<DateTime> Today = () => DateTime.Now;
        public Action<double> Wait = seconds => Thread.Sleep((int)(seconds * 1000));

        // These may be missing. The plugin then does without.
        public Func<IPowerMeter> OpenMeter;
        /// <summary>Calls back with true right before the laptop goes to sleep, and with false when it is awake again.</summary>
        public Func<Action<bool>, IDisposable> WatchSleep;
        /// <summary>Null if there is no guard next to the plugin.</summary>
        public Func<IGuard> StartGuard;
        /// <summary>Null if there is no dashboard next to the plugin. True makes it show itself, for users who don't know it yet.</summary>
        public Func<bool, IDashboard> StartDashboard;
        public Func<PowerSource> Power;

        public const string GuardFileName = "DellWmi.Guard.exe", DashboardFileName = "DellWmi.Dashboard.exe";

        public static Surroundings Real()
        {
            string dll = typeof(Surroundings).Assembly.Location;
            string folder = string.IsNullOrEmpty(dll) ? AppContext.BaseDirectory : Path.GetDirectoryName(dll);
            string guard = Path.Combine(folder, GuardFileName), dashboard = Path.Combine(folder, DashboardFileName);
            var clock = Stopwatch.StartNew(); // on Windows this keeps counting while the laptop sleeps
            return new Surroundings
            {
                OpenBios = DellSmm.Open,
                Identify = Machine.Identify,
                Folder = folder,
                Clock = () => clock.Elapsed.TotalSeconds,
                OpenMeter = PowerMeter.Open,
                WatchSleep = SleepNotice.Open,
                StartGuard = () => File.Exists(guard) ? GuardProcess.Start(new ProcessStartInfo(guard, "--watch")) : null,
                StartDashboard = welcome => File.Exists(dashboard) ? DashboardProcess.Start(new ProcessStartInfo(dashboard, welcome ? "--live --welcome" : "--live")) : null,
                Power = PowerSource.Read,
            };
        }
    }

    /// <summary>Somebody who gives the fans back to the BIOS if FanControl no longer can.</summary>
    internal interface IGuard : IDisposable
    {
        /// <summary>Call about once a second. Never blocks and never throws.</summary>
        /// <param name="taken">True while the BIOS does not have its fans.</param>
        void Beat(bool taken);
    }

    /// <summary>A window that shows what is going on and lets the user pick.</summary>
    internal interface IDashboard : IDisposable
    {
        /// <summary>Call about once a second with what <see cref="Status.Write"/> gives. Never blocks.</summary>
        void Show(string status);
        /// <summary>The next thing the user has picked, for <see cref="Steering.Obey"/>. False if there is none.</summary>
        bool TryHear(out string command);
        /// <summary>True once it has ended, although nobody asked it to.</summary>
        bool Gone { get; }
    }

    /// <summary>Where the laptop gets its power from.</summary>
    internal struct PowerSource
    {
        public bool OnBattery;
        /// <summary>In percent; null if there is no battery.</summary>
        public int? Charge;

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPower
        {
            public byte Line, Flags, Percent, Saver;
            public int Life, FullLife;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SystemPower power);

        public static PowerSource Read()
        {
            SystemPower p;
            if (!GetSystemPowerStatus(out p))
                return new PowerSource();
            return new PowerSource { OnBattery = p.Line == 0, Charge = p.Percent <= 100 ? p.Percent : (int?)null };
        }
    }
}
