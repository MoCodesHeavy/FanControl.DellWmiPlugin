using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace FanControl.DellWmiPlugin.Dashboard
{
    /// <summary>
    /// Started by the plugin, which sends one line a second to its standard input and reads what the user picks from its
    /// standard output. It ends when the plugin does. Started by hand, it only brings up the one that is already there.
    /// </summary>
    internal static class Program
    {
        private const string Running = "DellWmi.Dashboard";

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 0 || args[0] != "--live")
                return BringUp();
            using (new Mutex(false, Running))
            using (var live = new Live(args.Length > 1 && args[1] == "--welcome"))
                return live.Run();
        }

        private static int BringUp()
        {
            Mutex running = null;
            bool there;
            try { there = Mutex.TryOpenExisting(Running, out running); }
            catch (UnauthorizedAccessException) { there = true; } // it runs as administrator, like FanControl
            running?.Dispose();
            if (there)
            {
                AllowSetForegroundWindow(-1);
                PostMessageW(new IntPtr(0xFFFF), Doorbell.Message, IntPtr.Zero, IntPtr.Zero);
                return 0;
            }
            MessageBox.Show("The dashboard starts together with FanControl. Start FanControl, and then click the temperature next to the clock.", "Dell fans", MessageBoxButton.OK, MessageBoxImage.Information);
            return 1;
        }

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int process);
        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
    }

    /// <summary>An invisible window that hears when the program is started a second time.</summary>
    internal sealed class Doorbell : Forms.NativeWindow, IDisposable
    {
        public static readonly uint Message = RegisterWindowMessageW("DellWmi.Dashboard.Show");
        private readonly Action _ring;

        public Doorbell(Action ring)
        {
            _ring = ring;
            CreateHandle(new Forms.CreateParams());
            ChangeWindowMessageFilterEx(Handle, Message, 1, IntPtr.Zero); // whoever rings is no administrator
        }

        protected override void WndProc(ref Forms.Message m)
        {
            if (m.Msg == (int)Message)
                _ring();
            base.WndProc(ref m);
        }

        public void Dispose() => DestroyHandle();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string name);
        [DllImport("user32.dll")]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr result);
    }

    /// <summary>The connection to the plugin, with an icon and, when asked for, a window.</summary>
    internal sealed class Live : IDisposable
    {
        private const double SilentSeconds = 15;

        private readonly Application _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        private readonly History _history = new History();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly StreamWriter _plugin = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        private readonly Tray _tray;
        private readonly Doorbell _bell;
        private readonly DispatcherTimer _patience;
        private bool _welcome;
        private MainWindow _window;
        private Status _last;
        private double _heardAt;

        public Live(bool welcome)
        {
            _welcome = welcome;
            // A few lines a second are no work for the processor. Drawing them with the graphics chip would only cost memory, and keep it awake.
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            Look.Apply(_app.Resources);
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnPreference;
            _tray = new Tray(Open, Tell);
            _bell = new Doorbell(Open);
            _patience = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _patience.Tick += (s, e) => { if (_clock.Elapsed.TotalSeconds - _heardAt > SilentSeconds) _window?.Silence(); };
            _patience.Start();
        }

        public int Run()
        {
            new Thread(Listen) { IsBackground = true, Name = "Plugin" }.Start();
            return _app.Run();
        }

        private void Listen()
        {
            try
            {
                using (var lines = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                    for (string line; (line = lines.ReadLine()) != null;)
                    {
                        var status = Status.Parse(line);
                        if (status != null)
                            _app.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Hear(status)));
                    }
            }
            catch (IOException) { /* a pipe that breaks says the same as one that ends */ }
            _app.Dispatcher.BeginInvoke(new Action(() => _app.Shutdown(0)));
        }

        private void Hear(Status status)
        {
            _last = status;
            _heardAt = _clock.Elapsed.TotalSeconds;
            _history.Add(_heardAt, status);
            _tray.Show(status);
            if (_window != null && _window.IsVisible)
                _window.Show(status);
            if (!_welcome)
                return;
            _welcome = false;
            Open(true);
            Tell("seen");
        }

        private void Open() => Open(false);

        private void Open(bool first)
        {
            if (_window == null)
            {
                _window = new MainWindow(_history, Tell, first);
                _window.Closed += (s, e) => _window = null; // until it is wanted again, it takes up no memory
            }
            if (_last != null)
                _window.Show(_last);
            _window.Show();
            if (_window.WindowState == WindowState.Minimized)
                _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        private void Tell(string command)
        {
            try { _plugin.WriteLine(command); }
            catch (IOException) { /* it is closing, and so will this */ }
        }

        private void OnPreference(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e) =>
            _app.Dispatcher.BeginInvoke(new Action(() =>
            {
                Look.Apply(_app.Resources);
                _window?.Repaint();
                _tray.Repaint();
            }));

        public void Dispose()
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnPreference;
            _patience.Stop();
            _bell.Dispose();
            _tray.Dispose();
        }
    }
}
