using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace FanControl.DellWmiPlugin.Dashboard
{
    /// <summary>
    /// One line of the strip chart. All of them share the same time axis, which goes on past the present: the last bit on the
    /// right is what the plugin expects.
    /// </summary>
    internal sealed class Trace : FrameworkElement
    {
        public const double Gutter = 44, Edge = 12;
        private const double DotSize = 4, LineWidth = 2, LabelSize = 11.5;

        public Func<Sample, IReadOnlyList<float?>> Read = s => new float?[0];
        /// <summary>The name of the brush for the line.</summary>
        public string Ink = "Ink";
        public History History;
        public double Now, Past = 180, Future = Status.AheadStep * 4;
        /// <summary>What is expected, in steps of <see cref="Status.AheadStep"/>.</summary>
        public IReadOnlyList<float> Ahead = new float[0];
        /// <summary>The value somebody aims for.</summary>
        public float? Goal;
        /// <summary>A moment that the mouse points at.</summary>
        public double? Hover;
        /// <summary>The least span, and whether the scale has to start at 0.</summary>
        public double LeastTop = 10, Step = 10;
        public bool FromZero = true;

        private double Width1 => Math.Max(1, ActualWidth - Gutter - Edge);
        private double X(double at) => Gutter + (at - (Now - Past)) / (Past + Future) * Width1;
        /// <summary>The moment at a position, which may lie in the future.</summary>
        public double TimeAt(double x) => Now - Past + (x - Gutter) / Width1 * (Past + Future);

        protected override void OnRender(DrawingContext dc)
        {
            double height = ActualHeight;
            if (History == null || ActualWidth < Gutter + 40 || height < 20)
                return;
            var seen = History.Samples.Where(s => s.At >= Now - Past - 1).ToList();
            var values = seen.SelectMany(s => Read(s)).Where(v => v.HasValue).Select(v => (double)v.Value).Concat(Ahead.Select(a => (double)a)).ToList();
            if (Goal.HasValue && !FromZero)
                values.Add(Goal.Value);
            double step = Step, low = 0, high = LeastTop;
            if (values.Count > 0)
            {
                high = Math.Max(high, values.Max());
                if (!FromZero)
                {
                    low = Math.Floor((values.Min() - 2) / step) * step;
                    high = Math.Max(low + LeastTop, values.Max() + 2);
                }
            }
            while ((high - low) / step > 3.01)
                step *= 2;
            low = FromZero ? 0 : Math.Floor(low / step) * step;
            high = Math.Max(1, Math.Ceiling((high - low) / step - 0.06)) * step + low; // a fan rarely stops exactly at its top speed
            Func<double, double> y = v => 6 + (1 - (v - low) / (high - low)) * (height - 12);

            Brush ink = Find(Ink), rule = Find("Rule"), soft = Find("Soft");
            if (Future > 0)
                dc.DrawRectangle(Find("Future"), null, new Rect(X(Now), 0, Math.Max(0, ActualWidth - X(Now)), height));
            var hairline = Pen(rule, 1);
            for (double v = low; v <= high + 0.001; v += step)
            {
                double at = Math.Round(y(v)) + 0.5;
                dc.DrawLine(hairline, new Point(Gutter, at), new Point(ActualWidth, at));
                var label = Text(v.ToString("N0", CultureInfo.GetCultureInfo("en-US")), soft);
                dc.DrawText(label, new Point(Gutter - 8 - label.Width, at - label.Height / 2));
            }

            if (Goal.HasValue && Goal >= low && Goal <= high)
            {
                double at = Math.Round(y(Goal.Value)) + 0.5;
                dc.DrawLine(Pen(soft, 1, 2, 4), new Point(Gutter, at), new Point(ActualWidth, at));
            }

            dc.PushClip(new RectangleGeometry(new Rect(Gutter - DotSize, 0, ActualWidth - Gutter + DotSize, height)));
            int lines = seen.Count > 0 ? seen.Max(s => Read(s).Count) : 0;
            for (int n = lines - 1; n >= 0; n--)
                dc.DrawGeometry(null, n == 0 ? Pen(ink, LineWidth) : Pen(ink, LineWidth, 3, 2), Line(seen, n, y));

            var last = seen.LastOrDefault();
            float? now = last == null || Read(last).Count == 0 ? null : Read(last)[0];
            if (now.HasValue && Ahead.Count > 0 && Future > 0)
            {
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(new Point(X(Now), y(now.Value)), false, false);
                    for (int i = 0; i < Ahead.Count; i++)
                        g.LineTo(new Point(X(Now + (i + 1) * Status.AheadStep), y(Ahead[i])), true, true);
                }
                dc.DrawGeometry(null, Pen(ink, LineWidth, 1, 1.6), path);
                var end = new Point(X(Now + Ahead.Count * Status.AheadStep), y(Ahead[Ahead.Count - 1]));
                dc.DrawEllipse(Find("Future"), Pen(ink, LineWidth), end, DotSize, DotSize);
            }
            if (now.HasValue)
                dc.DrawEllipse(ink, Pen(Find("Strip"), 2), new Point(X(last.At), y(now.Value)), DotSize + 1, DotSize + 1);

            if (Hover.HasValue)
            {
                dc.DrawLine(Pen(soft, 1), new Point(X(Hover.Value), 0), new Point(X(Hover.Value), height));
                var at = History.Near(Hover.Value);
                if (at != null)
                    foreach (var v in Read(at).Where(v => v.HasValue))
                        dc.DrawEllipse(ink, Pen(Find("Strip"), 2), new Point(X(at.At), y(v.Value)), DotSize + 1, DotSize + 1);
            }
            dc.Pop();
        }

        private Geometry Line(List<Sample> seen, int n, Func<double, double> y)
        {
            var path = new StreamGeometry();
            using (var g = path.Open())
            {
                bool pen = false;
                foreach (var s in seen)
                {
                    var all = Read(s);
                    float? v = n < all.Count ? all[n] : null;
                    if (!v.HasValue)
                    {
                        pen = false;
                        continue;
                    }
                    var p = new Point(X(s.At), y(v.Value));
                    if (pen && !s.AfterGap)
                        g.LineTo(p, true, true);
                    else
                        g.BeginFigure(p, false, false);
                    pen = true;
                }
            }
            path.Freeze();
            return path;
        }

        private Brush Find(string name) => (Brush)FindResource(name);

        private static Pen Pen(Brush brush, double width, params double[] dashes)
        {
            var pen = new Pen(brush, width) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (dashes.Length > 0)
                pen.DashStyle = new DashStyle(dashes, 0);
            if (dashes.Length > 0)
                pen.DashCap = PenLineCap.Flat;
            return pen;
        }

        private FormattedText Text(string text, Brush brush) => new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Bahnschrift, Segoe UI"), LabelSize, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
