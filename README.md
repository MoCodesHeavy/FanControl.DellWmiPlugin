# FanControl.DellWmiPlugin

A [FanControl](https://github.com/Rem0o/FanControl.Releases) plugin for **newer Dell laptops** whose fan controls can't be reached by the built-in Dell plugin.

The built-in Dell plugin talks to the BIOS through the old I/O-port SMM interface. Many recent Dell machines no longer answer on that interface and only accept the same SMM commands over **ACPI-WMI** (the `LegacyDiags` class in `root\dcim\sysman\diagnostics`). On those machines the built-in plugin shows no fans at all. This plugin uses the WMI route instead, the same approach the Linux `dell-smm-hwmon` driver uses on modern Dells.

## What you get

- **Fan RPM** for each fan the BIOS reports
- **Fan control** per fan, paired automatically with its RPM sensor
- **An automatic fan scan** that finds out which speeds your laptop really has, and a report that shows them
- **BIOS temperature sensors** (CPU and board sensors)

No kernel driver is installed. Everything goes through Dell's own WMI interface.

## Tested hardware

| Model | BIOS fan levels | Status |
|---|---|---|
| Dell Latitude 5540 | Off / ~2,400 / ~4,000 RPM | Reading and control working. Scanned with v1.1: no speed in between can be held |
| Dell Inspiron 13 5320 | Off / ~2,500 / ~4,900 RPM, and a listed 6,600 RPM not yet confirmed | Reading and control working with v1.0 ([issue 1](../../issues/1)) |

Other Dell models that expose `LegacyDiags` may work. Reading RPM and temperatures is very likely to work on them. Fan **control** depends on whether the BIOS accepts the commands that hand over fan control. The fan scan finds that out for you. Please share its report, whether it worked or not.

## Requirements

- Windows 10/11
- FanControl V281 or newer (.NET 10 build)
- FanControl running **as administrator**

## Check whether your laptop is supported

Run this in an **admin PowerShell**. If it lists `LegacyDiags` with an `Execute` method, the interface is there:

```powershell
Get-CimClass -Namespace root\dcim\sysman\diagnostics -ClassName LegacyDiags | Select CimClassName, CimClassMethods
```

## Install

1. Download `FanControl.DellWmiPlugin.dll` from the [Releases](../../releases) page.
2. Close FanControl.
3. Create the folder `C:\Program Files (x86)\FanControl\Plugins\DellWmi` and copy the DLL into it.
4. Optional: move the built-in `Plugins\DellPlugin` folder out of `Plugins`. On unsupported machines it only produces errors.
5. Start FanControl as administrator.

Or, from an admin PowerShell after downloading the DLL to your Downloads folder:

```powershell
$fc = 'C:\Program Files (x86)\FanControl'
Stop-Process -Name FanControl -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory "$fc\Plugins\DellWmi" -Force | Out-Null
Copy-Item "$env:USERPROFILE\Downloads\FanControl.DellWmiPlugin.dll" "$fc\Plugins\DellWmi\" -Force
Unblock-File "$fc\Plugins\DellWmi\FanControl.DellWmiPlugin.dll"
```

If FanControl reports missing `Dell/...` sensors afterwards, those entries belong to the old plugin. Remove the old cards from your configuration.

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

## Safety

- **Emergency override:** if the BIOS CPU sensor reaches **95 °C**, all fans go to their fastest measured speed regardless of your curve, until the CPU is back to 90 °C.
- **During the scan:** if any sensor reaches 85 °C, the CPU temperature can't be read or the laptop goes to sleep, the scan stops and the BIOS takes over. The plugin tries again later.
- **If a scan is cut off:** the plugin notes each step before taking it. If FanControl or the laptop crashes during the scan, the next start gives the fans back to the BIOS, tells you which step it was, and does not scan again by itself.
- **Hand-back on exit:** when FanControl closes, or all controls are set back to automatic, the plugin re-enables the BIOS's own fan control.
- **One control, all fans:** Dell's BIOS hands over all fans or none. If you control only one, the others follow it. They never switch off, though: a fan only stops if its own control asks for that.
- **If the BIOS doesn't take its fans back:** the plugin keeps trying. After 10 seconds without success it runs the fans at full speed and tells you, so they are never left slow with nobody watching.
- **Sleep/resume:** if the BIOS takes control back after resume, the plugin notices within about 20 seconds and re-applies your setting. It can't notice while the BIOS happens to run the same stage you asked for.
- **Crashes:** if FanControl is killed or crashes while it controls the fans, they stay at their last speed until you reboot or run the restore command below.

Restore BIOS automatic fan control manually (admin PowerShell):

```powershell
$i = Get-CimInstance -Namespace root\dcim\sysman\diagnostics -ClassName LegacyDiags | Select -First 1
$b = [byte[]][BitConverter]::GetBytes([uint32]0x31a3); $z = [byte[]](0,0,0,0)
Invoke-CimMethod -InputObject $i -MethodName Execute -Arguments @{EaxLen=[uint32]4;EaxVal=$b;EbxLen=[uint32]4;EbxVal=$z;EcxLen=[uint32]4;EcxVal=$z;EdxLen=[uint32]4;EdxVal=$z} | Out-Null
```

A few models need `0x35a3` instead of `0x31a3` in that command: Dell G5 5505, Latitude 5480, E6440 and E7440, OptiPlex 7000, Precision 5530, 7510, 7540 and M4800, and XPS 13 7390.

> **Use at your own risk.** The SMM commands were reverse-engineered by the Linux community, not documented by Dell. Test on your own machine and watch temperatures at first.

## Build from source

Requires the .NET 10 SDK.

```
dotnet build src -c Release
```

The output is `src/bin/Release/net10.0/FanControl.DellWmiPlugin.dll`. The `lib` folder holds the two reference assemblies needed to compile: `FanControl.Plugins.dll` from FanControl and `System.Management.dll` from .NET. Both already ship with FanControl, so they are not copied to the output.

```
dotnet test tests
```

The tests run the plugin against a simulated laptop, so they need neither Windows nor a Dell. Reports from real laptops go into [`tests/reports`](tests/reports) and are checked on every build. The [design notes](docs/superpowers/specs/2026-12-22-fan-scan-design.md) explain how the scan decides.

## Credits

- [FanControl](https://github.com/Rem0o/FanControl.Releases) by Rémi Mercier, and the original [FanControl.DellPlugin](https://github.com/Rem0o/FanControl.DellPlugin)
- The Linux [dell-smm-hwmon](https://docs.kernel.org/hwmon/dell-smm-hwmon.html) driver documentation, for the SMM command set, the WMI SMM interface and the models that need the `0x34A3` / `0x35A3` command pair

## License

MIT. See [LICENSE](LICENSE).
