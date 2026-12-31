# The web app

The web app is a single-user site for sorting new jobs (the inbox, mostly on the phone) and tracking applications
(mostly on the PC). It has three parts over the one database:

- `src/JobRadar.Api`: the ASP.NET Core host. It listens on `127.0.0.1` only (`Web:Url`, default
  `http://127.0.0.1:5080`), signs the one user in with a user name and password, serves GraphQL at
  `/graphql`, file downloads under `/api`, and the built front end from `wwwroot`.
- `web/`: the front end (Vite, React, TypeScript, Apollo Client).
- `jobradar` (the CLI): migrations, the login user, the scheduled runs, backups and the tracker import.

Pages: Inbox (`/`), job detail (`/jobs/<id>`), Shortlist, Applications and one application
(`/applications/<id>`, with the posting copy, what you sent, notes, interviews and prep). A session lasts 30 days;
when it ends, the next call answers 401 and the app goes to the login and back to the same page afterwards.

The web app is view only for the tracker. Its only writes are the triage actions (Interested, Pass and "Pass, never
show this company" on inbox jobs, Not for me on shortlisted jobs, and Undo right after any of them) and signing in
and out. Recording an application, changing its status, details, notes, answers, files or posting text, deleting it,
and starting a run are done through Claude's connector (see docs/mcp.md); the pages show the result, and files open
as download links.

A job whose posting a listing check found taken down (see [Listing check](ingest.md#listing-check)) leaves the
inbox until a later check finds it listed again. The shortlist keeps it with the line "taken down (checked <date and
time>)", and the job detail page says "This posting has been taken down (checked <date and time>)" under the title.
GraphQL exposes the check time as `InboxItem.takenDownAt` (null while the posting is listed or was never checked).

## Develop locally

Use a scratch database for development, not the real one (see "Create the user" below for the login).

1. Start the API with a connection string and plain-HTTP cookies (the session cookie is `Secure` otherwise and a
   browser drops it over `http`):

   ```powershell
   dotnet run --project src/JobRadar.Api -- "--ConnectionStrings:JobRadar=<connection string>" --Web:InsecureCookiesForLocalDev=true
   ```

   Command-line settings win over user secrets and `JOBRADAR_` variables, so this never falls back to the saved
   connection string. Never set `Web:InsecureCookiesForLocalDev` in the published settings.
2. In `web/`: `npm ci` once, then `npm run dev`. Open the address it prints (`http://localhost:5173`); Vite forwards
   `/graphql` and `/api` to the API on `127.0.0.1:5080`, so the browser sees one origin.
3. After changing the GraphQL schema, run `npm run codegen` in `web/` (CI checks it with `npm run codegen -- --check`).

Tests: `npm test` (Vitest) and `npm run build` (type check and bundle) in `web/`; the .NET tests as in the README.

## The end-to-end smoke test

One Playwright test drives the real built app through the daily loop: sign in (user name and password), see the
inbox, mark one job interested and pass another (with undo), open the shortlist (with no way to record an
application there), see a seeded application under Interviewing, open it and see its posting text, file link, answer
and note with no edit controls, then lose the cookie and land on the login with the page kept, and sign back in to it.

Run it before merging (it is not part of CI). It needs Windows, SQL Server LocalDB (`(localdb)\MSSQLLocalDB`),
`sqlcmd` on PATH, PowerShell 7 and the .NET SDK. In `web/`:

```powershell
npm ci
npx playwright install chromium   # once
npx playwright test
```

What happens (`web/playwright.config.ts`, `web/e2e/global-setup.ts`, `web/e2e/seed.ps1`):

1. `dotnet publish` (Debug) of the worker and the API into `web/e2e/.out`, `npm run build`, and the built front end
   copied into `web/e2e/.out/api/wwwroot`. The repo's own `bin` folders are not touched.
2. A fresh LocalDB database `JobRadarE2E_<guid>`, migrated with the published `jobradar db migrate`, then
   `web/e2e/seed.sql`: three invented open jobs with descriptions (stored with SQL Server's `COMPRESS`, which the app
   reads like its own), kept verdicts with scores, one succeeded run, and one application as Claude's connector would
   leave it (a manual posting copy, status Interviewing, a note, a form answer and a small PDF).
3. `jobradar user create` with a throwaway test password on stdin; the test signs in with it.
4. The API starts on `http://127.0.0.1:5081` with the `Testing` environment, so it reads no user secrets and no
   `JOBRADAR_` variables: only `appsettings.json` and the command-line settings for the scratch database, its own
   cookie-key folder under `web/e2e/.out/keys` and plain-HTTP cookies.
5. Afterwards the API is stopped and the database dropped. A database left by an interrupted run is dropped at the
   start of the next one. Only databases named `JobRadarE2E_<guid>` on LocalDB are ever created or dropped.

The API log is `web/e2e/.out/api.log`; a failed test keeps a trace under `web/e2e/.out/test-results`
(`npx playwright show-trace <file>`).

## Create the user

The login is one user with a user name and a password; there is no authenticator code. The site is reachable only
from this PC and from devices on your own tailnet, and 5 wrong passwords lock the login for 15 minutes. The login
tables live in the same database but in their own context, so a backup never contains the password hash. After a
restore, create the user again.

1. Migrate the database (this also creates the login tables): `jobradar db migrate`.
2. Create the user: `jobradar user create --name <name>`. The password is typed twice at a prompt without echo.
   When input is redirected, it is read as two lines from stdin (password, then the same password again). It is
   never an argument, so it does not land in shell history. Any non-empty password is accepted, so choose a
   long one: it is the only thing between a device on your tailnet and your application history.
3. Only one user can exist. A second `user create` exits 1.

## Sign out

Sign out ends the session on the server, not just in the browser: every device signed in as you (the phone and the PC)
must sign in again.

## Forgot the password

`jobradar user set-password --name <name>` sets a new password. Like `user create` it asks for the password twice
without showing it (or reads two lines from stdin when scripted), never from an argument, and any non-empty
password is accepted. Every device that was signed in must sign in again (its next request is refused), and a
lockout from wrong attempts is lifted. Run it on the machine that hosts the database.

## See and undo changes without Claude

The web app only reads the tracker; Claude's connector makes every change, and each one is logged. When Claude is
not available, the worker can list and undo them. Run these on the machine that hosts the database; times are your
local time.

- `jobradar applications removed [--id <application>]` lists removed applications, or with `--id` that
  application's removed notes, answers, contacts and files, newest first (`none` when there are none).
- `jobradar applications restore --kind <application|note|answer|contact|file> --id <id>` brings one back. A note,
  answer, contact or file of a removed application is refused until the application is restored.
- `jobradar applications changes [--id <application>] [--limit <n>]` lists the newest change-log rows (default 50,
  at most 200): the change id, when, which tool, the application, what changed and the tool that undoes it.
- `jobradar applications changes --show <change_id>` prints that change's line, then the whole values it overwrote
  as indented JSON (`previous: none` when it overwrote nothing), so you can see what an overwrite replaced. An unknown id
  exits 1 with `Change <id> does not exist.`

## Install on the always-on PC

Everything lives under `%LOCALAPPDATA%\job-radar\app` (the worker in `worker`, the web app in `api`, the MCP program
for Claude in `mcp` with its Claude Desktop bundle `job-radar-tracker.mcpb`, the backup helper in `scripts`). Run these in PowerShell 7 from the repo root.

`jobradar` (the CLI) needs the ASP.NET Core runtime as well as the .NET runtime, because it shares the
application code with the web app (`jobradar.runtimeconfig.json` lists `Microsoft.AspNetCore.App`). Install the
ASP.NET Core Runtime 10 (or the Hosting Bundle) on the PC before the first scheduled run, or every `jobradar` command
fails to start. Check with `dotnet --list-runtimes`: it must show both `Microsoft.NETCore.App 10` and
`Microsoft.AspNetCore.App 10`.

1. Publish: `scripts\publish.ps1`. Stop the JobRadar Web task first (and let any run finish): publish refuses while `JobRadar.Api.exe` or `jobradar.exe` from the app folder is running, because the running files are locked. It builds `web/`, publishes both projects in Release, copies the built front end
   into `api\wwwroot` and sets `Web:WorkerPath` in `api\appsettings.json`. An existing `api\appsettings.json` is
   kept, so your edits survive; only `WorkerPath` is rewritten. An existing `worker\appsettings.json` is kept
   exactly. On the first install the worker's copy gets `Screening:Enabled` set to true: without it a scheduled run
   ingests but never screens, no job gets a score, and the inbox stays empty. (The repository's own
   `src\JobRadar.Worker\appsettings.json` keeps false, for development and tests.) The flip side of keeping both
   files: a key a newer build ships does not reach the kept file, so after an update compare them with
   `src\JobRadar.Api\appsettings.json` and `src\JobRadar.Worker\appsettings.json` and add any new key by hand.
   Then publish stops the MCP program copies that Claude Desktop and Claude Code run from the `mcp` folder (it does
   not refuse over them), publishes the MCP program there and packs `job-radar-tracker.mcpb` (see docs/mcp.md). If
   only that part fails, the worker and the web app stay published and the script fails with "The MCP program was
   not updated"; close Claude Desktop and Claude Code and publish again.
   **To update** after pulling a new build: stop the JobRadar Web task (`Stop-ScheduledTask 'JobRadar Web'`) and let
   any run finish, quit Claude Desktop and Claude Code (or accept that their tracker tools return errors until the
   migrate is done), run `scripts\publish.ps1`, run
   `%LOCALAPPDATA%\job-radar\app\worker\jobradar.exe db migrate`, then start the task again
   (`Start-ScheduledTask 'JobRadar Web'`). If you skip the migrate, the web app refuses to start and says why in
   Event Viewer (Windows Logs, Application), and the scheduled runs refuse too. Then, as publish prints: run `/mcp` in
   each open Claude Code session to reconnect `job-radar`, restart Claude Desktop (or turn the Job Radar tracker
   extension off and on), and reinstall `job-radar-tracker.mcpb` only when its manifest version changed.
   The shipped keys are `ConnectionStrings:JobRadar`, `Web:Url`, `Web:WorkerPath`, `Web:LogsPath`, `Web:KeysPath`,
   `Web:InsecureCookiesForLocalDev`, `Logging:LogLevel:Default`, `Logging:LogLevel:Microsoft.AspNetCore` and
   `AllowedHosts`. The web app does not read `Web:WorkerPath` or `Web:LogsPath`; runs start through the connector's
   `start_run`.
2. Configure the connection string and the API key with user secrets (see the README quick start), or put the
   connection string and keys path in `api\appsettings.json`. Check that `worker\appsettings.json` under the app folder has
   `"Screening": { "Enabled": true, ... }` (the first publish sets it). Then migrate and create the user with the
   published worker:
   `%LOCALAPPDATA%\job-radar\app\worker\jobradar.exe db migrate` and `... user create --name <name>`.
3. Register the tasks: `scripts\install-tasks.ps1 -BackupDir <folder> -TailnetHost <host>.ts.net`
   (add `-NightlyAt 02:00` to change the night time, `-MorningAt 10:00` and `-MorningUntil 14:00` to change the
   morning start and its last check,
   `-BackupAt 04:00` to change the backup time, and `-WhatIf` to preview). The times are local, and the defaults suit US
   time zones; elsewhere, set `-MorningAt` to shortly after 14:30 UTC in your zone. Four tasks are created for you, to run only
   while you are logged on:
   - JobRadar Morning: `jobradar run --trigger schedule` at the morning time (10:00 by default). The day's snapshot is
     stamped 14:30 UTC and finishes publishing some time after (its data files first, the manifest last). While the
     run does not import a snapshot (it failed, the snapshot is not out yet, it was already imported by a run Claude
     started, or another run holds the lock) `scripts\morning-run.ps1` tries again on every quarter hour of the clock
     up to the last check (14:00 by default), then gives up for the day. Output goes to
     `%LOCALAPPDATA%\job-radar\logs\morning-<date>.log`.
   - JobRadar Nightly: the same run once at the night time (02:00 by default), the last try for a snapshot every
     morning try missed. A run whose snapshot was already imported stops at once. Both runs start late if the PC was
     off (start when available). Output goes to `%LOCALAPPDATA%\job-radar\logs\nightly-<date>.log`.
   - JobRadar Backup: daily at the backup time (04:00 by default), exports to `<folder>\<yyyy-MM-dd>` and keeps the
     newest 14 complete backups there (dated folders with a `manifest.json`). Before exporting it writes a
     `.jobradar-backup` marker into the day's folder; a folder with the marker and no manifest is a backup that did
     not finish: it does not count toward the 14 and is deleted, unless it is today's. A dated folder without the
     marker that is not a complete backup (your own `2026-01-05` folder, say) is never touched, nor is anything else in
     the folder. Output goes to `%LOCALAPPDATA%\job-radar\logs\backup-<date>.log`. Each run also deletes
     `nightly-*.log`, `morning-*.log`, `backup-*.log` and `run-now-*.log` files older than 30 days from that logs folder.
   - JobRadar Web: starts `JobRadar.Api.exe` at logon and checks every minute: if the app has stopped (crashed or
     killed), it starts again within a minute; while it runs, the check does nothing. To stop the app on purpose,
     disable the task first (`Disable-ScheduledTask 'JobRadar Web'`), then end it.
   All four start through `conhost.exe --headless`, so no console window opens (closing one by accident would stop
   the phone inbox). If conhost is missing the script warns and the tasks open a window; leave it open. See "Where
   the logs are" below for what the hidden windows would have shown.
   The script warns if the PC sleeps on AC power, because a sleeping PC skips the scheduled runs. Set it to never sleep
   when plugged in: `powercfg /change standby-timeout-ac 0`. `-TailnetHost` adds that exact host to `AllowedHosts`
   (a plain host name; `*`, spaces and `;` are refused). Restart the Web task after changing it.
4. Claude: install the Desktop extension and register Claude Code as in docs/mcp.md.
5. Phone access over Tailscale: `tailscale serve --bg --https=443 http://127.0.0.1:5080`. The app itself listens only
   on `127.0.0.1`; Tailscale terminates HTTPS and forwards to it. Use `serve`, never
   `tailscale funnel`, which would put the site on the public internet. Open `https://<host>.ts.net` on the phone.

## Where the logs are

The tasks have no window, so read their output here instead (the backup task deletes these logs after 30 days):

- Morning run: `%LOCALAPPDATA%\job-radar\logs\morning-<date>.log` (every try of the day is appended).
- Nightly run: `%LOCALAPPDATA%\job-radar\logs\nightly-<date>.log` (every run of the day is appended).
- A run Claude started (`start_run`): `%LOCALAPPDATA%\job-radar\logs\run-now-<timestamp>.log`.
- Backup: `%LOCALAPPDATA%\job-radar\logs\backup-<date>.log`; a failed backup ends with a "Backup failed" line.
  The app header shows the last successful backup and turns it into a warning when there is none or it is more
  than 2 days old.
- Web app: warnings, errors and a crash at start go to Event Viewer, Windows Logs, Application (source
  `.NET Runtime`). To watch everything it prints, stop the JobRadar Web task (`Stop-ScheduledTask 'JobRadar Web'`),
  run `%LOCALAPPDATA%\job-radar\app\api\JobRadar.Api.exe` in a terminal from the `api` folder, and start the task
  again when done.

Under `conhost --headless` Task Scheduler's "Last Run Result" is always 0 (conhost does not pass the exit code on),
so check the logs above, not that column.

## Backups and the restore drill

Each backup folder holds the exported data (see docs/backup-restore.md); the login tables are not in it. Before a
migrate, restore or renormalize on the live database, quit Claude Desktop and Claude Code (or accept that their
tracker tools return errors until the database is back): the MCP program writes to the database. Once a
month, prove a backup works: restore the newest folder into a scratch database following docs/backup-restore.md,
start the app against it, sign in (create the user again, as after any restore) and open a few jobs and
applications. Delete the scratch database afterwards. Copy the backup folder to a second disk or cloud drive too;
a backup on the same disk does not survive the disk.

## Uninstall

`scripts\install-tasks.ps1 -Uninstall` removes the four tasks and nothing else. Remove the Claude Desktop extension
in Settings, Extensions and run `claude mcp remove --scope user job-radar`. Delete
`%LOCALAPPDATA%\job-radar\app` to remove the published files; the database, backups and logs are not touched.

## Troubleshooting

- **Signed in, but every page goes back to the login.** The session cookie is `Secure`, so the browser keeps it only
  over HTTPS. Open the app through `https://<host>.ts.net`, not `http://127.0.0.1:5080`. For local development only,
  start the API with `--Web:InsecureCookiesForLocalDev=true`.
- **"Bad Request - Invalid Hostname".** The host name is not in `AllowedHosts`. Run `install-tasks.ps1` again with
  `-TailnetHost <host>.ts.net` (or add the exact name to `AllowedHosts` in `api\appsettings.json`), then restart the
  JobRadar Web task.
- **The app does not start.** Look at the error in Event Viewer (see "Where the logs are"), or run
  `JobRadar.Api.exe` in a terminal to see it: "No connection string" means
  `ConnectionStrings:JobRadar` is missing from user secrets, `JOBRADAR_ConnectionStrings__JobRadar` or
  `api\appsettings.json`; a binding error means `Web:Url` is not a loopback address.
- **"User name or password was not accepted."** After 5 wrong passwords the login is locked for 15 minutes.
  Forgot the password: see above (`user set-password` also lifts the lock).
- **Everyone is signed out after a restart.** The cookie keys live in `Web:KeysPath` (default
  `%LOCALAPPDATA%\job-radar\keys`), protected for the Windows user. Deleting that folder, or running the app as
  another user, ends every session; sign in again.
- **`start_run` refuses.** See "Starting a run" in docs/mcp.md. A run's output is in
  `%LOCALAPPDATA%\job-radar\logs\run-now-<timestamp>.log`.
- **The smoke test fails before the browser starts.** `sqlcmd` missing from PATH, LocalDB not installed, or port 5081
  in use. The setup prints the step that failed; the API log is `web/e2e/.out/api.log`.
