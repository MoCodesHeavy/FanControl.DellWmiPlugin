using System;
using System.IO;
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

        public string ScanFile => Path.Combine(_folder, "DellWmi.scan.txt");
        public string ReportFile => Path.Combine(_folder, "DellWmi.report.html");
        /// <summary>Exists only while a scan runs, and holds the step it is at.</summary>
        public string RunningFile => Path.Combine(_folder, "DellWmi.scan.running");
        /// <summary>Exists after a scan that never got to clean up. No scan starts by itself while it does.</summary>
        public string InterruptedFile => Path.Combine(_folder, "DellWmi.scan.interrupted");

        /// <summary>The saved scan if it belongs to this laptop and BIOS version. Says why if it can't be used.</summary>
        public ScanResult Load(string model, string bios, out string problem)
        {
            problem = null;
            if (!File.Exists(ScanFile))
                return null;
            try
            {
                var scan = ScanText.Parse(File.ReadAllText(ScanFile));
                if (scan.Model == model && scan.Bios == bios)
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

        /// <summary>Notes the step about to be taken, on disk even if the machine freezes. Null: the scan is over.</summary>
        public void Checkpoint(string step)
        {
            if (step == null)
                File.Delete(RunningFile);
            else
                WriteThrough(RunningFile, step);
        }

        /// <summary>If the last scan was cut off, returns the step it was at and remembers not to scan again.</summary>
        public string TakeInterruptedStep()
        {
            if (!File.Exists(RunningFile))
                return null;
            string step = File.ReadAllText(RunningFile);
            File.Move(RunningFile, InterruptedFile, true);
            return step.Length > 0 ? step : "unknown step";
        }

        public bool WasInterrupted => File.Exists(InterruptedFile);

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
