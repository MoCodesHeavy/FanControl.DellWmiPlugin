# Autopilot: design

## Goal

The slowest fan speed that keeps the processor below a target, on any laptop, without the user tuning anything and without a driver.

## What it measures

Once a second: BIOS CPU temperature, fan speed as a share of the fastest, and processor package power from Windows' `\Energy Meter(*)\Power` counter (the `_PKG` instances, in milliwatts).

## Heat model (`HeatModel`)

Two parts, added up by the sensor:

- **Heatsink:** `C dS/dt = P - (g0 + g1 * air^n) * (S - room)`. Takes minutes. Only this part feels the fans.
- **Chip:** goes to `R * P` within about 20 seconds, whatever the fans do.

That is seven numbers: C, g0, g1, n, room, R and the chip's delay. Two recordings of a Latitude 5540 (`tests/recordings`) fit this with a typical error of about 0.6 °C. One part alone fits a single recording but not both, because it can't explain why more air helps so little at first and so much later.

Every two minutes it fits all seven to what it just saw, by Levenberg-Marquardt. Each number is pulled towards its old value as strongly as the model is sure about it, so an idle hour doesn't make it forget what it learned under load. Doubt grows slowly with time and once at every start, so it can follow a dusty or a cleaned fan.

It checks itself: every five seconds it starts a forecast, lets it run for 30 seconds with the power and air that really came, and compares. Forecasts are used only while they are off by 2.5 °C or less on average.

## Choosing a speed (`Autopilot`)

- **Faster** at once, if the temperature would exceed the target within 45 seconds.
- **Slower** in small steps, if a slower speed is enough for 150 seconds with 3 °C to spare, and not within 20 seconds of a raise.
- **Bursts:** fans can't help the chip in a burst. They can only keep the heatsink cool enough for the next one. So it also asks what the strongest burst of the last hours would do for 15 seconds, and allows that 12 °C over the target.
- **Trim:** if it stays over the target although the forecast says it shouldn't, it aims lower, by up to 10 °C.
- **Ultra** is the exception to most of this. It aims for 50 °C, never lets the fan stop, takes every burst for lasting work (power over 5 seconds instead of 15) and waits a minute after a raise before it slows down. In the made-up laptops it stays within 4 °C of a fan that always runs at full speed.
- **Without a forecast:** a ramp from 18 °C below the target to 4 °C above, with a longer rest before slowing down.
- **Full speed** at 10 °C over the target, at 90 °C, or without a temperature.

The four autopilots are offered as temperature sensors whose value is the wanted percentage. That way they are used only by those who choose them, and FanControl stays in charge. The value is never 0, because 0 usually means "no reading". FanControl shows it as °C, which looked like a broken thermometer to the first user, so the names end in "(fan %)".

A real fan takes its time to stop: the Latitude's needs 36 seconds from full speed and lingers at 1,980 RPM on the way. The check for a BIOS that took the fans back allows a minute for that.

## Cooling check (`CoolingHealth`)

Degrees per watt of the heatsink at full air, one value a day, noted only while the model is sure of it to 25%. The median of the last five days is compared with the best week so far. At 35% worse the user is told once, and again only after it was below 15% in between.

## Tried and dropped

- **One heat store with a grid of guesses for the room temperature:** off by twice as much on the recordings.
- **Cooling in proportion to fan speed:** good forecasts, but its degrees per watt depended on which speeds were in use, so dust went unnoticed.
- **Comparing with the first week:** the first days are still spent learning.

## First run on a real laptop

Latitude 5540, ten minutes, two minutes of the same 24 W for each mode (`tests/recordings/latitude-5540-autopilot.csv`):

| | Balanced | Ultra |
|---|---|---|
| Near full speed after | 65 s | 19 s |
| Average while working | 65.7 °C | 63.5 °C |
| At the end | 70.6 °C | 69.2 °C |
| Afterwards | slows down over a minute and a half, then stops | full speed for at least another minute |

Ultra started 2 °C cooler, because its fan never stops. In the end both run at full speed, so the lasting difference is small: the fan sets the limit, not the mode.

The model learned from scratch during the run and was off by 0.8 °C at 30 seconds ahead. The simulated Latitude used in the tests, fitted to the two older recordings, is typically off by 1.6 °C on this one.

FanControl accepts a Linear curve from 0 to 100 °C with a hysteresis of 0, and the fan follows it.

## What simulation can't show

How it sounds, whether the power counter exists on other models, and how it does over months. The simulated heat was fitted to one laptop. The made-up ones vary its numbers, not its nature.

### Ultra, five hours later

Seen in FanControl's window and at the fan, with 20 seconds of work at about 25 W in between:

- At rest at 8 W: processor at 40 °C, Ultra at 60%, fan at about 2,360 RPM. Quiet, Balanced and Cool all wanted the fan off.
- After the work it left full speed within about 35 seconds and was below 3,000 RPM after about 85 seconds.
- The BIOS's processor sensor follows short bursts slowly: it read 47 °C while the processor package read 69 °C, and 53 against 66 °C during the work. A few seconds later both agreed again within a few degrees. The autopilot steers by the slow one.
- Memory was at 34 to 38 °C. The autopilot does not look at it.
