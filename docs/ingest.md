# Ingest: `jobradar run`

```
jobradar run [--trigger schedule|on_demand]
```

`run` checks Stapply for a new snapshot and, when there is one, ingests it: jobs, descriptions, posting groups and
prefilter verdicts. The default trigger is `on_demand`; the scheduled tasks (see
[web.md](web.md#install-on-the-always-on-pc)) pass `--trigger schedule`. Every invocation checks for a new snapshot
first, so an extra run costs only the manifest and HEAD requests.

The profile (`profile seed`) supplies the ingested sources (`ingest.sources`), the ingest title terms, the title rules,
the remote lexicon, the metro places and the salary floor. Settings come from the `Ingest` configuration section
(appsettings.json, user secrets or `JOBRADAR_Ingest__<Key>` environment variables):

| Key | Default | Meaning |
|---|---|---|
| `ManifestUrl` | Stapply's `jobs/v1/manifest.json` | the manifest |
| `StaleSnapshotHours` | 36 | an unchanged manifest older than this fails once per snapshot |
| `UnconfirmedCloseDays` | 14 | jobs unseen this long close whatever their board status |
| `ArchiveDays` | 90 | archive folders older than this (by snapshot time) are pruned |
| `DuckDbMemoryLimit`, `DuckDbThreads`, `DuckDbTempDirectory` | 2GB, 4, `%LOCALAPPDATA%\JobRadar\duckdb-tmp` | DuckDB limits |
| `HttpRetries`, `HttpTimeoutSeconds` | 3, 120 | manifest and HEAD requests (also the HttpClient timeout); a 404 is not retried |
| `ArchiveFolder` | `%LOCALAPPDATA%\JobRadar` | root of the archive file store |
| `SourceFolder` | (none) | read manifest.json and slices from a local folder instead of HTTP (tests and dry runs) |

## Exit codes

| Code | Meaning |
|---|---|
| 0 | success, including **no new snapshot**, **already processed**, a scheduled run that found another run in progress, and a run whose archive failed (it is retried) |
| 1 | usage or validation error: bad arguments or settings, no profile, pending migrations (`db migrate` first), an on-demand run while another run holds the lock, or stored normalized names out of date (`db renormalize` first) |
| 2 | unexpected failure (the manifest could not be read, a crash in stage A or B); the Runs row says why |
| 3 | **run refused by the guard or a stale snapshot**: a schema change, a total drop, the us-eng check, or an unchanged manifest older than `StaleSnapshotHours` |

The **us-eng check** counts the jobs that survive the prefilter (US engineering jobs, hence the name) and refuses the run
when that count is under half the mean of the last 7 runs.

## Terms

- **Snapshot**: one day's export of job postings from Stapply. A **slice** is the Parquet file of one source in it.
- **Source**: the applicant tracking system (ATS) a posting comes from, such as Greenhouse or Workday.
- **Tenant**: one employer's job board on a source.
- **Posting group**: copies of the same job, such as one posted once per city. One member, the **keeper**, stands for it.
- **Norm**: a normalized company name or title, used for matching.
- **Verdict**: the stored decision on a job (kept, flagged or removed) with its reason.

## The sequence

1. **Check for new data.** Fetch the manifest and HEAD the slices of the ingested sources plus `tenant_status`. A slice
   whose HEAD is missing or whose `Content-Length` differs from the manifest's `parquet_size_bytes` is not yet published:
   the run updates `IngestStatus` and exits 0 (`no_new_snapshot`) without a Runs row. Besides the profile, the check
   and the guard read only the guard history (the last succeeded Runs row and baselines) and `IngestStatus`, and write
   only `IngestStatus` (plus the retry of pending archives, below).
2. **Guard** (`guard status` shows its references):
   - A `generated_at` **older** than the last succeeded run's is never processed: `no_new_snapshot`, exit 0, no Runs
     row (only `IngestStatus` is updated). The merge also never moves `StapplyLastSeen` backwards.
   - Same `generated_at` and slice ETags as the last succeeded run: **already processed**. `schedule` exits 0 without a
     Runs row. `on_demand` re-runs the prefilter alone on stored data, in one transaction, and records `already_processed`.
   - The same unchanged manifest more than `StaleSnapshotHours` old: one `failed` row (`stale snapshot: ...`) per
     snapshot, then `already_processed` again. Exit 3 once.
   - A mapped column missing from the manifest's schema, or a total drop over 20%: a `failed` row with the reason; exit 3.
     **For the schedule, a refusal is recorded once per snapshot and reason** (in `IngestStatus`): later scheduled
     invocations on the same snapshot exit 3 again without a new Runs row, until a new snapshot or a `guard accept`
     changes the outcome. A us-eng refusal (stage B) is held the same way for the schedule, without redoing stage A.
     **An on-demand run always re-evaluates fully** (re-running stage A where needed), so after fixing the cause (a
     profile edit, a new build) you can retry the same snapshot with `jobradar run`; if it is refused again, it writes a
     new `failed` row.
   - A source absent from the manifest, listed in `stale_sources`, more than 30% below its reference, or with
     duplicate ids is **warned** (`SourcesWarnedJson`). Warned sources are still read and updated (except an absent source
     or one with duplicate ids), but they never count misses. **A warning holds until
     `guard accept <source>`**: a warned run's count never becomes the source's reference by itself, so a drop that
     persists over several snapshots stays warned and closes nothing.
   - After the lock is taken, the guard is evaluated again, so a run that waited for another run's snapshot does not
     process it twice.
3. **Lock.** `sp_getapplock 'jobradar-run'` (Exclusive, Session) on a dedicated unpooled connection, released when the
   run ends. If another run holds it, `schedule` exits 0 and `on_demand` exits 1 ("another run is in progress").
   Runs rows still `running` after 6 hours become `failed` with the error `abandoned`.
4. **Stale norms.** If any stored Decisions, Applications or Jobs norm differs from what this build's `Normalize`
   computes, the run refuses with exit 1; run `db renormalize` (it covers Jobs, set-based in batches).
5. **Stage A** (no transaction; writes only the run's `IngestStage*` rows, plus a `running` Runs row):
   - read `tenant_status` and build the Greenhouse name map
   - per read source: the uniqueness check, the title-matched candidates, the ingest filter (counts per filter, and up
     to 50 samples per filter chosen by `md5(ats_id || generated_at)`, in `FilterSamplesJson`), which open jobs are
     still in the slice, and the tenant totals
   - stage the survivors and the presence ids; over-length rows are skipped, still count as seen, and are listed in
     `SkippedRowsJson`
   - run prefilter steps 0, 0b and 1 in memory, and fetch descriptions for their survivors when there is no stored
     description, the last fetch failed, or the slice's description md5 changed; recompute remote signals when the
     phrase list changed. Descriptions are streamed from DuckDB (a small streaming buffer), never materialized per slice.
     A null or empty slice description is stored as an **empty description** (length 0) and the signal step flags it
     `cannot tell: empty description`. A fetch that fails or comes back empty counts in `JobDescriptions.FetchFailures`
     (a usable text resets it to 0); it is tried again on the next runs, and after three in a row the job is given up:
     never fetched again, even when the slice's md5 changes, and counted as `descriptions.givenUp` in the run's counts
   - HEAD the slices again: any ETag or size change means the snapshot was republished mid-run, so the run deletes its
     staging rows, records `no_new_snapshot` and exits 0. Nothing else is written.
6. **Stage B** (one transaction): the job merge (inserts, updates, reopens, misses, closes, TenantCounts), the
   description merge and retention, posting groups and reposts, the prefilter verdicts, the us-eng check, the guard
   baseline bootstrap rows (the first schema and the first count of each source) and the Runs row `succeeded` with
   `CountsJson`, `ArchivePending = 1` and `DataSizeMb` (from `sp_spaceused`). A failure anywhere in stages A or B leaves
   Jobs, Verdicts and descriptions exactly as they were and records `failed`.
   - **Unread sources keep their verdicts.** An open job whose source was not read in this run (removed from
     `ingest.sources`, absent from the manifest, or skipped for duplicate ids) keeps its stored verdict untouched: no
     recompute, no VerdictChanges, keeper flag unchanged. Its stored row may be stale (for example a job removed by
     `ingest_filter` whose new title was never stored), so recomputing it would flip verdicts back and forth. It still
     takes part in grouping and dedupe for other jobs. A job without any verdict (after a restore) still gets one.
   - **The us-eng check compares like with like.** The run stores its prefilter survivors per ok source
     (`usEngBySource`) next to the total (`usEngOkSurvivors`). The check compares this run's total with, for each of the
     last 7 runs, the sum of the **same** sources' survivors, so a warned source is left out of both sides. A run from
     before `usEngBySource` existed contributes its total.
7. **Stage C**: write the archive, then clear `ArchivePending`. If that fails, the Runs row keeps `ArchivePending = 1`
   with `archive pending: <reason>` in `Error`, and the run still exits 0. **Every invocation first retries pending
   archives** (it re-reads the survivors, which works while Stapply still serves that snapshot; once it does not, the
   archive for it is given up and `archive not written: ...` is noted). The data is never applied twice.
8. The run's staging rows are deleted.
9. **Workday lookup** (see [Workday lookup](#workday-lookup)), still under the lock: fetch details for Workday jobs whose
   location is only a count or empty, then re-run the prefilter once if any came back. It also runs after an on-demand
   prefilter-only pass. It never fails the run.
10. **AI screening**, only with `Screening:Enabled` true and an API key: after a new snapshot is ingested, the full
    screening (the role check, the facts reads and the rules' second checks) runs under the lock, then one more prefilter
    pass on stored data. It never fails the run. Every prefilter pass also re-applies the stored outcomes under the
    current profile. See [screening.md](screening.md#inside-jobradar-run).
11. **Listing check** (see [Listing check](#listing-check)), after a new snapshot is ingested: ask the sources whether
    they still list the inbox and shortlist jobs. It never fails the run.

`CountsJson` holds the ingest-filter drops per source and filter, staged and skipped counts, descriptions fetched,
failed, empty and recomputed, the merge counts (including unconfirmed closes and held tenants), grouping time in ms and the
degraded partitions (count and names), the prefilter removals per `RemovedBy` and the verdicts left untouched for
unread sources (`prefilter.frozenUnreadSource`), `usEngOkSurvivors` and `usEngBySource`, and the Workday lookup keys
(`workdayLookup`, `prefilterAfterLookup`, `workdayLookupError`; see below) and the screening keys (`screening`,
`prefilterAfterScreening`, `screeningError`) and the listing check keys (`listingCheck`, `listingCheckError`). Each
prefilter entry also has `roleOutcomes` and `overridesUpdated`.

## Workday lookup

Many Workday postings store only a count ("3 Locations") or no location, which the prefilter cannot judge. After each
run (stage C, or the on-demand prefilter-only pass) the lookup fetches the posting's detail JSON for open, not yet
removed Workday jobs whose stored location is a count or empty, and caches it in `WorkdayDetails`:

- `ok`: the prefilter sees the detail's locations, remote type and start date instead of the count, but only while the
  job's stored location still equals the one it had when fetched (a changed count refetches it).
- `failed`: retried after `RetryAfterDays`, at most `MaxAttempts` times.
- `gone`: two 404s at least `RetryAfterDays` apart. Never fetched again; the job keeps its verdict and gets the flag
  `workday posting not found`.

When any job came back `ok` or `gone`, one more prefilter pass runs in its own transaction with the stored
ingest-filter removals (and, for an ingest, the same read sources), so a job removed by `ingest_filter` stays removed.
The run's `CountsJson` then gets:

| Key | Meaning |
|---|---|
| `workdayLookup` | `selected`, `ok`, `gone`, `failed`, `skipped` (host stopped or time budget), `stoppedHosts`, `timeBudgetHit` |
| `prefilterAfterLookup` | the second pass's counts, same shape as `prefilter` (only when it ran) |
| `usEngOkSurvivors`, `usEngBySource` | for an ingest, replaced by the survivors after the second pass, so the guard history holds the post-lookup count |
| `workdayLookupError` | the error message when the lookup or the second pass failed; the run keeps its state and exit code |

Settings come from the `WorkdayLookup` section (appsettings.json, user secrets or `JOBRADAR_WorkdayLookup__<Key>`):

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | true | false skips the lookup after runs and makes `workday lookup` exit 1 |
| `MaxPerRun` | 2000 | jobs looked up after each run (and the default `--max`) |
| `MaxPerHost` | 500 | jobs selected from one Workday host per pass |
| `PerHostDelayMs` | 750 | wait between two requests to the same host |
| `MaxParallelHosts` | 4 | hosts fetched at once (one request at a time per host) |
| `TimeoutSeconds` | 20 | per request |
| `TimeBudgetMinutes` | 45 | no new request after this long |
| `RetryAfterDays`, `MaxAttempts` | 7, 3 | retries of a failed lookup |
| `UserAgent` | `JobRadar/0.1` | the request's user agent |

Every number must be at least 1, except `PerHostDelayMs` and `RetryAfterDays`, which may be 0; a value out of range or
not a whole number makes `run` and `workday lookup` exit 1 with the setting's name.

A host that answers 429, or three 403, 5xx, timeout or network errors in a row, is stopped for that pass.

To drain the backlog without waiting for runs:

```
jobradar workday lookup [--max <n>]
```

It takes the run lock (if a run is in progress it exits 1 with "another run is in progress"), looks up at most `n`
jobs (default `MaxPerRun`), runs one prefilter pass on stored data and records an `on_demand` Runs row (`succeeded`, no
snapshot, so it is not part of the guard history) with `workdayLookup` and `prefilterAfterLookup`. Exit 0, 1 when busy,
disabled or `--max` is not above 0, 2 on an unexpected failure.

**After a large first lookup run, or a large `workday lookup` drain, `jobradar guard accept us-eng`.** Removing many
count-only jobs lowers the us-eng survivor count well below the history the guard compares with, so without the accept
the next ingest would be refused by the us-eng check.

## Listing check

The snapshot lags: employers often pull a posting a day before the snapshot drops it, so the inbox can show jobs that
are gone. The listing check asks each job's source directly and records the latest answer per job in `ListingChecks`
(`JobId`, `Listed`, `CheckedAt`, `HttpStatus`). It never changes `Jobs.Status` (ingest owns it, and would reopen a job
the snapshot still lists).

Which jobs: open jobs in the inbox (including ones an earlier check hid) or marked interested, whose latest check is
missing or more than 20 hours old, best score first, so a capped run checks the top of the inbox. Each job goes to the
checker for its `Jobs.AtsType`, which reads the board and ids from the stored job URL:

| Source | Request | Listed | Taken down |
|---|---|---|---|
| `workday` | POST `https://{host}/wday/cxs/{tenant}/{site}/jobs` with `{"appliedFacets":{},"limit":20,"offset":0,"searchText":"<requisition id>"}` | a returned posting's `externalPath` is exactly the job's `/job/<path>` | a readable 200 with no such posting, and `total` no more than the postings returned |
| `greenhouse` | GET `https://boards-api.greenhouse.io/v1/boards/{board}/jobs/{id}` | 200 | 404 or 410 |
| `lever` | GET `https://api.lever.co/v0/postings/{company}/{id}` (`api.eu.lever.co` for EU boards) | 200 | 404 or 410 |
| `ashby` | GET `https://api.ashbyhq.com/posting-api/job-board/{board}`, once per board per pass | a posting's `id` is the job's id | a readable board without it |
| `rippling` | GET `https://api.rippling.com/platform/api/ats/v1/board/{board}/jobs/{uuid}` | a 200 whose body is a JSON object | 404 or 410 |

The Workday requisition id is the part of the URL's last segment after its last `_` (`..._R-106705` gives
`R-106705`). A Greenhouse job on a custom careers domain uses the stored tenant as the board when its ats id is a
number; EU Greenhouse boards are not checked. A Rippling job whose URL is not on `ats.rippling.com` uses the stored tenant as the board
when its ats id is a uuid. Jobs from other sources (workable, smartrecruiters), and jobs
whose URL a checker cannot read, are counted as not checkable and skipped.

Only a definite answer is stored. An error, timeout, any other status or an unreadable body stores nothing, so the
job stays as it was (visible unless an earlier check found it taken down). The inbox leaves out jobs whose latest check
says taken down; this is a filter at query time, so no prefilter pass is needed, and a later check that finds the job
listed shows it again. The shortlist and the job page keep such jobs and mark them (see [web.md](web.md)).

**Formatted postings (Rippling).** The snapshot gives Rippling descriptions with every line break, heading and list
removed. A listed Rippling answer also carries the posting as Rippling formats it (`description.role` then
`description.company`, HTML); the check keeps it in `PostingFormats` (`JobId`, `Html` as sent, `DescriptionHash` of the
job's description at that time, `FetchedAt`), replacing any earlier one. It is for display only: the job page and the
posting copy captured at Interested show it, sanitized like any posting, while its `DescriptionHash` is the job's current
one; otherwise they show the stored text. The stored text, its hash and the screening never read it. A listed answer
without it, a taken-down answer and an error leave a kept one as it is. `PostingFormats` is not backed up: the next
check fetches it again.

It uses the `WorkdayLookup` politeness settings for every source: `UserAgent`, `TimeoutSeconds` per request,
`MaxParallelHosts` hosts at once with one request at a time per host, `PerHostDelayMs` between two requests to a host,
and no new request after `TimeBudgetMinutes`. A host that answers 429, or three 403, 5xx, timeout or network errors in
a row, is stopped for that pass. `WorkdayLookup:Enabled` does not switch it off. At most 2000 jobs are checked per pass.

After an ingest, the run's `CountsJson` gets `listingCheck`: `selected`, `checked`, `listed`, `takenDown`, `unknown`,
`notCheckable`, `skipped` (host stopped or time budget), `stoppedHosts` and `timeBudgetHit`; or `listingCheckError`
with the message when the step failed. The run keeps its state and exit code either way. `ListingChecks` is not backed
up: a check is only trusted for 20 hours and the next run rebuilds it.

To check now, without waiting for a run:

```
jobradar listings check [--max <n>]
```

It takes the run lock (if a run is in progress it exits 1 with "another run is in progress"), checks at most `n` jobs
(default 2000), writes no Runs row and prints one line such as
`listings check: 412 checked, 395 listed, 15 taken down, 2 unknown, 37 not checkable` (plus skipped jobs, stopped hosts
or "time budget reached" when they apply). Exit 0, 1 when busy or `--max` is not above 0, 2 on an unexpected failure.

## Before `db migrate`

`run`, `guard` and `db renormalize` refuse with exit 1 while migrations are pending. A backup can be exported only by a
build whose latest migration matches the database, so back up with the old build first (`jobradar backup export`), run
`jobradar db migrate` with the new build, then back up again. See [backup-restore.md](backup-restore.md).

## IngestStatus vs Runs

- **`IngestStatus`** (one row) records every check, including one whose manifest could not be read: `LastCheckedAt`,
  the last manifest's `generated_at`, the snapshot that last gave a stale failure, and the last refusal (snapshot,
  reason and time). Scheduled checks that find nothing new, or a refusal already recorded, touch only this row.
- **`Runs`** has one row per run that did something or was refused: `running`, `succeeded`, `failed` (guard refusal,
  stale snapshot, crash, `abandoned`), `already_processed` (on-demand prefilter re-run) and `no_new_snapshot` (a slice
  republished mid-run). A run that failed before reading the manifest stores the placeholders `{}`, `""` and `[]` and no
  `SnapshotGeneratedAt`.

## Guard accept

Per source, the guard's reference is the later of an accepted baseline and the newest succeeded run on which the
source was not warned; the schema reference is the later of an accepted schema and the last succeeded run. To accept the latest run's
values after checking them:

```
jobradar guard accept schema      # the schema (refused while a mapped column is missing: fix the mapping in code first)
jobradar guard accept <source>    # one source's row count, e.g. greenhouse
jobradar guard accept total       # every source's row count
jobradar guard accept us-eng      # restart the us-eng survivor history (the check re-bootstraps over 7 runs)
jobradar guard status             # references and the last decision
```

An added column only warns (in `SourcesWarnedJson` under `schema`); the next succeeded run makes it the reference.

## Closing jobs

- A job counts a **miss** only when its source passed the guard and was read, its tenant's status is `ok` or `empty`,
  and the tenant's slice count did not halve (the drop guard holds it one snapshot). Two misses on distinct snapshots
  close it with `missing from 2 snapshots`. A job still in the slice that no longer passes the ingest filter is seen,
  stays open, and is removed visibly with `RemovedBy = ingest_filter`.
- The drop guard compares a tenant with **its own source's** latest snapshots in which that source was read (kept in
  `TenantCounts`, 3 snapshots per source), so a night the source was not read does not switch the guard off. A run only
  replaces `TenantCounts` rows of the sources it read: re-running a snapshot without a source keeps that source's rows.
- **Unconfirmed close:** a job that cannot be confirmed gone (tenant `blocked`, `error`, `not_found` or absent, a warned source) closes
  after `UnconfirmedCloseDays` (14) unseen, with `not seen for 14 days (board status: <status or unknown>)`. It reopens,
  keeping `FirstSeen`, if it is seen again.
- **Unresolved Greenhouse company names** (custom domains whose company name is shared by several boards) have no
  tenant, so they close only through the 14-day unconfirmed rule.

## Descriptions and retention

Descriptions are stored compressed with their derived signals (hash, MinHash signature, remote-phrase hit). The text
of a job closed more than 60 days ago is deleted; it is refetched if the job reopens. After a restore (backups carry no
descriptions) the next run refetches them.

### Text facts

Each stored description also carries its text facts: `JobDescriptions.FactsJson` (pay ranges, single pay figures, pay
extras and remote scope read from the text) and `FactsVersion` (the version of the extraction rules that produced them). Both are staged with the
description in `IngestStageDescriptions` and merged with it. A failed fetch stores no facts. The prefilter reads the facts
of a row only when the last fetch succeeded and `FactsVersion` is the current version; older or missing facts are
ignored, so a row never removes a job on rules that have since changed.

When the facts version changes, the next run recomputes the facts of every stored description from the stored text (no
fetch), the same way it recomputes signals when the remote phrase list changes. To do that without waiting for a run:

```
jobradar facts backfill
```

It takes the run lock (if a run is in progress it exits 1 with "another run is in progress"), computes facts for the stored
descriptions that have none or an older version, skips rows without text or with a failed fetch, and prints
`Facts updated: {n}` and then `Extraction failures: {m}`. `m` counts the updated rows whose stored text could not be
decompressed (stored with empty facts at the current version, so they are not read again) or whose pay or remote
extraction failed or timed out (that part is stored empty). A failure never stops the backfill. It changes no verdicts;
the next prefilter pass applies the new facts.

**Run `jobradar facts backfill` after `jobradar db migrate` whenever a build raises the facts version**, so stored
descriptions get current facts without waiting for a run. When the same build also migrates the schema, deploy in this
order: stop the scheduled tasks and the web app; `jobradar db migrate`; `jobradar facts backfill`, before any `run` or
`screen apply` (a prefilter pass before it would read no text facts and decide pay from the board and the AI alone); then
start the tasks and the app again.

The pay reader is conservative: text it cannot read cleanly yields nothing, never a guess. It reads:

- **Ranges** with a currency marker and a pay word near them, and the places, tiers or levels they apply to. A place needs
  a capitalised word, a state or a tier name, so lower-case words are never places.
- **Single figures**: a currency-marked amount of four or more digits (or with a k), alone in its sentence, on a line with
  no range, with a pay noun bound to it ("salary is", "base pay up to", "compensation:", "pay rate of", or "$X base
  salary"; bare "pay" or "base" never count), no "total compensation" and no word for other money (bonus, equity,
  budget, stipend, benefit, referral, quota, claims, debt, spend, customers, revenue and the like) in the sentence, that
  reads as a plausible yearly amount. A minimum word ("starting", "from", "minimum") or a maximum word ("up to",
  "maximum") anywhere before it in the sentence makes it a minimum or a maximum; otherwise it is the pay. A single figure
  is shown, but the prefilter never decides on one alone (see [Pay](screening.md#pay)). A sentence also ends at a period
  run straight into a capital ("$135,000.Benefits"), and only a sentence that holds a range is left to the range. A rate
  with its period ("a monthly rate of ~$X/month") counts as a pay noun; a bare "rate" does not.
- **Long lines**: a line with more than 200 currency marks is not searched for ranges, and one with more than 50 figures
  not for single figures, so a table of numbers stays fast and is never read as pay.
- **Periods**: a year, an hour, and a month, week or day only for an explicit rate ("per month", "/mo", "weekly") with an
  amount that fits it. Other period words ("bi-weekly", "12-month contract") leave the period unread.
- **Pay extras**: bonus (with its percent when stated), sign-on bonus, commission and equity, read only on a pay line and
  the line after it, never across the whole posting; "bonus points" is not a bonus.

## Posting groups

- Groups are recomputed every run over open jobs. **Only open jobs' `PostingGroupId` is meaningful**; a closed job keeps
  its last value. `PostingGroupId` is an **opaque key**: usually a member's job id, sometimes a fresh number above every
  job id, so it never joins to `Jobs.Id`.
- A repost (`RepostOfId`) stays apart from its target's group.
- A partition too large to cluster (over 3,000 open jobs or 2,000,000 candidate pairs) groups by exact description text
  only. Such **degraded partitions are reported in the Runs row** (`CountsJson.grouping`).

## Archive

`<ArchiveFolder>/archive/<generated_at:yyyyMMddTHHmmssZ>/` holds, per processed snapshot:

- `rows.parquet`: the ingest-filter survivors as mapped rows (no descriptions), zstd-compressed
- `tenant_status.parquet`: the tenant_status rows (normalized slug, name, status)
- `manifest.json`: the manifest as fetched

Its size is roughly the survivor count times a few hundred bytes after compression, so tens of MB per snapshot at most,
and up to a few GB for the 90 retained snapshots. Pruning deletes the files and leaves the
empty date folders. Folders more than `ArchiveDays` (90) older than the newest snapshot are pruned. The archive
is kept for future backtests; nothing reads it yet.
