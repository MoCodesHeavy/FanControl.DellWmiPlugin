using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// The guard program as the plugin sees it: something at the other end of a pipe. If FanControl dies, no matter how,
    /// Windows closes the pipe, and that is all the guard has to know.
    /// </summary>
    internal sealed class GuardProcess : IGuard
    {
        private const int MostWaiting = 5; // messages; a guard that hangs must not hold up the fans

        private readonly Process _process;
        private Task _writing = Task.CompletedTask;
        private int _waiting;

        private GuardProcess(Process process) { _process = process; }

        /// <summary>Throws if Windows can't start it.</summary>
        public static GuardProcess Start(ProcessStartInfo start)
        {
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            start.WorkingDirectory = Environment.SystemDirectory;
            return new GuardProcess(Process.Start(start));
        }

        public void Beat(bool taken)
        {
            if (Volatile.Read(ref _waiting) >= MostWaiting)
                return;
            Interlocked.Increment(ref _waiting);
            byte[] line = Encoding.ASCII.GetBytes((taken ? Watchdog.Taken : Watchdog.Given) + "\n");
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

        /// <summary>The guard leaves by itself when the pipe closes.</summary>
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
}
