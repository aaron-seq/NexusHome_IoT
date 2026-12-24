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

It is off until the owner sets `EnergyRetention__RawReadingDays`, and then only reports until `EnergyRetention__DryRun` is `false`, so that there is a moment to make a backup. One device and day is one transaction. It takes the same lock on the device as a new reading, compares the energy and cost in the database before and after, and commits only if they are equal. A pause after each lets waiting requests through, because SQLite has one writer at a time.

## Alternatives
- **A table of hourly totals**: every report would have to add up two tables, and a repeated or late interval would need a record of what each total contains, or a date before which nothing is accepted.
- **Daily totals**: they lose the peak hour and the cost of a part of a day, for 24 times fewer rows than hourly ones.
- **A time-series database**: a second database to run and back up.

## Consequences
- Totals for periods between full UTC hours stay the same. In another period a combined interval counts at its start, as every interval does.
- The shape of the use within an hour is gone. `PeakPowerConsumptionWatts` of the analyzer, which no endpoint returns, becomes the highest average of a combined interval instead of a single one.
- SQL Server adds decimals exactly. SQLite stores floating-point numbers, so its totals can differ after the ninth digit.
- Intervals across an hour stay as they are, at most one an hour. So does every interval of a device that leaves gaps between all of them. Combining those needs a column for the measured time, and would refuse late intervals.
- Reports that run during a pass see each day either before or after. On SQL Server that needs `READ_COMMITTED_SNAPSHOT`, which EF Core turns on when it creates the database.
