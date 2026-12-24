# What can go wrong on a Dell: design

**Status:** works in simulation, on .NET 10 and on .NET 4.8, and in a first trial on a Latitude 5540. What has not been seen on
real hardware is listed at the end.

## Why

So far the plugin has run on two laptops. Before it goes to everybody, it should survive what other Dells are known to
do. This list comes from the Linux driver and its documentation, from the issues of other Dell fan tools, and from
Microsoft's documentation on sleep.

| What happens | Seen in | What the plugin does |
|---|---|---|
| FanControl comes in two editions, and the .NET 4.8 one can't load a .NET 10 plugin | [FanControl releases](https://github.com/Rem0o/FanControl.Releases/releases) | One DLL for both (`netstandard2.0`, and a reference to the old `System.Management` 4.0.0.0) |
| Asking about the fans stops the whole laptop for up to half a second | [Linux driver](https://docs.kernel.org/hwmon/dell-smm-hwmon.html) | Asks less in general. Measures how long a call takes, and on a slow BIOS asks only every few seconds, does not scan and does not argue with it |
| Constant asking costs battery | [DellFanManagement 20](https://github.com/AaronKelley/DellFanManagement/issues/20) | Cool sensors take turns, stages are only read now and then |
| Nothing is found right after Windows starts | [DellPlugin 33](https://github.com/Rem0o/FanControl.DellPlugin/issues/33) | Tries for longer to connect, above all where it worked before. Later, a broken connection is replaced |
| Fans are off after waking up | [DellFanManagement 17](https://github.com/AaronKelley/DellFanManagement/issues/17) | Gives the fans back before sleep, and takes them again once the updates come regularly |
| The BIOS takes its fans back after a few seconds | [DellFanManagement 21](https://github.com/AaronKelley/DellFanManagement/issues/21) | Repeats the setting before that happens. If nothing helps, leaves them alone for a while and says so |
| The fans stay as they were when the program ends | [DellFanManagement 8](https://github.com/AaronKelley/DellFanManagement/issues/8) | The guard, see below |
| A fan reports a nonsense speed or doesn't react | [DellFanManagement 6](https://github.com/AaronKelley/DellFanManagement/issues/6) | Impossible speeds are ignored. A fan that never turns doesn't count, one that stops turning is reported |
| More than two fans, with gaps in the numbers | [DellPlugin 11](https://github.com/Rem0o/FanControl.DellPlugin/issues/11), [27](https://github.com/Rem0o/FanControl.DellPlugin/issues/27) | Looks for up to eight fans |
| The BIOS can run its fans faster than any stage | [DellPlugin 20](https://github.com/Rem0o/FanControl.DellPlugin/issues/20) | If full speed is not enough, the BIOS gets the fans for as long as it does better |
| A temperature that reacts late or is stuck | [DellPlugin 25](https://github.com/Rem0o/FanControl.DellPlugin/issues/25) | Noticed by comparing it with the processor's power. The autopilots then ask for full speed |
| Brightness keys don't work | [DellFanManagement 5](https://github.com/AaronKelley/DellFanManagement/issues/5), [FanControl 2153](https://github.com/Rem0o/FanControl.Releases/issues/2153) | Nothing helps, so the README says so |

## Three rules

Everything above comes down to these, and the tests check them directly:

1. **Heat finds air.** While something is hot and the plugin has the fans, no working fan stands still.
2. **Somebody always looks after the fans.** If it isn't the plugin, it is the BIOS: during sleep, after a crash, in a
   freeze, after closing, and when nobody asks for anything.
3. **No tug of war.** What doesn't work is tried less and less often, and then left alone. The user hears about it once.

When in doubt, the BIOS gets its fans. It keeps the laptop cool without this plugin too.

## The guard

Nothing inside FanControl can act when FanControl is gone. `DellWmi.Guard.exe` is a separate program of 14 KB with the
same BIOS code as the plugin. The plugin tells it once a second whether the fans are taken. If the connection ends, it
acts at once. If it stays silent for a minute, FanControl is frozen, and it acts too. With Windows' interface down it
tries for up to 15 minutes. It never takes fans, it only gives them back.

After a sleep it assumes the worst, as some BIOSes wake up without knowing that the fans are theirs.

## Who took the fans?

Some BIOSes report the old stage although they have taken a fan back. So the speed counts as well, if it is known what it
should be: from the scan, or else from the BIOS's list. A fan has 60 seconds to get closer to its speed, 20 if it stands
still. If only one of the two signs is wrong and nothing changes that, it is simply how this fan is by now, and it is
accepted.

One case can't be noticed: a BIOS that hides it and happens to run nearly the same speed, or whose speeds are nonsense.
It then does its usual job, only not what the curve says.

## How it is tested

`TroubleFleetTests` makes up 2,000 laptops, each with its own mix of 17 bad habits: slow, forgetful, stubborn or lying
BIOSes, dead and worn fans, broken sensors. On each one, things go wrong at random for about 50 minutes: curves change,
parts overheat, Windows' interface disappears, the laptop falls asleep with or without notice, FanControl crashes,
freezes or restarts. After every step the three rules are checked.

This found mistakes that nobody would have thought of, nearly all of them in the few seconds around waking up. To try
other laptops, set `OTHER_LAPTOPS` to any number. To see one second by second, set `REPLAY_LAPTOP` to the number from the
error message (less `OTHER_LAPTOPS`).

## On real hardware

On the Latitude 5540, FanControl was ended by force with the fan at full speed. The guard was done within a second, and
the BIOS slowed the fan from 3,990 to 1,970 RPM. In a real sleep of 23 minutes (Modern Standby), the BIOS had its fan
5.5 seconds after the sleep began, just as Windows stopped the programs. The curve had it back 6 seconds after waking up.

Not seen yet:

- the plugin inside FanControl's .NET 4.8 edition
- any of the bad habits above, as neither known laptop has them
