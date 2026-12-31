# Backup and restore

**Before a restore, `db migrate` or `db renormalize` on the live database, quit Claude Desktop and Claude Code** (or
accept that their tracker tools return errors until the database is back). The MCP program they run
(docs/mcp.md) writes to the database on every tool call, like the web app; stop the JobRadar Web task too.

## Export

```
jobradar backup export --to <folder> --name <name>
```

Writes `<folder>/<name>/manifest.json` plus one `<Table>.json` per backed-up table.
Export refuses if `<name>/manifest.json` already exists. Files are deterministic
(rows ordered by key, enums as strings, compact JSON, UTF-8 without BOM, invariant
culture, UTC times, `DateTimeOffset` values with their offset), so two exports of identical data have
byte-identical table files. Each table is streamed to its file and hashed on the way, never held whole
in memory; if the export fails part-way, its table files are deleted.

**Keep the backup folder private.** The files are plain text and hold your whole application history, including attached
resumes and contacts.

Backed up: `Profiles`, `Decisions`, `Jobs`, `Screenings`, `PrefilterAudits`, `EvalSpend`, `WorkdayDetails`, `Runs`,
`GuardBaselines`, `PostingCopies`, `JobActions`, `Applications`, `ApplicationAnswers`, `ApplicationNotes`,
`ApplicationFiles`, `ApplicationContacts`, `InterviewRounds`, `InterviewRoundContacts`, `PrepDocuments`, `ChangeLog`. Removed
(soft-deleted) rows are backed up and restored with their `DeletedAt`, so a restore can still bring them back. `PostingCopies` (a posting as it read when marked or applied to; the job may be gone later),
`JobActions` (Interested and Pass marks), and the application details (answers, dated notes, attached resumes and
other files, contacts, interview rounds and the prep document) are the user's own work and cannot be rebuilt. The web login (ASP.NET Core Identity) lives in its own
context and is never part of the backup. `Screenings` holds every paid model answer, `PrefilterAudits` which jobs the prefilter
audit drew (their answers are paid `Screenings` rows) and `EvalSpend` what eval calls without a `Screenings` row cost
(the spend budget counts it). `Jobs` carries
every column except `DescriptionMd5`, which is restored as null so the next ingest run refetches the
descriptions. `WorkdayDetails` (the cached Workday detail lookups, restored after `Jobs`) is backed up although it
could in principle be fetched again: rebuilding it takes hours of polite fetching, and a `gone` row (two 404s days
apart) cannot be rebuilt at all. Not backed up (recomputable or run-scoped): `JobDescriptions`, `Verdicts`,
`VerdictChanges`, `TenantCounts`, `IngestStatus`, `ListingChecks` (still-listed checks, trusted for 20 hours and
rebuilt by the next run), `PostingFormats`
(formatted Rippling postings, fetched again by the next check) and the `IngestStage*` staging tables.

The manifest records `SchemaMigration` (the latest applied migration), `AppVersion` (the
informational version of the code that wrote it, including the git sha), and each table's
row count and SHA-256. Restore only prints `AppVersion`; it does not check it.

The SHA-256 detects accidental corruption of a table file. It does not detect a deliberate edit:
someone who changes a table file can recompute its hash in the manifest, and restore will accept it.

Export reads every table in one serializable transaction, and refuses unless the database's latest
applied migration is the latest migration in the running build (an older build would silently
drop columns it does not know). The root folder may end in a separator (`--to D:\backups\`).

## Restore

```
jobradar backup restore --from <folder> --name <name>
```

Quit Claude Desktop and Claude Code first (see the top of this page). Restore checks, in order, and changes nothing
if any check fails:

1. The manifest has `CreatedAtUtc`, `SchemaMigration` and `Tables`, with exactly one entry per table.
2. Every file's SHA-256 and row count match the manifest, no file has a field this code does not
   know or a `null` row, and enums are names (an integer such as `"Status":7` is rejected).
3. The target database's latest applied migration equals the manifest `SchemaMigration`, and is the
   latest migration in the running build.
4. Every backed-up table in the target is empty.

Then all rows are written on one connection in one transaction, in batches of 5,000 rows (identity values
are preserved), so a failure rolls everything back. `ApplicationFiles` carries file contents, so its batches are
also bounded at 50 MB: a batch is written before the next file would pass that bound (a single larger file goes
alone). Each file is hashed again while it is imported; a
file changed after the checks rolls the restore back.

Restore writes the stored normalized names (`CompanyNorm`, `TitleNorm`) exactly as the backup has
them. **After restoring a backup taken by an older build, run `db renormalize`** (see below): a build
that changed `Normalize` reads those names as out of date. When any restored row is out of date,
`backup restore` still exits 0 but prints a notice with the row counts, and `import decisions` and
`import tracker` refuse until `db renormalize` has run.

### What a restore does not bring back

Backups carry Jobs without descriptions or signatures, and no Verdicts, VerdictChanges or TenantCounts (they are
recomputed). After a restore, the next run on a **new** snapshot refetches descriptions and rebuilds the verdicts. An
on-demand `run` before that (on the snapshot already processed) re-runs only the prefilter on stored data: it gives
verdicts without descriptions (flagged `cannot tell: no description yet`), and jobs that `ingest_filter` had removed
are evaluated again on their stored rows until the next snapshot reads their source.

## Restoring an older backup after later migrations

A backup can only be restored by the code that wrote it: restore needs the exact schema in the
manifest, and the table files must match that code's entity classes (unknown fields fail restore).
So restore with the old code into a NEW empty database, then let the current code migrate it forward.
A newer build checks the manifest's `SchemaMigration` before anything else and, when it differs from
its own latest migration, exits 1 with "Schema mismatch" and these steps.

1. Read `SchemaMigration` and `AppVersion` from `<folder>/<name>/manifest.json`. `AppVersion` is
   the version that wrote the backup, ending in `+<git sha>`. `backup restore` prints it too.
2. Check out that commit in a separate worktree, for example
   `git worktree add ../job-radar-restore <git sha>`, and run the next two steps from there.
3. Create a NEW empty database (never reuse the live one), then migrate it only as far as the backup:
   `jobradar db migrate --to <SchemaMigration> --connection "<new database>"`
4. `jobradar backup restore --from <folder> --name <name> --connection "<new database>"`
5. Switch back to the current code and apply the later migrations:
   `jobradar db migrate --connection "<new database>"`
6. Run `jobradar db renormalize --connection "<new database>"` (dry run first), so the restored
   normalized names match the current code.
7. Check the data, then point the configuration at the new database.

`db migrate --to` refuses to go below the latest applied migration while any backed-up table has
data, so it cannot be used to downgrade a database that is in use.

Backups written before `AppVersion` existed have no such field. For those, use the last commit
whose latest migration is the manifest `SchemaMigration`.

## After upgrading: `db renormalize`

`Decisions`, `Applications`, `Jobs`, `JobActions` and `PostingCopies` store normalized copies of the company and
title (`CompanyNorm`, `TitleNorm`), computed by `Normalize` when the rows were written. A `JobActions` row (a mark
on a job) keeps the key stored when it was marked: it is recomputed from its own posting copy's company and
title when it has one, else from its stored norms, never from the job's current names. Jobs are read in batches of 10,000
(names only) and the changed norms are applied with one set-based update. Run `db renormalize` after
upgrading to a build that changes `Normalize`, so stored names match what new imports and lookups
compute. Take a backup first, and quit Claude Desktop and Claude Code (or accept that their tracker tools return
errors until it is done).

```
jobradar db renormalize --dry-run
jobradar db renormalize
```

- It uses the same connection settings as every other command.
- `--dry-run` prints how many rows would change in each table, and any conflicts, and writes nothing.
  It performs the same save as the real run inside the transaction and then always rolls back, so a
  conflict only the database's unique index detects is reported by the dry run too.
- It is all-or-nothing, in one serializable transaction. It refuses with exit code 1, lists the row
  ids and writes nothing when two decisions would end up with the same scope, company, title and kind,
  or when a company (or a required title) would normalize to empty. Resolve those rows by hand, then
  run it again.
- Running it a second time changes nothing.
- Until it has run, `import decisions` and `import tracker` refuse with exit code 1 and write
  nothing when any stored decision has out-of-date names: "Stored normalized names are out of date;
  run `db renormalize` first." (Importing first would add duplicates that then block renormalize.)

## Adding tables

Every entity must be listed in `BackupTables.Ordered` (parents before children) or in
`BackupTables.NotBackedUp`. A test fails if one is missing.
