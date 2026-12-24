# Smooth speeds: design

**Status:** works in simulation and, in a first short trial, on one real laptop. Off by default until more is known.

## Why

Most Dell laptops have two or three fan stages, often more than 1500 RPM apart. Holding a speed in between depends on
the BIOS leaving a fan alone, and the only laptop scanned so far (Latitude 5540) does not do that.

The [fan scan design](2026-12-22-fan-scan-design.md) ruled out switching quickly between two stages, as audible and
hard on the BIOS. That assumed fans that change speed within a second. The recorded scan of the Latitude shows
something else: its fan reacts about two seconds late and then moves by only 60 to 150 RPM a second. A fan that slow
averages out a switch every few seconds by itself.

## How

`SpeedGlide` runs once a second, like everything else. It knows the two stages and how the fan moves: how late it
reacts, how fast it goes up, how fast it comes down. From the stages sent during the last few seconds it works out
where the fan is heading. If that is above the wanted speed it sends the slower stage, if below, the faster one.
A slow correction takes care of what the measured motion gets wrong.

- At most 40 switches a minute. Two short ones never follow each other.
- Some BIOSes measure less often than they are asked. Real readings jitter, so an identical one is taken for an old
  one, and the prediction starts from when it was new.
- If the fan speed can't be read for five seconds, the faster stage is sent.
- If the fan stops following, control is taken again. After three times without success the faster stage is used for
  ten minutes.

Near the two stages themselves there is no gliding: the outer tenth of the gap on each side belongs to the stage.

## The scan decides

With `DellWmi.smooth.txt` present, the scan tests each gap of at least 800 RPM and 1.3x. It swings the fan through the
middle in both directions to learn how it moves. Then it keeps the fan at two speeds for 30 seconds each: the middle,
and close to the slower stage, where the faster one pulls hardest. Both have to pass:

| Rule | Limit |
|---|---|
| Average | within 5% of the wanted speed |
| Highest minus lowest | at most 15% of it |
| How fast the fan moves | at most 10% of it per second |

A gap that fails keeps its stages. If no gap passes, the scan looks for a held speed as before. Without the file
nothing changes, neither the scan nor what it saves.

## What the simulation shows

The simulated Latitude was fitted to the recorded scan and stays within 35 RPM of it on average, 94 at worst.

`FleetTests` makes up 400 laptops, each with its own number of fans and stages, fan speeds, delays and BIOS habits.
It scans each one and checks that every speed offered is really reached, that heat always wins, and that the BIOS gets
its fans back. Results of one run over 4000 laptops that were not used for tuning:

- 3487 had a gap wide enough, and 2461 of those got smooth speeds
- 6687 speeds tried, 11 of them uneven (more than 25% between highest and lowest)
- no fan short of its top speed at 95 °C, none kept from the BIOS

Made-up laptops show that the logic holds up. They do not show how common any of these fans are.

## The first real laptop

Latitude 5540, BIOS 1.33.0, 2026-12-23. The scan took three minutes ([report](../../../tests/reports/latitude-5540-1.33.0-smooth.txt)):

| Wanted | Average | Lowest to highest |
|---|---|---|
| 3182 | 3196 | 3041 to 3372 (10%) |
| 2706 | 2657 | 2631 to 2691 (2%) |

With the processor kept at about 55 °C for two and a half minutes, the fan then followed its curve between 2800 and
3980 RPM without losing it once. In the middle of the gap it is less even than the simulated fan, which stayed within
200 RPM.

On this laptop the stage that the BIOS reports follows the measured speed (2 above roughly 3200 RPM, 1 below) and not
the stage that was sent. So the reported stage says nothing about a gliding fan, and is not used for one.

## Not known yet

- What it sounds like. A steady change of 200 to 330 RPM may be noticeable in a quiet room.
- Whether every fan controller puts up with a stage command every few seconds for hours.

Reports from real laptops have to answer both before this can be on by default.
