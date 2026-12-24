using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace FanControl.DellWmiPlugin
{
    /// <summary>The scan as a page for people: what each stage did, and what curve percentages now mean.</summary>
    internal static class ReportHtml
    {
        private const string NewIssue = "https://github.com/MoCodesHeavy/FanControl.DellWmiPlugin/issues/new?template=laptop-report.yml";
        private const int LongestUrl = 7500; // GitHub refuses links much longer than this

        private const int Width = 860, Height = 300, Left = 52, Right = 14, Top = 34, Bottom = 30;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Write(ScanResult scan)
        {
            var plans = scan.Fans.Select(f => LevelPlan.From(f)).ToList();
            string text = ScanText.Write(scan);
            string laptop = scan.Model.Length == 0 ? "This laptop" : scan.Model.StartsWith("Dell", StringComparison.OrdinalIgnoreCase) ? scan.Model : "Dell " + scan.Model;

            return Page
                .Replace("{{title}}", E(laptop))
                .Replace("{{sub}}", E("BIOS " + scan.Bios + ", scanned " + scan.Date + " by Dell WMI plugin " + scan.Plugin))
                .Replace("{{headline}}", E(Headline(scan, plans)))
                .Replace("{{ranges}}", Ranges(scan, plans))
                .Replace("{{smooth}}", scan.SwitchAccepted && !scan.SmoothTested && plans.Any(p => FanScanner.WideGaps(p).Count > 0) ? HowToGetSmoothSpeeds : "")
                .Replace("{{autopilot}}", plans.Any(p => p != null) ? HowToUseTheAutopilot : "")
                .Replace("{{chart}}", Chart(scan))
                .Replace("{{stages}}", Stages(scan))
                .Replace("{{share}}", E(IssueLink(scan, text)))
                .Replace("{{text}}", E(text));
        }

        private static string Headline(ScanResult scan, List<LevelPlan> plans)
        {
            if (!scan.SwitchAccepted)
                return "This BIOS refused to hand over fan control, so the fans were left alone.";
            var best = plans.Where(p => p != null).OrderByDescending(p => p.Levels.Count).FirstOrDefault();
            if (best == null)
                return "The fans did not follow the stages, so the plugin keeps to its standard settings.";
            int stages = best.Levels.Count(l => !l.Held && !l.Smooth) - 1;
            int gaps = best.Levels.Count(l => l.Smooth);
            return (scan.Fans.Count == 1 ? "Your fan has " : "Your fans have ") + stages + " speeds" +
                (gaps > 0 ? (scan.Fans.Count == 1 ? ", and runs" : ", and run") + " smoothly at " + (gaps == stages - 1 ? "nearly any speed in between." : "many speeds in between.")
                    : best.Levels.Any(l => l.Held) ? ", and can hold one more in between." : ".") +
                (plans.Contains(null) ? " One fan did not follow the stages." : "");
        }

        private static string Ranges(ScanResult scan, List<LevelPlan> plans)
        {
            var sb = new StringBuilder();
            // Fans that behave alike share one table.
            foreach (var alike in scan.Fans.Zip(plans, (fan, plan) => new { fan, plan }).Where(f => f.plan != null).GroupBy(f => string.Join(" ", f.plan.Levels.Select(l => l.Stage + ":" + Speed(l)))))
            {
                var plan = alike.First().plan;
                var ranges = plan.Ranges().ToList();
                sb.Append("<h3>").Append(alike.Count() == 1 ? "Fan " : "Fans ").Append(string.Join(" and ", alike.Select(f => f.fan.Number))).Append("</h3><div class=\"band\" aria-hidden=\"true\">");
                for (int r = 0; r < ranges.Count; r++)
                {
                    float width = ranges[r].To - ranges[r].From;
                    // Darker is faster; five steps of one hue are enough for any plan and fold evenly over fewer.
                    int shade = r == 0 ? 0 : (int)Math.Round(1 + 4.0 * (r - 1) / Math.Max(1, ranges.Count - 2));
                    sb.Append("<span class=\"s").Append(shade).Append("\" style=\"flex-grow:").Append(N(width)).Append("\">")
                        .Append(width >= 9 ? Speed(ranges[r].Level) : "").Append("</span>");
                }
                sb.Append("</div><table><thead><tr><th>Curve output</th><th>Fan speed</th><th>Aim for</th><th>How</th></tr></thead><tbody>");
                foreach (var r in ranges)
                {
                    sb.Append("<tr><td>").Append(r.From <= 0 ? "Up to " + N(r.To) + "%" : r.To >= 100 ? "Above " + N(r.From) + "%" : N(r.From) + "% to " + N(r.To) + "%")
                        .Append("</td><td>").Append(r.Level.Rpm < 1 ? "Off" : Speed(r.Level) + " RPM")
                        .Append("</td><td>").Append(r.Level.Smooth ? "Any value" : N(plan.PercentOf(r.Level.Rpm) ?? 0) + "%").Append("</td><td>")
                        .Append(r.Level.Smooth ? "Follows the curve (stages " + r.Level.Stage + " and " + r.Level.HighStage + ")"
                            : r.Level.Held ? "Held between stages " + r.Level.Stage + " and " + r.Level.HighStage : "Stage " + r.Level.Stage).Append("</td></tr>");
                }
                sb.Append("</tbody></table>");
            }
            return sb.Length > 0 ? sb.ToString() : "<p>There is nothing to show here. Without measured speeds, curves work as they did in version 1.0.</p>";
        }

        private static string Stages(ScanResult scan)
        {
            var sb = new StringBuilder("<table><thead><tr><th>Fan</th><th>Stage</th><th>BIOS lists</th><th>Measured</th><th>What it does</th></tr></thead><tbody>");
            foreach (var fan in scan.Fans)
            {
                var verdicts = fan.Verdicts();
                Action<string, float?, float?, string> row = (stage, listed, measured, what) =>
                    sb.Append("<tr><td>").Append(fan.Number).Append("</td><td>").Append(stage).Append("</td><td>").Append(Rpm(listed))
                        .Append("</td><td>").Append(Rpm(measured)).Append("</td><td>").Append(what).Append("</td></tr>");

                row("BIOS control", null, fan.BiosRpm, "What the BIOS chose while the laptop was cool");
                if (fan.BiosRpmHeld.HasValue)
                    row("No stage", null, fan.BiosRpmHeld, "Control taken without choosing a stage: the fan " +
                        (fan.BiosRpm.HasValue && FanScan.Close(fan.BiosRpm.Value, fan.BiosRpmHeld.Value) ? "kept its speed" : "changed speed"));
                bool followed = LevelPlan.From(fan) != null;
                for (int i = 0; i < fan.Stages.Count; i++)
                    row(fan.Stages[i].Stage.ToString(Inv), fan.Stages[i].Listed, fan.Stages[i].Measured, followed || verdicts[i] != Verdict.Level ? Explain(verdicts[i], fan.Stages[i], fan) : "The other stages gave no other speed, not used");
                foreach (var hold in fan.Holds)
                    row(hold.Low + " to " + hold.High, null, hold.Held, Explain(hold, fan));
                foreach (var glide in fan.Glides)
                    row(glide.Low + " to " + glide.High, null, glide.Average, Explain(glide));
            }
            return sb.Append("</tbody></table>").ToString();
        }

        private static string Explain(Verdict verdict, StageScan stage, FanScan fan)
        {
            switch (verdict)
            {
                case Verdict.Off: return "Off (not run)";
                case Verdict.Level: return "A real speed";
                case Verdict.SameAsLower: return "Same speed as a lower stage, not used";
                case Verdict.HandsBack: return "Gives the fan back to the BIOS, not used";
                case Verdict.NoSpin: return "The fan does not turn, not used";
                default:
                    var below = fan.Stage(stage.Stage - 1);
                    return stage.Listed.HasValue && stage.Listed == below?.Listed ? "Listed the same as stage " + below.Stage + ", not run" : "Not run";
            }
        }

        private static string Explain(BetweenScan between, FanScan fan)
        {
            switch (between.Judge(fan))
            {
                case Verdict.Level: return "Aimed for " + Rpm(between.Aimed) + " and the fan stayed at this speed";
                case Verdict.HandsBack: return "Aimed for " + Rpm(between.Aimed) + ", but the BIOS kept steering, not used";
                default: return "Aimed for " + Rpm(between.Aimed) + ", but the fan went back to a stage, not used";
            }
        }

        private static string Explain(GlideScan glide)
        {
            string aimed = "Switched gently between the stages, aiming for " + Rpm(glide.Aimed);
            if (glide.Works)
                return aimed + ": the fan stayed between " + Rpm(glide.Lowest) + " and " + Rpm(glide.Highest);
            return aimed + (glide.Followed ? ", but the fan ran too unevenly, from " + Rpm(glide.Lowest) + " to " + Rpm(glide.Highest) + ", not used" : ", but the fan did not follow, not used");
        }

        private static string Chart(ScanResult scan)
        {
            var trace = scan.Trace;
            if (trace.Count < 2)
                return "";
            int seconds = Math.Max(1, trace[trace.Count - 1].Second);
            int fastest = trace.SelectMany(p => p.Rpm).Max() ?? 0;
            int tick = fastest > 5000 ? 2000 : 1000;
            int ceiling = Math.Max(tick, (fastest + tick - 1) / tick * tick);
            Func<double, double> x = s => Left + s / seconds * (Width - Left - Right);
            Func<double, double> y = rpm => Top + (1 - rpm / ceiling) * (Height - Top - Bottom);

            var sb = new StringBuilder();
            if (scan.Fans.Count > 1)
            {
                sb.Append("<p class=\"legend\">");
                foreach (var fan in scan.Fans)
                    sb.Append("<span><i class=\"f").Append(fan.Number).Append("\"></i>Fan ").Append(fan.Number).Append("</span>");
                sb.Append("</p>");
            }
            sb.Append("<div class=\"scroll\"><div class=\"plot\"><svg viewBox=\"0 0 ").Append(Width).Append(' ').Append(Height)
                .Append("\" role=\"img\" aria-label=\"Fan speed over the ").Append(seconds).Append(" seconds of the scan. The table below has the settled speeds.\">");

            for (int rpm = 0; rpm <= ceiling; rpm += tick)
                sb.Append("<path class=\"grid\" d=\"M").Append(Left).Append(' ').Append(N1(y(rpm))).Append('H').Append(Width - Right).Append("\"/><text class=\"tick\" text-anchor=\"end\" x=\"")
                    .Append(Left - 8).Append("\" y=\"").Append(N1(y(rpm) + 4)).Append("\">").Append(rpm.ToString("N0", Inv)).Append("</text>");
            for (int s = 0; s <= seconds; s += seconds > 100 ? 30 : 15)
                sb.Append("<text class=\"tick\" text-anchor=\"middle\" x=\"").Append(N1(x(s))).Append("\" y=\"").Append(Height - 8).Append("\">").Append(s).Append(s == 0 ? " s" : "").Append("</text>");

            var steps = trace.Where(p => p.Step != null).ToList();
            for (int i = 0; i < steps.Count; i++)
            {
                double from = x(steps[i].Second), to = i + 1 < steps.Count ? x(steps[i + 1].Second) : Width - Right;
                string name = Short(steps[i].Step);
                if (i > 0)
                    sb.Append("<path class=\"step\" d=\"M").Append(N1(from)).Append(' ').Append(Top - 24).Append('V').Append(Height - Bottom).Append("\"/>");
                if (to - from > name.Length * 6.6 + 10)
                    sb.Append("<text class=\"name\" x=\"").Append(N1(from + 6)).Append("\" y=\"").Append(Top - 12).Append("\">").Append(E(name)).Append("</text>");
            }

            for (int f = 0; f < scan.Fans.Count; f++)
            {
                var d = new StringBuilder();
                bool pen = false;
                foreach (var p in trace)
                {
                    int? rpm = f < p.Rpm.Length ? p.Rpm[f] : null;
                    if (rpm.HasValue)
                        d.Append(pen ? 'L' : 'M').Append(N1(x(p.Second))).Append(' ').Append(N1(y(rpm.Value)));
                    pen = rpm.HasValue;
                }
                sb.Append("<path class=\"line f").Append(scan.Fans[f].Number).Append("\" d=\"").Append(d).Append("\"/>");
            }
            sb.Append("<path id=\"hair\" class=\"hair\" d=\"M0 ").Append(Top).Append('V').Append(Height - Bottom).Append("\"/></svg><div id=\"tip\" hidden></div></div></div>");

            // Numbers and nothing else go into the script; names are looked up in the page as text.
            sb.Append("<script>const trace=[").Append(string.Join(",", trace.Select(p =>
                "[" + p.Second.ToString(Inv) + "," + string.Join(",", p.Rpm.Select(r => r.HasValue ? r.Value.ToString(Inv) : "null")) + "]")))
                .Append("],fans=[").Append(string.Join(",", scan.Fans.Select(fan => fan.Number.ToString(Inv))))
                .Append("],box={w:").Append(Width).Append(",l:").Append(Left).Append(",r:").Append(Right).Append(",s:").Append(seconds).Append("};</script>");
            return sb.ToString();
        }

        private static string Short(string step)
        {
            string last = step.Split(',').Last().Trim();
            return last.StartsWith("Holding") ? "Hold" : last.StartsWith("Gliding") ? "Glide" : last.StartsWith("Back to stage") ? "Stage" + last.Substring("Back to stage".Length)
                : last == "Taking control" ? "No stage" : last == "BIOS control" ? "BIOS" : last;
        }

        private static string IssueLink(ScanResult scan, string text)
        {
            Func<string, string> link = t => NewIssue + "&title=" + Uri.EscapeDataString("Fan report: " + scan.Model) + "&report=" + Uri.EscapeDataString(t);
            return link(text).Length <= LongestUrl ? link(text) : link(ScanText.Write(scan, trace: false));
        }

        private static string Speed(FanLevel level) => level.Smooth ? Speed(level.MinRpm) + " to " + Speed(level.MaxRpm) : level.Rpm < 1 ? "Off" : Speed(level.Rpm);
        private static string Speed(float rpm) => (Math.Round(rpm / 50) * 50).ToString("N0", Inv);
        private static string Rpm(float? rpm) => rpm.HasValue ? rpm.Value.ToString("N0", Inv) : "–";
        private static string N(float value) => Math.Round(value).ToString("0", Inv);
        private static string N1(double value) => value.ToString("0.#", Inv);
        private static string E(string s) => WebUtility.HtmlEncode(s);

        private const string HowToGetSmoothSpeeds = "<h3>Want the speeds in between?</h3><p>The plugin can try <b>smooth speeds</b>: it switches gently between two stages, so that the fan stays at a speed in between. " +
            "This is new, so it is off until you ask for it. Create an empty file named <code>" + ScanStore.SmoothFileName + "</code> next to the plugin's DLL and restart FanControl. " +
            "It then scans the fans again and only uses smooth speeds if they work on this laptop. To go back, delete the file and restart FanControl.</p>";

        private const string HowToUseTheAutopilot = "<h3>Don't want to tune a curve?</h3><p>Let the <b>autopilot</b> do it. It learns how this laptop warms up and cools down, and picks the slowest fan speed that keeps it cool. " +
            "In FanControl, create a Linear curve from 0 °C, 0% to 100 °C, 100%, choose <b>Dell Autopilot Balanced (fan %)</b> as its temperature source, and use that curve for the fan. " +
            "Quiet lets the laptop get warmer, Cool keeps it cooler, and Ultra cools as hard as the fan can, noise or not.</p>";

        private const string Page = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Fan report: {{title}}</title>
<style>
:root { color-scheme: light dark; --page:#f6f6f5; --card:#fff; --ink:#191919; --soft:#5f5f5f; --rule:#e3e3e1; --accent:#1b64be;
  --f1:#257de0; --f2:#f47230; --f3:#00b894; --f4:#f2a600; --f5:#ee7fac; --f6:#008a17; --f7:#6a4ce2; --f8:#ec4647;
  --s0:#ececea; --s1:#cce3fd; --s2:#84b9f3; --s3:#338ced; --s4:#1b64be; --s5:#0e3d7e; --on-light:#191919; --on-dark:#fff; }
@media (prefers-color-scheme: dark) { :root { --page:#111; --card:#191919; --ink:#efefef; --soft:#a3a3a3; --rule:#2f2f2f; --accent:#6aabf1;
  --f1:#338ced; --f2:#e76624; --f3:#00a888; --f4:#d28e05; --f5:#e24d8b; --f6:#0aac23; --f7:#9887ef; --f8:#eb6263; --s0:#2a2a2a; } }
* { box-sizing:border-box; }
body { margin:0; background:var(--page); color:var(--ink); font:16px/1.5 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif; }
main { max-width:920px; margin:0 auto; padding:48px 20px 72px; }
h1 { font-size:32px; line-height:1.2; margin:0 0 4px; font-weight:600; letter-spacing:-.01em; }
h2 { font-size:20px; margin:0 0 4px; font-weight:600; }
h3 { font-size:15px; margin:22px 0 8px; font-weight:600; }
p { margin:0 0 12px; max-width:68ch; }
.sub, .note { color:var(--soft); }
.headline { font-size:20px; margin:20px 0 28px; }
section { background:var(--card); border:1px solid var(--rule); border-radius:10px; padding:24px; margin:0 0 20px; }
.band { display:flex; gap:2px; }
.band span { flex-basis:0; min-width:0; height:28px; border-radius:4px; padding:0 8px; font-size:13px; line-height:28px; font-weight:600; white-space:nowrap; color:var(--on-light); }
.band .s0 { background:var(--s0); color:var(--ink); } .band .s1 { background:var(--s1); } .band .s2 { background:var(--s2); }
.band .s3 { background:var(--s3); } .band .s4 { background:var(--s4); color:var(--on-dark); } .band .s5 { background:var(--s5); color:var(--on-dark); }
.scroll { overflow-x:auto; }
table { border-collapse:collapse; width:100%; margin-top:12px; font-size:14px; font-variant-numeric:tabular-nums; }
th { text-align:left; font-weight:600; color:var(--soft); }
th, td { padding:7px 20px 7px 0; border-bottom:1px solid var(--rule); white-space:nowrap; }
tr:last-child td { border-bottom:0; }
.legend { display:flex; gap:18px; font-size:14px; margin:12px 0 4px; }
.legend i { display:inline-block; width:18px; height:0; border-top:2px solid; vertical-align:middle; margin-right:7px; }
i.f1 { border-color:var(--f1); } i.f2 { border-color:var(--f2); } i.f3 { border-color:var(--f3); } i.f4 { border-color:var(--f4); }
i.f5 { border-color:var(--f5); } i.f6 { border-color:var(--f6); } i.f7 { border-color:var(--f7); } i.f8 { border-color:var(--f8); }
.plot { position:relative; min-width:640px; }
svg { display:block; width:100%; height:auto; overflow:visible; }
.grid, .step { stroke:var(--rule); stroke-width:1; fill:none; }
.hair { stroke:var(--soft); stroke-width:1; visibility:hidden; }
.line { fill:none; stroke-width:2; stroke-linejoin:round; stroke-linecap:round; }
.line.f1 { stroke:var(--f1); } .line.f2 { stroke:var(--f2); } .line.f3 { stroke:var(--f3); } .line.f4 { stroke:var(--f4); }
.line.f5 { stroke:var(--f5); } .line.f6 { stroke:var(--f6); } .line.f7 { stroke:var(--f7); } .line.f8 { stroke:var(--f8); }
/* Fans often run at the same speed. Dashes let the line underneath show. */
.line.f2, .line.f4, .line.f6, .line.f8 { stroke-dasharray:6 6; stroke-linecap:butt; }
.legend .f2, .legend .f4, .legend .f6, .legend .f8, #tip .f2, #tip .f4, #tip .f6, #tip .f8 { border-top-style:dashed; }
text { fill:var(--soft); font-size:12px; } text.name { fill:var(--ink); }
#tip { position:absolute; top:44px; pointer-events:none; background:var(--card); border:1px solid var(--rule); border-radius:6px; padding:6px 10px; font-size:13px; white-space:nowrap; box-shadow:0 2px 8px #0002; }
#tip b { font-weight:600; }
#tip i { display:inline-block; width:14px; border-top-width:2px; border-top-style:solid; vertical-align:middle; margin-right:6px; }
.actions { display:flex; flex-wrap:wrap; gap:10px; margin:16px 0; }
.actions a, .actions button { font:inherit; font-weight:600; border-radius:6px; padding:8px 16px; cursor:pointer; text-decoration:none; border:1px solid var(--accent); }
.actions a { background:var(--accent); color:var(--card); } .actions button { background:none; color:var(--accent); }
:focus-visible { outline:2px solid var(--accent); outline-offset:2px; }
pre { margin:12px 0 0; padding:14px; background:var(--page); border-radius:6px; font:13px/1.45 "Cascadia Mono",Consolas,monospace; overflow:auto; max-height:320px; }
summary { cursor:pointer; }
</style>
</head>
<body>
<main>
<h1>{{title}}</h1>
<p class="sub">{{sub}}</p>
<p class="headline">{{headline}}</p>
<section>
<h2>What your curve percentages do</h2>
<p class="note">The fan runs at the nearest speed it has. Put flat parts of a curve at the "aim for" value, well inside a range, so small temperature changes don't switch speeds.</p>
<div class="scroll">{{ranges}}</div>
{{smooth}}
{{autopilot}}
</section>
<section>
<h2>What happened during the scan</h2>
<p class="note">Fan speed in RPM, second by second.</p>
{{chart}}
<div class="scroll">{{stages}}</div>
</section>
<section>
<h2>Share this report</h2>
<p>Each report helps the plugin support more laptops. It holds the laptop model, the BIOS version and fan speeds. There is no service tag, name or other personal data in it. Nothing is sent until you submit the issue on GitHub.</p>
<div class="actions"><a href="{{share}}" target="_blank" rel="noopener">Open a GitHub issue</a><button type="button" id="copy">Copy as text</button></div>
<details><summary>Show the text</summary><pre id="text">{{text}}</pre></details>
</section>
</main>
<script>
document.getElementById('copy').onclick = async e => {
  const text = document.getElementById('text');
  try { await navigator.clipboard.writeText(text.textContent); e.target.textContent = 'Copied'; }
  catch { text.parentElement.open = true; getSelection().selectAllChildren(text); e.target.textContent = 'Selected, press Ctrl+C'; }
};
const plot = document.querySelector('.plot');
if (plot) {
  const svg = plot.querySelector('svg'), hair = document.getElementById('hair'), tip = document.getElementById('tip');
  plot.onpointermove = e => {
    const r = svg.getBoundingClientRect(), scale = r.width / box.w;
    const second = ((e.clientX - r.left) / scale - box.l) / (box.w - box.l - box.r) * box.s;
    const p = trace.reduce((a, b) => Math.abs(b[0] - second) < Math.abs(a[0] - second) ? b : a);
    const x = box.l + p[0] / box.s * (box.w - box.l - box.r);
    hair.setAttribute('transform', `translate(${x} 0)`); hair.style.visibility = 'visible';
    tip.replaceChildren(`${p[0]} s`);
    fans.forEach((n, i) => {
      const row = document.createElement('div'), key = document.createElement('i'), rpm = document.createElement('b');
      key.className = 'f' + n; rpm.textContent = p[i + 1] === null ? 'no reading' : p[i + 1].toLocaleString('en') + ' RPM';
      row.append(key, rpm, ` Fan ${n}`); tip.append(row);
    });
    tip.hidden = false;
    tip.style.left = Math.min(x * scale + 12, r.width - tip.offsetWidth) + 'px';
  };
  plot.onpointerleave = () => { tip.hidden = true; hair.style.visibility = 'hidden'; };
}
</script>
</body>
</html>
""";
    }
}
