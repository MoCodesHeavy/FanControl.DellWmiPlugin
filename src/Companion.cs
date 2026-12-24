using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// A small program that the plugin starts and talks to through a pipe. If FanControl ends, no matter how, Windows closes
    /// the pipe, and the program knows. Nobody else can get at that pipe.
    /// </summary>
    internal abstract class Companion : IDisposable
    {
        private const int MostWaiting = 5; // messages; a program that hangs must not hold up the fans

        private readonly Process _process;
        private Task _writing = Task.CompletedTask;
        private int _waiting;

        /// <summary>Throws if Windows can't start it.</summary>
        protected Companion(ProcessStartInfo start, bool talks)
        {
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = talks;
            start.WorkingDirectory = Environment.SystemDirectory;
            _process = Process.Start(start);
        }

        protected Stream Voice => _process.StandardOutput.BaseStream;

        public bool Gone
        {
            get
            {
                try { return _process.HasExited; }
                catch (Exception) { return true; }
            }
        }

        /// <summary>Never blocks and never throws.</summary>
        protected void Send(string text)
        {
            if (Volatile.Read(ref _waiting) >= MostWaiting)
                return;
            Interlocked.Increment(ref _waiting);
            byte[] line = Encoding.UTF8.GetBytes(text + "\n");
            _writing = _writing.ContinueWith(before =>
            {
                try
                {
                    var pipe = _process.StandardInput.BaseStream;
                    pipe.Write(line, 0, line.Length);
                    pipe.Flush();
                    Interlocked.Decrement(ref _waiting);
                }
                catch (Exception) { /* it is gone; not counting down stops further attempts */ }
            }, TaskScheduler.Default);
        }

        /// <summary>The program leaves by itself when the pipe closes.</summary>
        public void Dispose()
        {
            try
            {
                _writing.Wait(1000);
                _process.StandardInput.Close();
            }
            catch (Exception) { /* it is gone already */ }
            _process.Dispose();
        }
    }

    /// <summary>The guard program as the plugin sees it.</summary>
    internal sealed class GuardProcess : Companion, IGuard
    {
        private GuardProcess(ProcessStartInfo start) : base(start, false) { }

        /// <summary>Throws if Windows can't start it.</summary>
        public static GuardProcess Start(ProcessStartInfo start) => new GuardProcess(start);

        public void Beat(bool taken) => Send(taken ? Watchdog.Taken : Watchdog.Given);
    }

    /// <summary>The dashboard program as the plugin sees it.</summary>
    internal sealed class DashboardProcess : Companion, IDashboard
    {
        private const int MostClicks = 20;

        private readonly ConcurrentQueue<string> _clicks = new ConcurrentQueue<string>();

        private DashboardProcess(ProcessStartInfo start) : base(start, true)
        {
            var voice = Voice;
            new Thread(() =>
            {
                try
                {
                    using (var lines = new StreamReader(voice, Encoding.UTF8))
                        for (string line; (line = lines.ReadLine()) != null;)
                            if (_clicks.Count < MostClicks)
                                _clicks.Enqueue(line);
                }
                catch (Exception) { /* it is gone, or FanControl is closing */ }
            }) { IsBackground = true, Name = "Dell dashboard" }.Start();
        }

        /// <summary>Throws if Windows can't start it.</summary>
        public static DashboardProcess Start(ProcessStartInfo start) => new DashboardProcess(start);

        public void Show(string status) => Send(status);
        public bool TryHear(out string command) => _clicks.TryDequeue(out command);
    }
}
