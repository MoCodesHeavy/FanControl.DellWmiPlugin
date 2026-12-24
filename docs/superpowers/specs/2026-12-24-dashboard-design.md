# The dashboard

2026-12-24, for version 1.5.0

## Why

FanControl gives a plugin sensors and controls, and nothing else: no window, no units other than °C and RPM. So the autopilot's sensors show "60 °C" and mean 60% fan, and its first user took a "1 °C" for a fault. Nobody could see why the fan had just got louder, and changing the mode meant rewiring curves.

The dashboard answers three questions: how warm is it and where is that going, why does the fan do what it does, and who decides. It also makes the last one a single click.

## Shape

A program of its own, `DellWmi.Dashboard.exe` (.NET Framework 4.8, WPF), next to the plugin's DLL. The plugin starts it as a child, like the guard.

- **Plugin to dashboard:** one line a second on its standard input, `Dell WMI status 1` and then `name=value` cells separated by tabs. Both programs compile the same `Status.cs`. Unknown cells are skipped.
- **Dashboard to plugin:** one line per click on its standard output: `always Ultra`, `battery Quiet`, `battery same`, `brief Full 600`, `brief over`, `seen`. Anything else is ignored.
- There is no port, no web server and no named pipe, so no other program can reach the fans through it. It runs as administrator only because FanControl does.
- When FanControl ends, no matter how, the pipe closes and the dashboard ends.
- If the dashboard ends or hangs, the fans don't notice: sending never blocks, and at most five lines wait.

## Rules

1. Without a click nothing changes. A test compares the BIOS commands with and without a dashboard, and they are identical.
2. FanControl's own switch for the fan is the master. If it is off, the BIOS has the fans, whatever is picked.
3. The 95 °C emergency beats every mode.
4. "Quiet for 30 minutes" and the like end by themselves, and also when a mode is picked. They aren't saved. The longest possible is four hours.
5. The modes are saved in `DellWmi.choices.txt`. They only count while there is a dashboard to change them in: if the exe is missing or has ended, the curves decide, and the log says so.
6. The window opens by itself once, the very first time, because Windows 11 hides new icons next to the clock.

## Which autopilot does the curve follow?

People who use an autopilot do it through a curve, and the dashboard should say "follows Ultra" rather than "a curve". The plugin can't see the curve, only the percentage it asks for. `Likeness` compares that with what each autopilot wants. It needs a minute of close agreement, a clear lead over the other three, and at least two changes that the curve went along with. A curve that always asks for 100% looks like Ultra otherwise.

## Look

Two hues only: warm for heat, blue for air. Power is grey, since it causes the one and calls for the other. The three charts are strips on one time axis, which continues 20 seconds past "now" with what the plugin expects. That is the one thing no other fan program shows, so it gets the space.

It follows Windows' light or dark theme and high contrast. Everything works with the keyboard and a screen reader. It draws in software: with the graphics chip it took twice the memory, and it would have kept that chip awake.

## Not included

- **Dell's thermal modes** (Quiet, Cool, Performance in Dell Power Manager): a BIOS setting that outlasts FanControl. Too much to change from a fan plugin without a way to put it back.
- **Long-term history on disk:** the cooling check already keeps the one number per day that matters.
