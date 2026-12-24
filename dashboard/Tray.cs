using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FanControl.DellWmiPlugin.Dashboard
{
    /// <summary>The temperature next to the clock, and a menu for the things people do most.</summary>
    internal sealed class Tray : IDisposable
    {
        private const float Hot = 85; // °C

        private readonly NotifyIcon _icon = new NotifyIcon();
        private readonly List<ToolStripMenuItem> _modes = new List<ToolStripMenuItem>();
        private readonly ToolStripMenuItem _boost, _hush, _over;
        private Status _last;
        private string _drawn;

        public Tray(Action open, Action<string> tell)
        {
            var menu = new ContextMenuStrip();
            var show = new ToolStripMenuItem("Open the dashboard", null, (s, e) => open());
            show.Font = new Font(show.Font, FontStyle.Bold);
            menu.Items.Add(show);
            menu.Items.Add(new ToolStripSeparator());
            foreach (var pick in new[] { Pick.Curve, Pick.Quiet, Pick.Balanced, Pick.Cool, Pick.Ultra })
            {
                var item = new ToolStripMenuItem(pick == Pick.Curve ? "My curve" : pick.ToString(), null, (s, e) => tell("always " + pick)) { Tag = pick };
                _modes.Add(item);
                menu.Items.Add(item);
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_boost = new ToolStripMenuItem("Full speed for 10 minutes", null, (s, e) => tell("brief Full 600")));
            menu.Items.Add(_hush = new ToolStripMenuItem("Quiet for 30 minutes", null, (s, e) => tell("brief Quiet 1800")));
            menu.Items.Add(_over = new ToolStripMenuItem("End now", null, (s, e) => tell("brief over")));
            menu.Opening += (s, e) => Refresh();
            _icon.ContextMenuStrip = menu;
            _icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) open(); };
            Draw("–", false);
            _icon.Text = "Dell fans";
            _icon.Visible = true;
        }

        public void Show(Status s)
        {
            _last = s;
            _icon.Text = Wording.Tip(s);
            Draw(s.Temp.HasValue ? Math.Round(s.Temp.Value).ToString("0") : "–", s.Temp >= Hot);
        }

        public void Repaint()
        {
            _drawn = null;
            if (_last != null)
                Show(_last);
        }

        private void Refresh()
        {
            bool can = _last != null && !_last.Idle;
            foreach (var item in _modes)
            {
                item.Checked = _last != null && (Pick)item.Tag == _last.Always;
                item.Enabled = can && (_last.HasModes || (Pick)item.Tag == Pick.Curve);
            }
            bool counting = _last != null && _last.SecondsLeft > 0;
            _boost.Visible = _hush.Visible = !counting;
            _boost.Enabled = can;
            _hush.Enabled = can && _last.HasModes;
            _over.Visible = counting;
            _over.Text = counting ? "End now: " + Wording.Brief(_last).ToLowerInvariant() : "";
        }

        private void Draw(string text, bool hot)
        {
            string key = text + hot + Look.DarkTaskbar;
            if (key == _drawn)
                return;
            _drawn = key;
            int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var picture = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(picture))
                using (var brush = new SolidBrush(hot ? Color.FromArgb(0xF5, 0x81, 0x4B) : Look.DarkTaskbar ? Color.White : Color.FromArgb(0x14, 0x20, 0x2B)))
                using (var path = new GraphicsPath())
                using (var family = Family())
                {
                    // As large as it gets, whatever the number of digits.
                    path.AddString(text, family, (int)FontStyle.Regular, 100, PointF.Empty, StringFormat.GenericTypographic);
                    var box = path.GetBounds();
                    float scale = Math.Min(size / box.Width, 0.78f * size / Math.Max(box.Height, 20));
                    using (var fit = new Matrix())
                    {
                        fit.Translate(size / 2f, size / 2f);
                        fit.Scale(scale, scale);
                        fit.Translate(-box.X - box.Width / 2, -box.Y - box.Height / 2);
                        path.Transform(fit);
                    }
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPath(brush, path);
                }
                IntPtr handle = picture.GetHicon();
                var before = _icon.Icon;
                using (var borrowed = Icon.FromHandle(handle))
                    _icon.Icon = (Icon)borrowed.Clone();
                DestroyIcon(handle);
                before?.Dispose();
            }
        }

        private static FontFamily Family()
        {
            try { return new FontFamily("Bahnschrift"); }
            catch (ArgumentException) { return new FontFamily(GenericFontFamilies.SansSerif); }
        }

        public void Dispose()
        {
            _icon.Visible = false; // or it stays there until the mouse touches it
            _icon.Icon?.Dispose();
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);
    }
}
