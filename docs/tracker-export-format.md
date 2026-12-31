# Tracker export format

The application tracker can be exported to a JSON file and filled once from one. Use it to bring in applications you
tracked somewhere else, or to take your data out.

The file is a UTF-8 JSON array (no BOM). Each element is an object with these fields:

| Field | Type | Required | Notes |
|---|---|---|---|
| `company` | string | yes | Up to 200 characters. |
| `title` | string | yes | Up to 300 characters. |
| `status` | string | yes | One of the values below. |
| `appliedOn` | string or null | no | `yyyy-MM-dd`. |
| `statusChangedOn` | string or null | no | `yyyy-MM-dd`. |
| `resumeVariant` | string or null | no | Up to 50 characters. |
| `url` | string or null | no | Up to 2000 characters. |
| `notes` | string or null | no | Free text. |

## Status values

`lead`, `applied`, `interviewing`, `offer`, `rejected`, `no_response`, `job_filled`, `withdrawn`, `not_submitted`.
`lead` is a recruiter lead; `appliedOn` is usually null for it. Any other value is an error. `interested` is a mark on a
job, made in the web app, not an application status, so an entry with it is rejected.

The file holds only the fields above. Dated notes, contacts, interview rounds, answers and attached files are in
[backups](backup-restore.md), not in this export.

## Dates

`yyyy-MM-dd` (for example `2026-01-31`) or `null`. Any other format is an error.

## Validation

The whole file is validated first. Every error is reported with its row index
(`tracker[3]: ...`), and nothing is written if there is any error.

## Commands

- `jobradar import tracker --file <path>` imports the rows, tagged `Source = "tracker-import"`.
- `jobradar export applications --to <path>` writes all applications in this format, ordered by id,
  with a fixed key order, so export, import into an empty database, and export again is byte-identical.

## One-time guard

The import refuses if any `tracker-import` rows already exist (removed ones included). There is no
way to redo it in place: the import never deletes rows.
