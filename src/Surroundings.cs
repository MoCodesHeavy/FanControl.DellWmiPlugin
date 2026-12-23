using System;
using System.Diagnostics;
using System.IO;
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

        public const string GuardFileName = "DellWmi.Guard.exe";

        public static Surroundings Real()
        {
            string dll = typeof(Surroundings).Assembly.Location;
            string folder = string.IsNullOrEmpty(dll) ? AppContext.BaseDirectory : Path.GetDirectoryName(dll);
            string guard = Path.Combine(folder, GuardFileName);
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
}
