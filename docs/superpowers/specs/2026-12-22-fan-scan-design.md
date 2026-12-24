# Fan scan: design

## Why

Dell laptops differ in how many fan stages they have and what each stage does. The BIOS lists an RPM per
stage, but on some models the figure for stage 3 is a placeholder and the stage really means "hand this fan
back to the BIOS". v1.0 therefore assumed three stages (off / low / high) on every laptop. Issue 1 shows the
cost: a model that lists a 6600 RPM stage we never use, and a jump from 2500 to 4900 RPM with nothing between.

The plugin should find out for itself, on any Dell laptop, and leave a report good enough to settle future issues.

## Goals

- Measure every stage the BIOS lists, once per laptop and BIOS version, with no action from the user.
- Use only what was measured: curves, percentages and the 95 °C override follow the scan.
- Find out whether a speed between two stages can be held. If, and only if, that worked on this laptop, offer it.
- Produce a report the user can read and share, and that a maintainer can turn into a regression test.
- Never make a laptop worse. Until a scan succeeds, behave as v1.0 does.

## Non-goals

- Writing SMBIOS tokens. There is no known way back to automatic control.
- Guessing undocumented SMM commands. The second command pair (34A3/35A3) is used only on models where the
  Linux driver lists it.
- Toggling quickly between two stages to fake a speed. It is audible and hammers the BIOS. (Reconsidered since:
  real fans are slow enough for gentle switching. See [smooth speeds](2026-12-23-smooth-speeds-design.md).)

## The scan

It is a state machine advanced by FanControl's own once-a-second update, so there is no extra thread.

1. **Wait** at least 15 s after start, until the CPU has been at or below 70 °C for 10 s.
2. **Listen** to the fans under BIOS control.
3. **Hold the BIOS's own speed** if it lies between stages: switch BIOS control off without choosing a stage.
4. **Run each stage** 1..N until the speed settles. Real fans creep up on their final speed for up to 40 seconds,
   so averages a few seconds apart have to agree, not just neighbouring readings. N is the last stage whose
   listed RPM is higher than the one before it. Without a list, only stages 1 and 2 are run, which v1.0 already used.
5. **Hold a speed in the widest gap** between two real levels (at least 800 RPM and 1.3x apart): drive the fan
   towards the middle with a real stage, then switch BIOS control on and off again so no stage is commanded.
   If that fails, try once more with the BIOS in control for a second in between. A fan that lands on the BIOS's own
   speed instead of the one aimed for does not count, because the BIOS may still be steering. The exception: if the
   first try fell back to a stage, taking control does stop the BIOS, so the speed that stays is really held.
6. **Hand back** to the BIOS, save, plan, report.

### Verdicts

| Verdict | Rule |
|---|---|
| level | clearly faster (8%) than the last level; from stage 3 up, also within 12% of the listed RPM, either as it is or corrected for how far off the list was one level below |
| same as lower stage | within 8% of the last level |
| hands back to BIOS | anything else |
| no spin | below 200 RPM |

The raw measurements are saved and the verdicts are worked out on load, so better rules in a later version
apply without a new scan.

### Safety

- Any sensor reaching 85 °C, a lost CPU reading, or a pause over 10 s (sleep) stops the scan and restores BIOS
  control. It tries again after 10 minutes, three times per run of FanControl.
- If the CPU is above 70 °C when a stage from 3 up settles, the scan stops and tries again later. A busy BIOS could
  be running the fan at just the listed speed.
- A command that is refused is sent up to three times, so one hiccup does not end up in the saved result.
- A marker file records each step before it is taken. If it is still there at the next start, the last scan
  took FanControl or the laptop down with it: BIOS control is restored and the scan does not run again by itself.
- Saved values are range-checked. Files live next to the plugin, where only administrators can write.

## Control

- Levels are sorted by measured RPM. A curve percentage picks the nearest level as a share of the top level.
- The BIOS switch covers all fans at once, so a fan without a control follows the fastest controlled one,
  but never below its lowest stage: only its own control can switch it off.
- A held level is watched by RPM. If it drifts out of its gap for 10 s it is caught again. After three failures
  the next faster stage is used until FanControl restarts. A hold that lasted ten minutes clears earlier failures.
- If the BIOS doesn't take its fans back, the plugin keeps trying at every update. After 10 s it runs them at full
  speed and tells the user. The scan's marker file stays until the BIOS or a curve is in charge again.
- Emergency: at 95 °C every fan goes to its top level until the CPU is back to 90 °C.

## Approaches considered

- **Trust the BIOS list at every start.** Silent, but cannot tell a placeholder from a real stage.
- **Learn passively** from normal use. Silent, but never learns about stages it does not already use.
- **Run the fans once and measure** (chosen). Audible for a few minutes, and the only one that answers the question.

## Testing

`tests/` holds a simulated laptop with a configurable BIOS. Every firmware behaviour we know of has a scenario.
Reports from real laptops go into `tests/reports/` and are checked on every build.
