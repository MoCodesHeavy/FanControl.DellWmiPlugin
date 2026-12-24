using System;
using System.IO;
using System.Linq;
using System.Text;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// The plugin's files. They sit next to the DLL, normally under Program Files, because this code runs as
    /// administrator and must not read or write where an ordinary user could have planted something.
    /// </summary>
    internal sealed class ScanStore
    {
        private readonly string _folder;

        public ScanStore(string folder)
        {
            _folder = folder;
        }

        public string Folder => _folder;
        /// <summary>True if the plugin has been able to reach the fans here at some time.</summary>
        public bool WorkedBefore => File.Exists(ScanFile) || File.Exists(HeatFile) || WasTaken;
        public const string ScanFileName = "DellWmi.scan.txt";
        public string ScanFile => Path.Combine(_folder, ScanFileName);
        public string ReportFile => Path.Combine(_folder, "DellWmi.report.html");
        /// <summary>Exists only while a scan runs, and holds the step it is at.</summary>
        public string RunningFile => Path.Combine(_folder, "DellWmi.scan.running");
        /// <summary>Exists after a scan that never got to clean up. No scan starts by itself while it does.</summary>
        public string InterruptedFile => Path.Combine(_folder, "DellWmi.scan.interrupted");

        /// <summary>Exists while the plugin has the fans, so that the next start knows if they were never given back.</summary>
        public string TakenFile => Path.Combine(_folder, "DellWmi.fans.taken");
        public bool WasTaken => File.Exists(TakenFile);

        /// <summary>
        /// A file put there by the user asks for smooth speeds. What it contains does not matter, and neither does its
        /// ending: Windows hides that, so DellWmi.smooth.txt easily becomes DellWmi.smooth.txt.txt.
        /// </summary>
        public const string SmoothFileName = "DellWmi.smooth.txt";
        public bool SmoothWanted
        {
            get
            {
                try { return Directory.EnumerateFiles(_folder).Any(f => Path.GetFileName(f).StartsWith("DellWmi.smooth", StringComparison.OrdinalIgnoreCase)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
            }
        }

        /// <summary>The saved scan if it belongs to this laptop and BIOS version. Says why if it can't be used.</summary>
        public ScanResult Load(string model, string bios, out string problem)
        {
            problem = null;
            if (!File.Exists(ScanFile))
                return null;
            try
            {
                var scan = ScanText.Parse(File.ReadAllText(ScanFile));
                if (scan.Model == ScanText.OneLine(model) && scan.Bios == ScanText.OneLine(bios))
                    return scan;
                problem = "it was made on " + scan.Model + " with BIOS " + scan.Bios;
            }
            catch (Exception ex) when (ex is FormatException || ex is IOException || ex is UnauthorizedAccessException)
            {
                problem = ex.Message;
            }
            return null;
        }

        /// <summary>The report is a convenience; the scan file is what counts, so it is written first.</summary>
        public void Save(ScanResult scan, string reportHtml)
        {
            WriteThrough(ScanFile, ScanText.Write(scan));
            File.WriteAllText(ReportFile, reportHtml, new UTF8Encoding(false));
        }

        /// <summary>Notes the step about to be taken, on disk even if the machine freezes.</summary>
        public void Checkpoint(string step) => WriteThrough(RunningFile, step);

        /// <summary>Notes that the fans were taken from the BIOS, or that it has them back. Never throws: it is only a precaution.</summary>
        public void NoteTaken(bool taken)
        {
            try
            {
                if (taken)
                    WriteThrough(TakenFile, "FanControl has the fans. If this file is still here while it is not running, it did not close properly.");
                else
                    File.Delete(TakenFile);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>The scan is over and cleaned up.</summary>
        public void ClearCheckpoint() => File.Delete(RunningFile);

        /// <summary>
        /// If the last scan was cut off, returns the step it was at and remembers not to scan again. Never throws:
        /// if the file is locked, it is simply found again at the next start.
        /// </summary>
        public string TakeInterruptedStep()
        {
            if (!File.Exists(RunningFile))
                return null;
            string step = "";
            try
            {
                step = File.ReadAllText(RunningFile);
                File.Delete(InterruptedFile);
                File.Move(RunningFile, InterruptedFile);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return step.Length > 0 ? step : "unknown step";
        }

        public bool WasInterrupted => File.Exists(InterruptedFile);

        /// <summary>What the plugin has learned about how this laptop warms up and cools down.</summary>
        public string HeatFile => Path.Combine(_folder, "DellWmi.heat.txt");

        /// <summary>Null if there is nothing yet, or nothing readable: it can all be learned again.</summary>
        public string LoadHeat()
        {
            return Read(HeatFile);
        }

        /// <summary>Never throws, as nothing depends on it.</summary>
        public void SaveHeat(string text) => Write(HeatFile, text);

        /// <summary>What the user has picked in the dashboard.</summary>
        public string ChoicesFile => Path.Combine(_folder, "DellWmi.choices.txt");
        public string LoadChoices() => Read(ChoicesFile);
        public void SaveChoices(string text) => Write(ChoicesFile, text);

        private static string Read(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        private static void Write(string path, string text)
        {
            try { WriteThrough(path, text); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static void WriteThrough(string path, string text)
        {
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
        }
    }
}
