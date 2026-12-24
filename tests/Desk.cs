using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FanControl.Plugins;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// How a laptop warms up. The numbers were fitted to both recordings of a real Latitude 5540. On purpose this is not
    /// the formula the plugin learns with: here, air cools more than in proportion to its speed.
    /// </summary>
    internal sealed class SimHeat
    {
        public double Capacity = 125, Still = 0.299, Air = 1.829, Bend = 2.13, Room = 22.6, Rise = 1.49, Delay = 20.3;
        /// <summary>Share of the heat that still gets out; 1 is clean.</summary>
        public double Clean = 1;
        public double Sink = 36, Chip = 10;
        public double Temp => Sink + Chip;

        public void Step(double watts, double air, double seconds)
        {
            for (double left = seconds; left > 1e-9; left -= 0.25)
            {
                double dt = Math.Min(0.25, left);
                Sink += dt * (watts - Clean * (Still + Air * Math.Pow(Math.Max(0, air), Bend)) * (Sink - Room)) / Capacity;
                Chip += dt * (Rise * watts - Chip) / Delay;
            }
        }
    }

    /// <summary>A laptop in use: the whole plugin, a simulated BIOS, heat, and something setting the fans every second.</summary>
    internal sealed class Desk : IPluginLogger, IPluginDialog, IPluginSensorsContainer, IDisposable
    {
        private sealed class Meter : IPowerMeter
        {
            public Desk Desk;
            public float? Read() => Desk.MeterBroken ? (float?)null : (float)Desk._watts;
            public void Dispose() { }
        }

        private sealed class Ended : IDisposable
        {
            public Action Action;
            public void Dispose() => Action();
        }

        public readonly string Folder = TempFolder.New();
        public readonly List<string> Lines = new List<string>();
        public readonly List<string> Dialogs = new List<string>();
        public List<IPluginControlSensor> ControlSensors { get; } = new List<IPluginControlSensor>();
        public List<IPluginSensor> FanSensors { get; } = new List<IPluginSensor>();
        public List<IPluginSensor> TempSensors { get; } = new List<IPluginSensor>();

        public SimLaptop Sim;
        public SimHeat Heat = new SimHeat();
        public bool HasMeter = true, MeterBroken;
        public DateTime Today = new DateTime(2027, 1, 10);
        public double TopRpm;
        /// <summary>How the plugin gets its connection to the BIOS, and what it finds out about the laptop.</summary>
        public Func<ISmm> Open;
        public Func<Machine> Identify = () => new Machine("Latitude 5540", "1.33.0");
        /// <summary>What Windows calls before the laptop goes to sleep (true) and after it (false).</summary>
        public Action<bool> Sleep;
        public Func<IGuard> StartGuard;
        /// <summary>Gets true if the dashboard has never been opened on this laptop.</summary>
        public Func<bool, IDashboard> StartDashboard;
        public PowerSource Power = new PowerSource();
        /// <summary>Seconds the plugin made FanControl wait at the start.</summary>
        public double Waited;
        private double _watts;
        private DellWmiPlugin _plugin;

        // What happened since the last Forget().
        public readonly List<double> Temps = new List<double>(), Rpms = new List<double>();
        public readonly List<float> Asked = new List<float>();

        /// <summary>A Latitude 5540 that has been scanned before.</summary>
        public Desk(bool smooth = true) : this(new SimLaptop(1) { Listed = new[] { 0, 2400, 4000 }, LingerRpm = 1980, LingerSeconds = 14, KickStart = 750, StageFromSpeed = true }.Sluggish())
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "reports", "latitude-5540-1.33.0-smooth.txt"), Path.Combine(Folder, "DellWmi.scan.txt"));
            if (smooth)
                File.WriteAllText(Path.Combine(Folder, "DellWmi.smooth.txt"), "");
        }

        public Desk(SimLaptop sim)
        {
            Sim = sim;
            TopRpm = (sim.Real ?? sim.Listed).Max();
            Sim.Cpu = t => Math.Max(1, Math.Min(120, Heat.Temp));
        }

        public void Start()
        {
            ControlSensors.Clear();
            FanSensors.Clear();
            TempSensors.Clear();
            _plugin = new DellWmiPlugin(this, this, new Surroundings
            {
                OpenBios = Open ?? (() => Sim),
                Identify = Identify,
                Folder = Folder,
                Clock = () => Sim.Time,
                OpenMeter = () => HasMeter ? new Meter { Desk = this } : null,
                Today = () => Today,
                Wait = seconds => Waited += seconds,
                WatchSleep = notify => { Sleep = notify; return new Ended { Action = () => Sleep = null }; },
                StartGuard = StartGuard,
                StartDashboard = StartDashboard,
                Power = () => Power,
            });
            _plugin.Initialize();
            _plugin.Load(this);
        }

        /// <summary>A laptop that is not to be scanned: the speeds its BIOS lists are true.</summary>
        public Desk NoScan()
        {
            File.WriteAllText(Path.Combine(Folder, "DellWmi.scan.interrupted"), "Stage 1");
            return this;
        }

        public void Close() => _plugin.Close();
        public void Update() => _plugin.Update();

        public IPluginSensor Sensor(string name) => TempSensors.Single(s => s.Name == name);
        public bool Has(string name) => TempSensors.Any(s => s.Name == name);

        /// <summary>One second after another, with FanControl passing on what <paramref name="curve"/> says.</summary>
        public void Run(int seconds, Func<int, double> watts, Func<float?> curve = null)
        {
            for (int i = 0; i < seconds; i++)
            {
                _watts = watts(i);
                Sim.Step(1);
                Heat.Step(_watts, Sim.Rpm(0) / TopRpm, 1);
                _plugin.Update();
                foreach (var s in ControlSensors.Concat(FanSensors).Concat(TempSensors))
                    s.Update();
                float? percent = curve?.Invoke();
                foreach (var c in ControlSensors)
                    if (percent.HasValue)
                        c.Set(percent.Value);
                    else
                        c.Reset();
                Temps.Add(Heat.Temp);
                Rpms.Add(Sim.Rpm(0));
                Asked.Add(percent ?? -1);
            }
        }

        /// <summary>The only message shown so far. They come on a thread of their own, so it may take a moment.</summary>
        public string Said()
        {
            System.Threading.SpinWait.SpinUntil(() => { lock (Dialogs) return Dialogs.Count > 0; }, Patience.Limit);
            lock (Dialogs)
                return Dialogs.Single();
        }

        public void Forget()
        {
            Temps.Clear();
            Rpms.Clear();
            Asked.Clear();
        }

        /// <summary>How often the fan starts from a standstill, which is easier to hear than any change of speed.</summary>
        public int Starts(int seconds) => Enumerable.Range(1, seconds - 1).Count(i => Rpms[i - 1] < 1 && Rpms[i] >= 1);

        /// <summary>How often the sound clearly goes up and down again.</summary>
        public int Swings(double rpm = 500)
        {
            int swings = 0;
            double turn = Rpms[0];
            int going = 0;
            foreach (double r in Rpms)
            {
                if (going >= 0 && r > turn || going <= 0 && r < turn)
                {
                    if (going == 0 && Math.Abs(r - turn) < rpm)
                        continue;
                    going = r > turn ? 1 : -1;
                    turn = r;
                }
                else if (Math.Abs(r - turn) >= rpm)
                {
                    swings++;
                    going = -going;
                    turn = r;
                }
            }
            return swings;
        }

        public void Log(string message) { lock (Lines) Lines.Add(message); }
        public Task ShowMessageDialog(string message)
        {
            lock (Dialogs)
                Dialogs.Add(message);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _plugin?.Dispose();
            Directory.Delete(Folder, true);
        }
    }
}
