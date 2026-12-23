using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Started by the plugin, it waits for FanControl to disappear or freeze while it has the fans, and then gives them back
    /// to the BIOS. Started by hand, it does that at once.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            bool onDuty = args.Length == 1 && args[0] == "--watch";
            var machine = Machine.Identify();
            if (!machine.Known)
                return onDuty ? 2 : Say("The model of this laptop can't be read, so nothing was changed. Restarting it gives the fans back to the BIOS.", 2);
            var dog = new Watchdog(DellSmm.Open, BiosSwitch.For(machine.Model));
            return onDuty ? Watch(dog, Console.OpenStandardInput()) : GiveBack(dog);
        }

        private static int Watch(Watchdog dog, Stream plugin)
        {
            var ears = new Thread(() =>
            {
                try
                {
                    using (var lines = new StreamReader(plugin))
                        for (string line; (line = lines.ReadLine()) != null;)
                            lock (dog)
                                dog.Hear(line == Watchdog.Taken);
                }
                catch (IOException) { /* a pipe that breaks says the same as one that ends */ }
                lock (dog)
                    dog.HangUp();
            }) { IsBackground = true };
            ears.Start();

            var clock = Stopwatch.StartNew();
            for (double last = 0; ;)
            {
                Thread.Sleep(1000);
                double now = clock.Elapsed.TotalSeconds;
                lock (dog)
                    if (dog.Tick(now - last))
                        return 0;
                last = now;
            }
        }

        private static int GiveBack(Watchdog dog)
        {
            dog.Hear(true);
            bool done = dog.HangUp();
            for (int i = 0; i < 20 && !done; i++)
            {
                Thread.Sleep(1000);
                done = dog.Tick(1);
            }
            return dog.Gave
                ? Say("The BIOS controls the fans again.\n\nIf FanControl is running, its curves take them back within a minute. Close it to leave them with the BIOS.", 0)
                : Say("The BIOS did not take its fans back. Please restart the laptop.", 1);
        }

        private static int Say(string text, int result)
        {
            MessageBoxW(IntPtr.Zero, text, "Dell WMI plugin for FanControl", result == 0 ? 0x40u : 0x30u);
            return result;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr owner, string text, string title, uint type);
    }
}
