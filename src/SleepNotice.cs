using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Has Windows call right before the laptop goes to sleep and after it woke up. On laptops with Modern Standby, which
    /// never quite switch off, this is the only warning a program gets before it is stopped.
    /// </summary>
    internal sealed class SleepNotice : IDisposable
    {
        private const uint UseCallback = 2, Suspend = 4, ResumeSuspend = 7, ResumeAutomatic = 18;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint Callback(IntPtr context, uint what, IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        private struct Subscription
        {
            public Callback Callback;
            public IntPtr Context;
        }

        [DllImport("powrprof.dll")]
        private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref Subscription subscription, out IntPtr handle);
        [DllImport("powrprof.dll")]
        private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr handle);

        private Subscription _subscription; // Windows holds a pointer to the callback, so it has to stay alive
        private IntPtr _handle;

        /// <param name="notify">Gets true before sleep and false after it, on a thread of its own. Has about two seconds.</param>
        /// <exception cref="Win32Exception">Windows does not want to.</exception>
        public static SleepNotice Open(Action<bool> notify)
        {
            var notice = new SleepNotice();
            notice._subscription.Callback = (context, what, setting) =>
            {
                try
                {
                    if (what == Suspend)
                        notify(true);
                    else if (what == ResumeSuspend || what == ResumeAutomatic)
                        notify(false);
                }
                catch (Exception) { /* must not reach Windows */ }
                return 0;
            };
            uint error = PowerRegisterSuspendResumeNotification(UseCallback, ref notice._subscription, out notice._handle);
            return error == 0 ? notice : throw new Win32Exception((int)error);
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
                PowerUnregisterSuspendResumeNotification(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
