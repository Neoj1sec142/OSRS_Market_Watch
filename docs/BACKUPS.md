

# BACKUPS

Backup DBs are located at:
```text
C:\Users\Neo\NuggetCapitalBackups\
```

## Operational backup evidence

MarketAPI records a verified backup after the existing Development-only working
backup completes its integrity and foreign-key checks and finalizes the copy.
The local health details endpoint shows the last verified UTC timestamp, its
age, and the latest attempt outcome. A later failure preserves the earlier
verified timestamp and exposes a sanitized error category and any SQLite codes.
Backup evidence persists in `backup-evidence.json` in the configured flight
recorder directory, independent of event rotation.

An unknown status means MarketAPI has no recorded verification. The service
does not scan for files or import historical manual backups as verified
evidence. A verified Development working copy does not establish that a recent
production backup, off-device copy, or restore drill exists. Mission 002 adds
no scheduling, replication, or pruning.

### Working-copy verification and publication

The Development endpoint uses SQLite's Online Backup API to write a unique
temporary file. It finalizes the copy as a standalone SQLite database, checks
integrity and foreign keys, reads the latest completed batch watermark from
the copy, and computes SHA-256 before publication. Verification and hashing
of the private copy run outside the source writer gate.

A published working copy consists of `working_*.db` and
`working_*.db.manifest.json`. The manifest records creation and verification
times, database basename, byte size, SHA-256, verification results, row
counts, and latest completed batch ID and UTC time when available. The
manifest is published first and the database rename is the publication point.
A manifest without its database is incomplete. Validate the pair and checksum
before relying on it. Earlier backups are never replaced or pruned.

### Follow-up for production backup scheduling

There is no production backup scheduler in this release. Implement an
operator-configured independent destination and capacity limits, use bounded
Online Backup API steps with cancellation and contention tests, verify each
copy before publishing a durable manifest, and record off-device receipts
only after independent checksum verification. Rehearse restoring to a
disposable path and verify the schema, watermark, representative data, and a
subsequent collection. Automated pruning and database replacement require
separate review.
