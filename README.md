# OSRS_Market_Watch

*This project is intended to be a market alert system for OSRS. The API is hosted on a server and pulls the GE market statisics every 5 minutes, gathering updates to prices. This data is later extracted into training datasets and will be fed into a linear regression ML model to predict market changes and alert when opportunities to flip arise.*

## Tech Stack: 
[Frontend] - Angular, Material
[API] - ASP.NET v10
[DB] - Sqlite3
[ML] - Python, Tensorflow, Numpy, Pandas, SK-Learn 

## MarketAPI operations

### Health endpoints

| Route | Result |
| --- | --- |
| `GET /api/health/live` | Process HTTP liveness. Returns 200 without accessing SQLite. |
| `GET /api/health` or `GET /api/health/ready` | Database readiness. A short, read-only query checks that the collection table is readable. Returns 200 when ready and 503 otherwise. |
| `GET /api/health/details` | Local operator view of database readiness, collector state, last verified collection and age, consecutive failures, last error category, and backup evidence. Returns 503 for an unavailable database or an unknown or unhealthy collector. Degraded and intentionally disabled collectors return 200 when the database is ready. |

The detailed endpoint is off by default. Set `OperationalHealth__EnableLocalDetails=true`
for direct loopback access and request it using a loopback IP or `localhost`.
Keep this route off reverse proxies. A same-host proxy can make a remote request
look local if it rewrites the host and drops forwarding headers.

At startup, collector freshness stays unknown until MarketAPI reads a committed
`Completed` batch or a new collection commits. A prior flight-recorder event is
diagnostic evidence. The collector considers one or two consecutive failures
degraded and three unhealthy. Freshness defaults to degraded after two
collection intervals and unhealthy after four, or 10 and 20 minutes on the
default schedule. Override these thresholds with
`MarketCollector__DegradedAfterMinutes` and `MarketCollector__UnhealthyAfterMinutes`.

### Flight recorder

MarketAPI writes newline-delimited JSON independently of SQLite. The default
directory is `logs/flight-recorder/` relative to the application content root.
The active segment is `events.0.ndjson`. Larger segment numbers are older.
The directory holds four 256 KiB segments by default, a writer lock, and a small
backup-evidence file. Use a writable local directory dedicated to one logical
collector and keep it across restarts.

| Environment variable | Default |
| --- | --- |
| `FlightRecorder__Enabled` | `true` |
| `FlightRecorder__Directory` | `logs/flight-recorder` |
| `FlightRecorder__MaxFileBytes` | `262144`, clamped to 2 KiB–4 MiB |
| `FlightRecorder__FileCount` | `4`, clamped to 2–12 |

Each event includes a UTC timestamp, a stable event name, and the application
instance ID, process ID, startup time, and available build version. Collection
events carry an attempt ID, operation, available batch ID, completion time,
duration, counts, and last verified success. Failed operations carry a category,
exception type, and original SQLite primary and extended codes when available.
The recorder omits exception messages, SQL, connection strings, backup paths,
and market payloads.

On macOS or Linux, use `tail -n 40 logs/flight-recorder/events.0.ndjson`. On
Windows, use `Get-Content logs/flight-recorder/events.0.ndjson -Tail 40`.
When parsing entire segments, read larger segment numbers first and skip any
malformed line. A hard kill can leave a truncated final line.

On restart, `PreviousInstance` reports the latest retained evidence for the
previous process. `Graceful` reflects a recorded shutdown, `FailureRecorded`
reflects a persisted terminal failure, `NoGracefulShutdownRecorded` means no
shutdown marker was found, and `EvidenceIncomplete` means the retained tail
could not be read completely. A missing marker does not establish a power loss.
Ordinary events use a bounded background queue. The next surviving event can
report dropped events. Terminal events get a bounded best-effort durable write.
Disk failure, process termination, log rotation, and startup failures before
the host is built can leave gaps.

For `SqliteCorruption`, preserve the event, instance ID, operation, and SQLite
codes for operator investigation. Busy/locked, I/O, storage-full, constraint,
and other SQLite failures are classified separately. The recorder also
distinguishes external HTTP timeouts and unavailability, cancellation, and
unexpected errors. It performs no database repair or cleanup.

See [backup evidence](docs/BACKUPS.md) for how to interpret the backup fields.

### SQLite storage and maintenance

The loopback details view includes main-file and WAL sizes, logical page and
freelist counts, free-page percentage, page size, auto-vacuum mode, estimated
internal free bytes, and the last maintenance outcome. File sizes are sampled
separately from SQLite page metrics. The view runs no checkpoint or integrity
scan. The last outcome can be recovered from retained flight-recorder segments
after restart.

New databases use incremental auto-vacuum before schema creation. Existing
databases retain the mode in the file. To convert a NONE database, first verify
a separate backup and rehearse on a disposable copy. A separately authorized,
quiesced procedure must allow enough disk for a full rebuild, set the desired
auto-vacuum mode, run a full VACUUM on the designated copy, and verify the result
before a separate cutover. Startup does not convert existing schemas.

| Environment variable | Default |
| --- | --- |
| `SqliteMaintenance__EnablePassiveCheckpoint` | `false` |
| `SqliteMaintenance__EnableIncrementalVacuum` | `false` |
| `SqliteMaintenance__IntervalMinutes` | `60`, clamped to 5–1,440 |
| `SqliteMaintenance__MaxVacuumPages` | `64`, clamped to 1–256 |
| `SqliteMaintenance__MinFreePages` | `128` |
| `SqliteMaintenance__MaxWalBytes` | `8388608`, clamped to 64 KiB–64 MiB |
| `SqliteMaintenance__MinAvailableDiskBytes` | `536870912`, minimum 16 MiB |

An enabled worker waits one interval before its first attempt. It skips a busy
application writer, active collection, an unhealthy collector, insufficient
disk space, or an oversized WAL. A process that observes corruption skips
later writable maintenance. The worker checks schema readability. That check
does not certify database integrity. Ordinary SQLite autocheckpoint remains in
effect.

A PASSIVE checkpoint copies eligible WAL frames to the main file. An active
reader can prevent full progress even when the busy flag is zero. Incomplete
progress defers incremental vacuum. A complete checkpoint does not establish
that every reader has closed or that SQLite can immediately reuse the WAL.
There is no scheduled RESTART or TRUNCATE checkpoint. Incremental vacuum only
reclaims pages already free in an INCREMENTAL database. A later checkpoint may
be needed before the physical main file shrinks. NONE databases can reuse
free pages internally. These operations do not stop growth from retaining new
market history. [SQLite WAL documentation](https://www.sqlite.org/wal.html) ·
[SQLite auto-vacuum modes](https://www.sqlite.org/pragma.html#pragma_auto_vacuum)

### macOS ARM64 stability release candidate

From the repository root with .NET SDK 10.0.400, build into a fresh local
output directory. This candidate uses pinned EF Core 10.0.15 packages and
the .NET 10.0.11 runtime.

```text
dotnet publish MarketAPI/MarketAPI.csproj -c Release -r osx-arm64 --self-contained true -p:RuntimeFrameworkVersion=10.0.11 -p:Version=1.0.0-mission003.rc1 -p:IncludeSourceRevisionInInformationalVersion=false -p:PublishSingleFile=false -o test-artifacts/mission003/osx-arm64 --nologo
```

Keep the output together. It contains the `MarketAPI` macOS app host,
`MarketAPI.dll`, dependency and runtime manifests, managed assemblies, and
native libraries including `libe_sqlite3.dylib`. Preserve executable permissions
when preparing the set on macOS. Keep the database, service configuration,
stdout and stderr logs, and writable recorder directory separate from the
replaceable release files. Deployments with a relative database path must
preserve the working directory or use their existing absolute override.
Missions 001–003 add no schema migration. Startup still applies existing
migrations if any are missing.

Before an authorized cutover, run the Release regression suite and use a
disposable copy on macOS ARM64 to verify migration history, startup, readiness,
a successful collection, and diagnostic output. Keep Production settings,
destructive retention disabled, and scheduled maintenance off for initial
rollout. Leave detailed health off unless direct loopback access has been
verified. Require a current independently stored and verified production
backup plus a restore rehearsal. Preserve the previous executable and its
companion files as a complete versioned release set.

For an authorized rollback after a startup, readiness, or collection regression,
restore the prior release set and its configuration under operator control.
Keep the existing database and sidecars together and retain the recorder
evidence. Verify readiness and collection after rollback. A database restore
is a separate incident operation and must account for observations written
after the backup watermark.

