# Job Radar

Job Radar is a self-hosted job search pipeline for software engineers. Each day it reads a public snapshot of US job
postings, removes the ones that break your hard requirements, ranks the rest, and tracks your applications from first
contact to offer.

It uses an LLM where judgment is needed, reading free-form postings, and plain code everywhere else. Every AI removal
must quote the posting, and every preference lives in a profile you write, not in the code.

## How it works

```mermaid
flowchart LR
  S[Stapply snapshot] --> G[Guard and ingest]
  G --> P[Rule-based prefilter]
  P --> A[AI reads: role and facts]
  A --> V[Second AI check]
  V --> R[Rank]
  R --> DB[(SQL Server)]
  DB --> W[Web app]
  DB <--> M[MCP server for Claude]
```

1. **Ingest.** DuckDB reads the snapshot's Parquet files. A guard refuses a snapshot that lost a column it needs or
   whose row count fell by more than 20%, so a broken upstream day cannot close good jobs.
2. **Prefilter.** Plain code removes jobs by title, location, pay and age before any AI call is made.
3. **AI screening.** Claude reads each remaining description and returns structured facts, each with a quote from the
   posting. Screening is off until you turn it on and add an API key.
4. **Rank and review.** Code scores the kept jobs. You sort them in the web app, and track applications by talking to
   Claude, which reads and updates the tracker through the MCP server.

## Design choices

- **The model extracts facts; code decides.** Answers are stored, and verdicts are rebuilt from them and the current
  profile. Changing a preference usually needs no new API call.
- **Removing a job takes more than one AI answer.** The quote must be found in the posting, and a second call that
  never sees the first answer must support the removal. Two cases skip the second call: a posting that states no
  location, and a role family you chose to exclude even though it writes code.
- **When in doubt, keep the job.** If the data cannot settle a question, the job stays and gets a flag that says what to
  check.
- **Rules start in shadow.** A rule only flags what it would remove until you let it remove anything. An evaluation
  command measures false removals on postings you have labeled.
- **Spending is capped.** Each call reserves its worst-case cost before it is sent, under a per-run cap and daily and
  monthly budgets.
- **Postings are untrusted input.** Prompts tell the model to ignore instructions inside a posting, and posting HTML is
  sanitized before it is shown.

## Limits

- It runs on Windows only, for one user. The web app listens on `127.0.0.1`.
- It covers US postings. Location rules work with US states and one home metro, and pay rules read USD.
- It depends on Stapply's daily snapshot. When that is late or broken, no new jobs arrive.
- Only screened jobs get a score, so without AI screening the inbox stays empty.
- Screening supports one model today, `claude-haiku-5-5`.
- The web app shows the application tracker but does not edit it. Edits go through the MCP server.

## Quick start

You need Windows, PowerShell 7, the .NET SDK 10.0.4xx (pinned in `global.json`) and SQL Server 2019 or later (Express
or LocalDB). Node.js 22 is needed only for the web app.

Create the database and load a profile. This connection string is for LocalDB:

```powershell
dotnet user-secrets set ConnectionStrings:JobRadar "Server=(localdb)\MSSQLLocalDB;Database=JobRadar;Integrated Security=true;TrustServerCertificate=true" --project src/JobRadar.Worker
dotnet run --project src/JobRadar.Worker -- db migrate
Copy-Item config/profile.sample.json my-profile.json    # edit this copy; git ignores it
dotnet run --project src/JobRadar.Worker -- profile seed --file my-profile.json
```

Turn on AI screening. This spends money on your Anthropic account, within the limits under [Cost](#cost):

```powershell
dotnet user-secrets set Anthropic:ApiKey "<your key>" --project src/JobRadar.Worker
dotnet user-secrets set Screening:Enabled true --project src/JobRadar.Worker
```

Run it, then write a report of the ranked jobs:

```powershell
dotnet run --project src/JobRadar.Worker -- run
dotnet run --project src/JobRadar.Worker -- report write --to report.md
```

The first runs work through a backlog under the per-run cap, so the list fills up over several runs. The docs write
commands as `jobradar <command>`; from a checkout, use `dotnet run --project src/JobRadar.Worker -- <command>`.

To install the web app and the scheduled runs, see [docs/web.md](docs/web.md).

## Cost

Everything except AI screening runs without a paid service. Screening uses your own Anthropic API key. The default
limits are $0.50 per run, $5 per day and $30 per month. These are ceilings, not estimates. Change them with
`Screening:MaxRunUsd`, `Screening:DailyBudgetUsd` and `Screening:MonthlyBudgetUsd`.

## Data sources and responsible use

- **Stapply.** Job data is downloaded at run time from [Stapply](https://www.stapply.ai) and is not included in this
  repository. Stapply's [terms](https://www.stapply.ai/terms) dedicate its own rights in the dataset to the public
  domain (CC0 1.0). The text of each posting belongs to the employer that wrote it, so read the terms before you
  republish anything.
- **Job boards.** Job Radar also asks public job board endpoints for missing details and whether a posting is still
  open. It sends one request at a time per host with a delay between them, names itself in the user agent, and stops
  calling a host that returns 429 or repeated errors.

You are responsible for how you use it, including the terms of the sites it contacts. Job Radar is not affiliated with
Stapply, Anthropic or any job board.

## Documentation

| Guide | Covers |
|---|---|
| [Profile](docs/profile.md) | every setting in the profile, and how to write title rules |
| [Ingest](docs/ingest.md) | what `jobradar run` does, the guard, exit codes and settings |
| [Screening](docs/screening.md) | the AI checks, removal rules, shadow mode, budget and evaluation |
| [Web app](docs/web.md) | local development, installation, scheduled tasks and troubleshooting |
| [MCP server](docs/mcp.md) | the tracker tools for Claude Desktop and Claude Code |
| [Backup and restore](docs/backup-restore.md) | backups, restores and moving between versions |
| [Tracker format](docs/tracker-export-format.md) | the JSON format for importing and exporting applications |

## Code layout

| Project | Holds |
|---|---|
| `src/JobRadar.Core` | rules, parsing, pay, locations and ranking; no I/O |
| `src/JobRadar.Data` | EF Core model, migrations, backup and restore |
| `src/JobRadar.Ingest` | snapshot reading, the guard, merging and listing checks |
| `src/JobRadar.Screening` | Claude calls, prompts, budget and evaluation |
| `src/JobRadar.App` | application services shared by the hosts |
| `src/JobRadar.Worker` | the `jobradar` command line |
| `src/JobRadar.Api`, `web` | GraphQL API and React front end |
| `src/JobRadar.Mcp` | MCP server for Claude Desktop and Claude Code |

## Build and test

```powershell
dotnet build
dotnet test                                     # needs SQL Server LocalDB
Invoke-Pester tests/privacy -Output Detailed    # privacy scan and install scripts; needs Pester 5

cd web
npm ci
npm test
npm run build
```

CI runs all of these on every push and pull request. A Playwright smoke test of the whole app is run by hand; see
[docs/web.md](docs/web.md#the-end-to-end-smoke-test).

## Contributing

Bug reports and small, focused pull requests are welcome. For a larger change, open an issue first.

This repository must stay free of personal data: no real profile, salary, location or application history. A scan
checks every commit, commit message and push against patterns that only you hold.

1. Turn on the hooks: `git config core.hooksPath .githooks`
2. Copy `privacy-patterns.sample.txt` to `%APPDATA%\job-radar\privacy-patterns.txt` and replace every
   example line with your own details. The hooks refuse every commit until this file exists. Never commit it.
3. To run the script tests, install Pester 5:

   ```powershell
   Install-Module Pester -MinimumVersion 5.0 -MaximumVersion 5.99 -Scope CurrentUser -Force -SkipPublisherCheck
   ```

CI runs the same scan on this repository with patterns from a secret, and skips it for forks and their pull requests.

To scan by hand, run `scripts/privacy-scan.ps1 -Mode Tree`. It prints the file and line of each match, never the matched
text, and exits 0 when clean, 1 on a match, and 2 when there are no patterns or the scan could not run. Put
`privacy:allow` on a line to skip a false positive there.

## License

[MIT](LICENSE)
