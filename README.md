# FanControl.DellWmiPlugin

A [FanControl](https://github.com/Rem0o/FanControl.Releases) plugin for **newer Dell laptops** whose fan controls can't be reached by the built-in Dell plugin.

The built-in Dell plugin talks to the BIOS through the old I/O-port SMM interface. Many recent Dell machines no longer answer on that interface and only accept the same SMM commands over **ACPI-WMI** (the `LegacyDiags` class in `root\dcim\sysman\diagnostics`). On those machines the built-in plugin shows no fans at all. This plugin uses the WMI route instead, the same approach the Linux `dell-smm-hwmon` driver uses on modern Dells.

## What you get

- **A live dashboard** (new): temperature, power and fan speed with a look 20 seconds ahead, one sentence that says why the fan does what it does, and fan modes to click
- **Fan RPM** for each fan the BIOS reports
- **Fan control** per fan, paired automatically with its RPM sensor
- **An automatic fan scan** that finds out which speeds your laptop really has, and a report that shows them
- **Smooth speeds** (new, off by default): fan speeds *between* the BIOS's fixed stages, on laptops where the scan shows that it works
- **An autopilot** (new): it learns how your laptop warms up and cools down, and picks the slowest fan speed that keeps it cool
- **A cooling check** (new): it tells you when the laptop cools clearly worse than it used to, for example because of dust
- **A guard** (new): a small program that gives the fans back to the BIOS if FanControl crashes or freezes
- **BIOS temperature sensors** (CPU and board sensors), plus processor power and a heat forecast where Windows reports the power

No kernel driver is installed. Everything goes through Dell's own WMI interface.

## Tested hardware

| Model | BIOS fan levels | Status |
|---|---|---|
| Dell Latitude 5540 | Off / ~2,400 / ~4,000 RPM | Reading and control working. The BIOS holds no speed in between, but [smooth speeds](#smooth-speeds) work |
| Dell Inspiron 13 5320 | Off / ~2,500 / ~4,900 RPM, and a listed 6,600 RPM not yet confirmed | Reading and control working with v1.0 ([issue 1](../../issues/1)) |

Other Dell models that expose `LegacyDiags` may work. Reading RPM and temperatures is very likely to work on them. Fan **control** depends on whether the BIOS accepts the commands that hand over fan control. The fan scan finds that out for you. Please share its report, whether it worked or not.

## Requirements

- Windows 10/11
- FanControl V281 or newer. The plugin is made for both editions, .NET 10 and .NET 4.8. In FanControl itself it has only been tried with the .NET 10 edition so far
- FanControl running **as administrator**

## Check whether your laptop is supported

Run this in an **admin PowerShell**. If it lists `LegacyDiags` with an `Execute` method, the interface is there:

```powershell
Get-CimClass -Namespace root\dcim\sysman\diagnostics -ClassName LegacyDiags | Select CimClassName, CimClassMethods
```

## Install

1. Download [`FanControl.DellWmiPlugin.zip`](../../releases/latest/download/FanControl.DellWmiPlugin.zip) from the [latest release](../../releases/latest).
2. Close FanControl: right-click its icon next to the clock and choose Exit. Don't end it in Task Manager.
3. Create the folder `C:\Program Files (x86)\FanControl\Plugins\DellWmi` and copy the three files from the zip into it: `FanControl.DellWmiPlugin.dll` is the plugin, `DellWmi.Guard.exe` is [the guard](#the-guard) and `DellWmi.Dashboard.exe` is [the dashboard](#the-dashboard). The plugin also works without the other two.
4. Move the built-in `Plugins\DellPlugin` folder out of `Plugins`. On laptops it doesn't support it only produces errors, and on the others two plugins would fight over the same fans.
5. Start FanControl as administrator.

To update, do the same and replace the old files. Your curves, your fan scan and what the autopilot has learned are kept.

Or, after downloading the zip to your Downloads folder and closing FanControl, from an admin PowerShell:

```powershell
$fc = 'C:\Program Files (x86)\FanControl'
if (Get-Process FanControl -ErrorAction SilentlyContinue) {
    'FanControl is still running. Right-click its icon next to the clock, choose Exit, and run this again.'
} else {
    Stop-Service FanControl.Service -ErrorAction SilentlyContinue
    New-Item -ItemType Directory "$fc\Plugins\DellWmi" -Force | Out-Null
    Unblock-File "$env:USERPROFILE\Downloads\FanControl.DellWmiPlugin.zip"
    Expand-Archive "$env:USERPROFILE\Downloads\FanControl.DellWmiPlugin.zip" "$fc\Plugins\DellWmi" -Force
    Start-Service FanControl.Service -ErrorAction SilentlyContinue
    Start-Process "$fc\FanControl.exe"
}
```

If FanControl reports missing `Dell/...` sensors afterwards, those entries belong to the old plugin. Remove the old cards from your configuration.

## The dashboard

![The dashboard in light and dark, showing a simulated laptop](docs/dashboard.png)

The dashboard starts together with FanControl and shows the processor's temperature as a number next to the clock. Click that number to open it. Windows 11 may keep it behind the small arrow there. You can drag it out.

It shows what the laptop is doing, how warm the processor will be in 20 seconds, and in one sentence why the fan runs the way it does. It needs some minutes of use before it can look ahead, later a minute or two after each start, and laptops that don't report their power never get that part.

**Who sets the fan speed** is up to you:

- **My curve:** the curve you set in FanControl, as always. This is what you have until you pick something else.
- **Quiet, Balanced, Cool, Ultra:** the [autopilot](#autopilot) takes over. You don't need a curve for it.
- **On battery, switch to Quiet:** changes the mode when you unplug the laptop, and back when you plug it in.
- **Full speed for 10 minutes** and **Quiet for 30 minutes** end by themselves.

The fan's control has to be switched on in FanControl. If you switch it off there, the BIOS has the fan, whatever you picked here. The [emergency override](#safety) also counts more than any mode.

> **This is new and has only run for a short time on one real laptop so far,** a Latitude 5540. If something looks wrong, please open an issue with a screenshot.

**If you don't want it:** close FanControl and delete `DellWmi.Dashboard.exe`. Your curves then decide again.

## The fan scan

Dell laptop fans run at a few fixed stages, not at any speed you like. How many there are, and what they do, differs per model. The BIOS lists a speed for each stage, but that list can't always be trusted. So the plugin measures them.

**The first time FanControl starts with the plugin, you will hear the fans change speed for two to four minutes.** The scan waits until the laptop is cool (CPU at 70 °C or below), then runs each stage the BIOS lists and measures it. It also checks whether your laptop can hold a speed *between* two stages. If it can, you get that as an extra level. When it is done, FanControl shows the result.

The scan runs once. It runs again after a BIOS update, or if you delete `DellWmi.scan.txt` and restart FanControl. Wait for it to finish before you use FanControl's own calibration.

You'll find these files next to the plugin's DLL:

| File | What it is |
|---|---|
| `DellWmi.report.html` | The report: open it in a browser to see your fan speeds and what each curve percentage does |
| `DellWmi.scan.txt` | The same results as text, which the plugin reads at every start |
| `DellWmi.scan.interrupted` | Only there if a scan was cut off, for example by a crash. Delete it to allow another scan |
| `DellWmi.fans.taken` | Only there while a curve controls the fans. It tells the next start whether they were given back |
| `DellWmi.heat.txt` | What the [autopilot](#autopilot) has learned about your laptop. Delete it to start learning afresh |
| `DellWmi.smooth.txt` | Only there if you create it, to ask for [smooth speeds](#smooth-speeds) |
| `DellWmi.choices.txt` | The mode you picked in [the dashboard](#the-dashboard) |

The report has a button that opens a GitHub issue with the results filled in. They contain the laptop model, the BIOS version and fan speeds, but no service tag or personal data. Nothing is sent until you submit the issue.

### How fan curves map to fan speeds

The plugin picks the speed closest to the requested percentage of the fastest speed. For a laptop with stages at 2,500, 4,900 and 6,600 RPM that works out to:

| Curve output | Fan speed |
|---|---|
| Below 19% | Off |
| 19–56% | 2,500 RPM |
| 56–87% | 4,900 RPM |
| Above 87% | 6,600 RPM |

Your own table is in the report. **If you are updating from v1.0, check your curve after the scan:** if your laptop turns out to have more speeds than v1.0 used, the percentages shift.

## Smooth speeds

Many Dells jump from a quiet stage straight to a loud one. Smooth speeds fill that gap: the plugin switches gently between the two stages, and because a fan takes seconds to speed up or slow down, it stays close to a speed in between. This doesn't need any help from the BIOS.

> **This is new and has only run briefly on one real laptop so far,** a Latitude 5540. That is why it is off until you ask for it. If you try it, please share your report and tell us how it sounds.

**To turn it on:**

1. Close FanControl.
2. Create an empty file named `DellWmi.smooth.txt` next to the plugin's DLL.
3. Start FanControl and leave the laptop idle. It scans the fans again, which can take up to ten minutes.

The scan tests every wide gap between two stages and only uses smooth speeds where the fan stays steady. If they don't work on your laptop, it says so and everything stays as it was.

**To turn it off:** close FanControl, delete the file and start FanControl again. There is no new scan.

While a speed in between is in use, the fan speed moves up and down a little (by up to 330 RPM on the Latitude), and the plugin sends up to 40 stage changes a minute. The stages themselves run exactly as before.

## Autopilot

A fan curve only knows how hot it is *now*. So it speeds up for every short burst of work, although a fan can't cool a chip that quickly, and it is late when the work lasts.

The autopilot looks ahead. It reads how much power the processor draws, which Windows reports without any extra driver, and learns from normal use how your laptop turns that into heat and gets rid of it. Then it picks the slowest fan speed that keeps the temperature below its target. Short bursts go into the heatsink without any fan noise. Lasting work gets air before it is hot.

> **This is new and has only run for a few hours on one real laptop so far,** a Latitude 5540: nearly all of that with Ultra, and a few minutes with Balanced. Quiet and Cool have only run in simulation. If you try it, please tell us how it does.

**To use it,** pick a mode in [the dashboard](#the-dashboard). Or build it into a curve of your own:

1. In FanControl, add a **Linear** curve from 0 °C, 0% to 100 °C, 100%.
2. As its temperature source, choose one of these:

| Sensor | Keeps the processor below about | Good for |
|---|---|---|
| Dell Autopilot Quiet (fan %) | 80 °C, short bursts up to about 92 °C | Silence. The fan is often off |
| **Dell Autopilot Balanced (fan %)** | 70 °C, short bursts up to about 80 °C | Most people |
| Dell Autopilot Cool (fan %) | 60 °C, short bursts up to about 75 °C | A cool laptop. The fan runs most of the time |
| Dell Autopilot Ultra (fan %) | As cool as the fan can keep it. It aims for 50 °C | Heavy work and gaming, if you don't mind the noise. The fan never stops, goes to full speed at the first sign of work and slows down late |

3. Use that curve for the fan. Your old curve stays in the list, so you can switch back at any time.

The sensor's value is **not a temperature** but the fan percentage the autopilot wants, although FanControl shows it as °C: 60 °C means 60%, and 1 °C means that the fan may stop. The real temperature is taken from the BIOS's own processor sensor.

The autopilot also watches the other parts that your laptop's BIOS has sensors for, such as the graphics chip or the memory. If one of them gets unusually hot, it asks for more air than the processor needs. The BIOS doesn't measure everything, though, and drives are often missing. If you want one of those looked after too, add a **Mix** curve with the function **Max**, put the autopilot's curve and a curve of your own in it, and use that for the fan.

If the laptop does more work than its fan can cool, it gets hotter than the target with any setting, Ultra included. The fan then runs at full speed.

It needs a few minutes of use to learn the basics and keeps learning after that. Until then, and on laptops that don't report their power, it goes by the temperature and its trend, like a careful curve.

Two more sensors appear if your laptop reports its power. You can use them for curves of your own:

- **Dell Heat Forecast:** the temperature to expect in about 20 seconds
- **Dell CPU Power (W):** what the processor draws, in watts, although FanControl shows it as °C

### Cooling check

The plugin also notes, day by day, how many degrees each watt adds at the same fan speed. A warm room or hard work doesn't change that number, but dust does. If it gets about a third worse than in its best week, FanControl shows a message once. This needs at least twelve days of use, and power readings.

## Safety

- **Emergency override:** if the processor or any other part the BIOS measures reaches **95 °C**, all fans go to their fastest measured speed regardless of your curve, until it is back to 90 °C. A sensor that is evidently broken is ignored.
- **If full speed isn't enough:** some BIOSes can run the fans faster than the fastest stage they offer. If a part stays at 95 °C with the fans flat out, the BIOS gets them until it is cooler, unless it turns out to run them slower.
- **Stuck temperature sensor:** if the processor's sensor doesn't move however hard the processor works, the autopilots ask for full speed and FanControl shows a message.
- **Autopilot:** if the temperature gets 10 °C over its target or reaches 90 °C, it asks for full speed whatever its forecast says. It does the same if the temperature can't be read. If its forecasts turn out wrong, it goes by temperature alone.
- **During the scan:** if any sensor reaches 85 °C, the CPU temperature can't be read or the laptop goes to sleep, the scan stops and the BIOS takes over. The plugin tries again later.
- **If a scan is cut off:** the plugin notes each step before taking it. If FanControl or the laptop crashes during the scan, the next start gives the fans back to the BIOS, tells you which step it was, and does not scan again by itself.
- **Hand-back on exit:** when FanControl closes, or all controls are set back to automatic, the plugin re-enables the BIOS's own fan control.
- **One control, all fans:** Dell's BIOS hands over all fans or none. If you control only one, the others follow it. They never switch off, though: a fan only stops if its own control asks for that.
- **If the BIOS doesn't take its fans back:** the plugin keeps trying. After 10 seconds without success it runs the fans at full speed and tells you, so they are never left slow with nobody watching.
- **Sleep:** the BIOS gets the fans before the laptop goes to sleep, and your curve gets them back a few seconds after it wakes up.
- **If the BIOS takes its fans back:** the plugin notices by the stage or the speed, usually within 20 seconds to a minute, and re-applies your setting. If that keeps happening, it repeats the setting every few seconds. If even that doesn't help, it leaves the fans to the BIOS, tells you, and tries again later. It can't notice while the BIOS happens to run nearly the same speed you asked for.
- **If a fan stops turning for good:** the plugin gives it several pushes and then tells you which one it is. The other fans go on as before.
- **Crashes and freezes:** see [the guard](#the-guard). Without it, the fans stay at their last speed, which can be *off*, until FanControl starts again.

### The guard

While FanControl controls the fans, the BIOS doesn't. If FanControl then crashes, freezes or is ended in Task Manager, nobody looks after them. That is what `DellWmi.Guard.exe` is for. The plugin starts it and tells it once a second that all is well. If FanControl disappears, the guard gives the fans back to the BIOS within a few seconds. If FanControl freezes, it does so after a minute. It ends together with FanControl.

You can also start it by hand, with a double-click. It then gives the fans back to the BIOS at once and says whether that worked.

Without the guard, you can restore automatic fan control in an admin PowerShell:

```powershell
$i = Get-CimInstance -Namespace root\dcim\sysman\diagnostics -ClassName LegacyDiags | Select -First 1
$b = [byte[]][BitConverter]::GetBytes([uint32]0x31a3); $z = [byte[]](0,0,0,0)
Invoke-CimMethod -InputObject $i -MethodName Execute -Arguments @{EaxLen=[uint32]4;EaxVal=$b;EbxLen=[uint32]4;EbxVal=$z;EcxLen=[uint32]4;EcxVal=$z;EdxLen=[uint32]4;EdxVal=$z} | Out-Null
```

A few models need `0x35a3` instead of `0x31a3` in that command: Dell G5 5505, Latitude 5480, E6440 and E7440, OptiPlex 7000, Precision 5530, 7510, 7540 and M4800, and XPS 13 7390.

> **Use at your own risk.** The SMM commands were reverse-engineered by the Linux community, not documented by Dell. Test on your own machine and watch temperatures at first.

## Known side effects

These come with fan control on some Dells, whichever program does it. The plugin can't prevent them.

- **Brightness keys:** on some XPS, Precision and Inspiron models the keys for screen brightness don't work while a curve controls the fans. They work again once the BIOS has its fans back. The brightness slider in Windows works all the time.
- **Short hangs:** some BIOSes stop the whole laptop for up to half a second whenever they are asked about the fans. The plugin measures that. On such a laptop it asks only every few seconds and doesn't scan the fans, so it also reacts more slowly. If that BIOS keeps taking its fans back as well, the plugin leaves them to it.
- **Other fan programs:** use only one at a time. Dell Power Manager, Alienware Command Center, DellFanManagement or a second Dell plugin can take the fans away from this one, and the other way round.

## Build from source

Requires the .NET 10 SDK, and Windows for the guard and the dashboard.

```
dotnet build src -c Release
dotnet build guard -c Release
dotnet build dashboard -c Release
```

The outputs are `src/bin/Release/netstandard2.0/FanControl.DellWmiPlugin.dll`, `guard/bin/Release/net48/DellWmi.Guard.exe` and `dashboard/bin/Release/net48/DellWmi.Dashboard.exe`. One DLL serves both editions of FanControl. The `lib` folder holds `FanControl.Plugins.dll`, which is only needed to compile.

```
dotnet test tests
```

The tests run the plugin against a simulated laptop, so they don't need a Dell. They run twice, on .NET 10 and on .NET 4.8, and the second needs Windows. Reports from real laptops go into [`tests/reports`](tests/reports) and are checked on every build. Heat recordings are in [`tests/recordings`](tests/recordings). They also run it on thousands of made-up Dells with different fans, BIOSes and heatsinks, many of which misbehave: they take their fans back, report nonsense, crash, freeze or fall asleep at the worst moment. The design notes explain [how the scan decides](docs/superpowers/specs/2026-12-22-fan-scan-design.md), [how smooth speeds work](docs/superpowers/specs/2026-12-23-smooth-speeds-design.md), [how the autopilot learns](docs/superpowers/specs/2026-12-23-autopilot-design.md), [what can go wrong on a Dell](docs/superpowers/specs/2026-12-23-all-dells-design.md) and [how the dashboard talks to the plugin](docs/superpowers/specs/2026-12-24-dashboard-design.md).

## Credits

- [FanControl](https://github.com/Rem0o/FanControl.Releases) by Rémi Mercier, and the original [FanControl.DellPlugin](https://github.com/Rem0o/FanControl.DellPlugin)
- [DellFanManagement](https://github.com/AaronKelley/DellFanManagement) by Aaron Kelley and its users, whose reports show how differently Dells behave
- The Linux [dell-smm-hwmon](https://docs.kernel.org/hwmon/dell-smm-hwmon.html) driver documentation, for the SMM command set, the WMI SMM interface and the models that need the `0x34A3` / `0x35A3` command pair

## License

MIT. See [LICENSE](LICENSE).
