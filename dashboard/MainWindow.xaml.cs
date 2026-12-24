using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace FanControl.DellWmiPlugin.Dashboard
{
    internal sealed partial class MainWindow : Window
    {
        private const double Short = 180, Long = History.Seconds; // seconds
        private static readonly TimeSpan Answer = TimeSpan.FromSeconds(4);

        private readonly History _history;
        private readonly Action<string> _tell;
        private readonly Trace[] _traces;
        private Status _status;
        private double _past = Short;
        private double? _hover;
        // A click shows at once, although the plugin only confirms it a moment later.
        private Pick? _clicked;
        private bool? _switched;
        private bool _showing; // and so it is not the user who sets a switch
        private readonly Stopwatch _sinceClick = new Stopwatch();

        public MainWindow(History history, Action<string> tell, bool first)
        {
            _history = history;
            _tell = tell;
            InitializeComponent();
            First.Visibility = first ? Visibility.Visible : Visibility.Collapsed;
            _traces = new[] { Heat, Power, Fan };
            foreach (var t in _traces)
                t.History = history;
            Heat.Ink = "Heat";
            Heat.Read = s => new[] { s.Temp };
            Heat.FromZero = false;
            Heat.LeastTop = 20;
            Power.Ink = "Power";
            Power.Read = s => new[] { s.Watts };
            Power.Step = 5;
            Fan.Ink = "Air";
            Fan.Read = s => s.Rpm;
            Fan.Step = 1000;

            Strip.MouseMove += (s, e) => Point(e.GetPosition(Heat).X);
            Strip.MouseLeave += (s, e) => { _hover = null; Redraw(); };
            SizeChanged += (s, e) => PlaceAxis();
            SourceInitialized += (s, e) => { PaintTitleBar(); PutNextToTheClock(); };
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) Close(); };
            string report = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DellWmi.report.html");
            Report.Tag = report;
            Report.Visibility = File.Exists(report) ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Show(Status s)
        {
            _status = s;
            if (_sinceClick.IsRunning && (_sinceClick.Elapsed > Answer || ((_clicked == null || _clicked == s.Always) && (_switched == null || _switched == s.Battery.HasValue))))
            {
                _clicked = null;
                _switched = null;
                _sinceClick.Reset();
            }

            Headline.Text = Wording.Headline(s);
            Reason.Text = s.Why;
            HeatLabel.Text = Wording.TemperatureLabel(s);
            FanLabel.Text = s.Fans.Count > 1 ? "Fan speeds" : "Fan speed";
            Fan.LeastTop = s.Fans.Select(f => (double)(f.TopRpm ?? 0)).Concat(new[] { 2000.0 }).Max();
            Heat.Ahead = s.Ahead;
            Heat.Goal = s.Target;

            var always = _clicked ?? s.Always;
            _showing = true;
            foreach (RadioButton mode in Modes.Children)
            {
                mode.IsChecked = (string)mode.Tag == always.ToString();
                mode.IsEnabled = !s.Idle && (s.HasModes || (string)mode.Tag == "Curve");
            }
            About.Text = Wording.UnderModes(s, always);
            OnBattery.Visibility = s.Charge.HasValue && s.HasModes ? Visibility.Visible : Visibility.Collapsed;
            OnBattery.IsChecked = _switched ?? s.Battery.HasValue;
            OnBattery.Content = "On battery, switch to " + (s.Battery ?? Pick.Quiet) + (s.OnBattery && s.Battery.HasValue ? " (now)" : "");
            OnBattery.IsEnabled = !s.Idle;
            _showing = false;

            Briefly.Visibility = s.SecondsLeft == 0 ? Visibility.Visible : Visibility.Collapsed;
            Counting.Visibility = s.SecondsLeft > 0 ? Visibility.Visible : Visibility.Collapsed;
            Boost.IsEnabled = !s.Idle;
            Hush.IsEnabled = !s.Idle && s.HasModes;
            if (s.SecondsLeft > 0)
                Remaining.Text = Wording.Brief(s);

            var others = s.Parts.Select(p => p.Name + " " + Wording.Degrees(p.Temp)).ToList();
            if (s.Charge.HasValue)
                others.Add("Battery " + s.Charge + "%");
            Others.Text = string.Join("    ", others);
            Remarks.Text = string.Join("\n", new[] { Wording.SoFar(_history), Wording.Cooling(s) }.Where(t => t.Length > 0));
            Redraw();
        }

        /// <summary>The plugin has said nothing for a while.</summary>
        public void Silence()
        {
            Headline.Text = "FanControl doesn't answer";
            Reason.Text = "It may be frozen. If so, the guard gives the fans back to the BIOS after a minute.";
        }

        public void Repaint()
        {
            PaintTitleBar();
            Redraw();
        }

        private void Redraw()
        {
            if (_status == null || _history.Samples.Count == 0)
                return;
            double now = _history.Samples[_history.Samples.Count - 1].At;
            foreach (var t in _traces)
            {
                t.Now = now;
                t.Past = _past;
                t.Future = _past == Short ? Status.AheadStep * 4 : 0;
                t.Hover = _hover;
                t.InvalidateVisual();
            }

            // While the mouse points at a moment, the readings are those of that moment.
            var at = _hover.HasValue ? _history.Near(_hover.Value) : _history.Samples[_history.Samples.Count - 1];
            var then = new Status { Temp = at.Temp, Watts = at.Watts, Fans = at.Rpm.Select(r => new Status.Fan { Rpm = r }).ToList() };
            HeatNow.Text = then.Temp.HasValue ? Wording.Degrees(then.Temp.Value) : "No reading";
            PowerNow.Text = Wording.Power(then.Watts);
            FanNow.Text = Wording.FanSpeed(then);
            AutomationProperties.SetName(Heat, "Chart of the processor temperature");
            AutomationProperties.SetName(Power, "Chart of the processor power");
            AutomationProperties.SetName(Fan, "Chart of the fan speed");
            Present.Text = _hover.HasValue ? Ago(now - at.At) : "Now";
            Oldest.Text = _past / 60 + " minutes ago";
            Soon.Text = "+20 s";
            PlaceAxis();
        }

        private static string Ago(double seconds) => seconds < 1 ? "Now" : Wording.TimeLeft((int)Math.Round(seconds)) + " ago";

        private void PlaceAxis()
        {
            double width = Heat.ActualWidth - Trace.Gutter - Trace.Edge;
            if (width <= 0 || _status == null)
                return;
            bool future = _past == Short;
            double now = Trace.Gutter + width * _past / (_past + (future ? Status.AheadStep * 4 : 0));
            foreach (var t in new[] { Oldest, Present, Soon })
                t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double at = _hover.HasValue && _history.Samples.Count > 0
                ? Trace.Gutter + (_history.Near(_hover.Value).At - (_history.Samples[_history.Samples.Count - 1].At - _past)) / (_past + (future ? Status.AheadStep * 4 : 0)) * width : now;
            double present = Math.Max(Trace.Gutter, Math.Min(Heat.ActualWidth - 6 - Present.DesiredSize.Width, at - Present.DesiredSize.Width / 2));
            Canvas.SetLeft(Oldest, Trace.Gutter);
            Canvas.SetLeft(Present, present);
            Canvas.SetLeft(Soon, Heat.ActualWidth - Soon.DesiredSize.Width - 6);
            Oldest.Visibility = present > Trace.Gutter + Oldest.DesiredSize.Width + 10 ? Visibility.Visible : Visibility.Hidden;
            Soon.Visibility = future && present + Present.DesiredSize.Width + 8 < Heat.ActualWidth - Soon.DesiredSize.Width ? Visibility.Visible : Visibility.Hidden;
        }

        private void Point(double x)
        {
            if (_history.Samples.Count == 0)
                return;
            double at = Heat.TimeAt(x), now = _history.Samples[_history.Samples.Count - 1].At;
            _hover = at >= now - _past && at < now ? at : (double?)null;
            Redraw();
        }

        // ---- what the user does ----------------------------------------------------

        private void Clicked()
        {
            _sinceClick.Restart();
            if (_status != null)
                Show(_status);
        }

        /// <summary>
        /// Screen readers check a mode without clicking it, and a click on the one that is checked already ends "for 10
        /// minutes". Most clicks do both, but count once.
        /// </summary>
        private void OnMode(object sender, RoutedEventArgs e)
        {
            var mode = Status.PickFrom((string)((FrameworkElement)sender).Tag);
            if (_showing || (e.RoutedEvent == System.Windows.Controls.Primitives.ButtonBase.ClickEvent && _clicked == mode && _sinceClick.ElapsedMilliseconds < 200))
                return;
            _clicked = mode;
            _tell("always " + mode);
            Clicked();
        }

        private void OnBatteryMode(object sender, RoutedEventArgs e)
        {
            if (_showing)
                return;
            _switched = OnBattery.IsChecked == true;
            _tell(_switched.Value ? "battery Quiet" : "battery same");
            Clicked();
        }

        private void OnCommand(object sender, RoutedEventArgs e) => _tell((string)((FrameworkElement)sender).Tag);

        private void OnRange(object sender, RoutedEventArgs e)
        {
            _past = _past == Short ? Long : Short;
            _hover = null;
            Range.Content = _past == Short ? "Show 30 minutes" : "Show 3 minutes";
            Redraw();
        }

        /// <summary>By way of the Explorer, as this program may run as administrator and a browser never should.</summary>
        private void OnReport(object sender, RoutedEventArgs e)
        {
            try { Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + Report.Tag + "\"").Dispose(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is FileNotFoundException) { }
        }

        // ---- the window --------------------------------------------------------------

        private void PutNextToTheClock()
        {
            var area = SystemParameters.WorkArea;
            Height = Math.Min(Height, area.Height - 24);
            Left = area.Right - Width - 12;
            Top = area.Bottom - Height - 12;
        }

        private void PaintTitleBar()
        {
            int dark = Look.DarkApps ? 1 : 0;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int)); // older Windows ignores it
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }
}
