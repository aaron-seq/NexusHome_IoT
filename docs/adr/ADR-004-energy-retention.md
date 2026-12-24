# ADR-004: Combining Old Energy Readings into Hourly Ones

## Status
Accepted

## Date
2026-12-24

## Context
Every measured interval is a row that stays forever. A meter that reports each minute adds 525,600 rows a year, which slows down reports over long periods and makes backups larger ([#50](https://github.com/aaron-seq/NexusHome_IoT/issues/50)). Deleting measurements cannot be undone, and a device may send an old interval again at any time.

## Decision
[EnergyRetentionService](../../Infrastructure/Services/EnergyRetentionService.cs) makes one interval out of those of a device that follow each other without a gap inside one UTC hour, and deletes the ones it added to it. The result is an ordinary measured interval in the same table. Nothing needs to know that it was combined:

- Reports, cost and the forecast read it like any other. No intervals are left out or counted in two places.
- It covers the same time as before, so [TelemetryWriter](../../Infrastructure/Services/TelemetryWriter.cs) refuses a repeated interval as an overlap and accepts a late one for a gap. The next pass adds that one too.
- An interrupted pass leaves nothing to repair, and a changed setting nothing to convert.

Legacy readings have no measured time. Those of one device and hour are added up apart from the measured ones and stay legacy.

It is off until the owner sets `EnergyRetention__RawReadingDays`, and then only reports until `EnergyRetention__DryRun` is `false`, so that there is a moment to make a backup. One device and day is one transaction, or one hour if that day has more than 5,000 readings to combine. It takes the same lock on the device as a new reading, compares the energy in the database before and after, and commits only if they are equal. A pause after each lets waiting requests through, because SQLite has one writer at a time.

## Alternatives
- **A table of hourly totals**: every report would have to add up two tables, and a repeated or late interval would need a record of what each total contains, or a date before which nothing is accepted.
- **Daily totals**: they lose the peak hour and the cost of a part of a day, for 24 times fewer rows than hourly ones.
- **A time-series database**: a second database to run and back up.

## Measurements
Ten meters, one reading a minute for 30 days, on a GitHub runner. The [test](../../Tests/Integration/EnergyRetentionTests.cs) stops the API in the middle, starts it again, and sends intervals and reads reports until the pass is done; it has used three days since, to save time. They show what combining does to this history, not how much the application can hold.

| | SQLite | SQL Server |
| --- | --- | --- |
| Readings | 432,000 to 7,200 | 432,000 to 7,200 |
| Pass after the restart, for the remaining 98%, with 200 ms pause for each device and day | 81 s | 91 s |
| Longest transaction meanwhile | 136 ms | 335 ms |
| Slowest interval sent meanwhile | 187 ms | 177 ms |
| Slowest one-day cost report meanwhile | 55 ms | 39 ms |
| Consumption and cost report over the month | 2,126 to 47 ms | 408 to 63 ms |
| Space used by the readings, after `VACUUM` or a rebuild | 98 to 2 MB | 112 to 2 MB |
| Backup right after that | 93 to 2 MB | 119 to 123 MB |

With a pause of 100 ms an interval once waited 3 s on SQLite: it looked again every 150 ms, each time while the next day was being combined. We did not find out when a SQL Server backup gets smaller.

How long a transaction takes depends on how often the device reports. A reading each second makes 86,400 a day:

| One day of one device, a reading each second | SQLite | SQL Server |
| --- | --- | --- |
| In one transaction | 2,662 ms, 31 µs a reading | 3,875 ms, 45 µs a reading |
| In 24, as it is now: the longest | 253 ms | 306 ms |

A request that writes to SQLite gives up after 30 s. One transaction for the day would come close to that on a computer ten times slower than the runner; an hour stays under 3 s there. A device that reports more often than each second still gets a whole hour in one transaction.

## Consequences
- Totals for periods between full UTC hours stay the same. In another period a combined interval counts at its start, as every interval does.
- The shape of the use within an hour is gone.
- Within an hour, reports measure time in whole seconds. If intervals start at fractions of a second, the measured time of an hour can change by less than one second.
- SQL Server adds decimals exactly. SQLite stores floating-point numbers, so its totals can differ after the ninth digit.
- Intervals across an hour stay as they are, at most one an hour. So does every interval of a device that leaves gaps between all of them. Combining those needs a column for the measured time, and would refuse late intervals. Until then each pass looks at every old day of such a device again, with a pause after each: 73 s for each year of one device.
- A backup that the API opens while the setting is on is combined as well. [SETUP.md](../../SETUP.md#keeping-the-history-small) says how to go back.
- Reports that run during a pass see each day either before or after. On SQL Server that needs `READ_COMMITTED_SNAPSHOT`, which EF Core turns on when it creates the database.
