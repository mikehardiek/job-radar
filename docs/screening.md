# AI screening

Screening has three parts, each a separate model call on a posting's stored description:

1. **The role check** asks what kind of job the posting is.
2. **The facts reads** (requests A and B) extract pay, location, languages and other facts, each with a quote.
3. **The second checks** (also called verifiers) ask one narrow question before a removal, without showing the first
   answer.

A posting whose role family is on the profile's remove list (`roles.removeFamilies`), with a quote found in the posting,
gets a second check: "does this job mostly write code?" It can be removed as "not a software role" only when that check
does not find that it mostly writes code, with a quote found in the text. A listed family whose jobs do write code
cannot be confirmed that way; it is removed on the role answer alone (see [profile.md](profile.md#roles)). When the data
cannot tell, the job is kept and flagged.

Contents: [The API key](#the-api-key) · [Commands](#commands) · [Full screening](#full-screening) ·
[Prune rules](#prune-rules) · [Inside `jobradar run`](#inside-jobradar-run) ·
[Ranked jobs and the report](#ranked-jobs-and-the-report) · [Pay](#pay) ·
[The spend cap and budget](#the-spend-cap-and-budget) · [Failed calls](#failed-calls) ·
[Shadow and the remove list](#shadow-and-the-remove-list) · [Role outcomes](#role-outcomes) · [Eval](#eval) ·
[Prefilter audit](#prefilter-audit) · [Settings](#settings)

Every answer is stored as a `Screenings` row the moment it returns. Verdicts are never written by the model call: each
prefilter pass rebuilds the AI part of every verdict from the stored rows and the current profile. So a profile change
(the remove list or the shadow switch) takes effect on the next pass without a new API call (see `screen apply` below
for when that pass happens).

## The API key

The key is read, in this order, from configuration `Anthropic:ApiKey` (user secrets or appsettings), then the
`ANTHROPIC_API_KEY` environment variable of the process, then the same variable in the user environment. It is never
printed, logged or stored by Job Radar.

User secrets (recommended), from the repository root:

```
dotnet user-secrets set Anthropic:ApiKey <your key> --project src/JobRadar.Worker
```

Or a user environment variable (PowerShell):

```
[Environment]::SetEnvironmentVariable('ANTHROPIC_API_KEY', '<your key>', 'User')
```

Without a key, `screen role`, `screen facts` and `screen rules` exit 1 with a message naming both places, and `run` (with screening
enabled) prints one line and goes on without screening. `screen apply` and `screen recheck` never need a key.

## Commands

```
jobradar screen role [--max <n>] [--max-usd <amount>]
```

Gives a role check to open jobs that the prefilter kept, that have a stored description and that have no stored answer
yet for the current prompt, model and description, then the second check to jobs that need one, then runs one
prefilter pass on stored data. Each pass takes its jobs newest first, and `--max n` caps every pass (the role checks and
the second checks) at `n` jobs, counted after the jobs that need no call are left out. It takes the run lock (when a run is in
progress it exits 1 with "another run is in progress") and records an `on_demand` Runs row with no snapshot, so it is
never part of the guard history. It prints:

```
screen role: <n> role checks, <n> second checks, <n> fact reads, <n> rule checks, <n> rechecked, <n> failed, <n> left for the cap, <n> without description, $<spent>
screen role: role outcomes: ...; fact outcomes: ...
```

and `stopped after repeated API errors` when `MaxConsecutiveErrors` calls in a row failed. It prints
`<kind> calls stopped after repeated API errors` (the kind is `role`, `verify`, `screen_a`, `screen_b` or
`verify:<rule>` for a prune rule's second checks) when
`MaxConsecutiveErrors` calls of that kind in a row failed while other kinds kept answering, and
`<kind> calls stopped after repeated request rejections` when the API rejected 3 requests of that kind (400, 413 or 422)
before any call of that kind returned an answer. Either way that kind makes no more calls in the run and the other
kinds go on (see [Failed calls](#failed-calls)). It also
prints `a database write failed during the run; the jobs after it are left for the next run` when storing a result
failed: no new call starts after that, the calls already running finish, and every result is tried once more before
the command ends (it fails only if a result still cannot be stored). Any other unexpected error while screening one job
works the same way: no new call starts, the calls already running finish and their results are stored, and then the
screening fails. A call
that still fails after its retries is stored and retried by a later run. The summary line (the first line above) is
printed whenever the screening ran, also when the screening or the command then fails, so the money spent is shown.
The one exception is a run you cancel (Ctrl+C), which prints no summary line. Exit 0, 1 when busy, without a key, with an
unpriced model (below) or with a bad option, 2 on an unexpected failure, and 3 when the command finished but the
screening stopped early on API errors or rejections (any of the three "stopped after" lines above), so a script can tell
a run that screened nothing from a good one. Unlike `run`, a screening failure here is the command's failure: the prefilter pass still runs and
commits, the error is recorded as `screeningError` in the run's counts, `screening failed: <message>` is written to the
error output and the exit code is 2. (A failed API call is not a screening failure: it is stored and retried, and the
command exits 3 only when such failures stopped the screening.)

**Unpriced models.** Screening calls run only with a model in the price table (today only `claude-haiku-5-5`). With
another `Screening:Model`, `screen role`, `screen facts`, `screen rules` and `eval role` exit 1 with
`No prices for model '<id>'; screening runs only with a priced model.` before any key or adapter is used, and `run`
prints `screening skipped: No prices for model '<id>'; screening runs only with a priced model.` and goes on to ingest.
`screen recheck` and `screen apply` make no call and need no price.

```
jobradar screen facts [--max <n>] [--max-usd <amount>]
```

The facts reads (see [Full screening](#full-screening)), with the same options, summary line and exit codes as
`screen role`. It reads facts only for jobs whose stored role outcome allows it, so run `screen role` first (a job with
no role answer yet is not read). It first rechecks stored fact answers (below), which needs no call. `--max n` counts
jobs here, not calls: a job needs up to two calls (A and B), and "left for the cap" counts jobs. When the cap stops a
run, a job with one of A and B read and the other not is picked first by the next run. With `Concurrency` 1 a capped run
finishes the job it started before it starts another; with more, up to `Concurrency` jobs can be left partly read.

```
jobradar screen rules [--rule <name>] [--max <n>] [--max-usd <amount>]
```

The blind second checks of the prune rules, with the same summary line, exit codes and unpriced-model refusal as
`screen facts`. It first rechecks the stored checks (below, no call), then picks the jobs whose role outcome is `pass` or
`flaggedUnsure` and that have a pending rule (a candidate with no stored second check that counts for it and attempts
left), whether the rule is enforcing or in shadow and whatever the other fact kind's state, newest first. `--max n` counts
jobs, not calls: each picked job gets one call for each of its pending rules. `--rule <name>` limits it to one rule; a
name that is not a prune rule, or a rule not in the stored profile's `prune.rules`, exits 1 with a message before any
call. A rule's calls have their own stop state (`verify:<rule>`), so one rule's rejections or errors stop only that
rule. The summary line counts them as `rule checks`. A job whose only stale state was a check-version bump is never
called again: the recheck brings its stored second check up to date first.

```
jobradar screen recheck
```

Recomputes, with no API call, no key and no price check, the quote checks of every stored fact answer of the current
key whose checks are missing, not JSON or made by another check version, from the stored answer and the current posting
text; then rebuilds each job's prune candidates from those checks and recomputes the checks of every stored rule second
check whose checks are of another version or failed, but only when it was asked about exactly the current candidate
(the same fact row, candidate key, quote, subject and branch). A second check about another candidate is left alone: it
no longer counts, so the rule is pending again and the next `screen rules` asks again. The rows that need work are picked
in SQL by their stored version, so the recheck is free and quick once every row is current. Then it runs one prefilter
pass. Prints `screen recheck: <n> rechecked` (with `, <m> left unread (checks failed)` when some rows' checks threw)
when the recheck finished (not when it failed), then the outcome line.

The same recheck runs, under the run lock, before every prefilter pass: in `run` (stage B of a new snapshot, the
transaction that merges the jobs, see [ingest](ingest.md); the
prefilter-only pass of an already processed one, the pass after the Workday lookup and the pass after the screening),
in `workday lookup` and in every `screen` command, whether or not screening is enabled, priced or has a key. So an
upgrade that changes the check version never makes a read job look unread or move a removed job back to pending; this
command only applies a new check version without anything else.

```
jobradar screen apply
```

Runs one prefilter pass on stored data under the run lock, with no API call. Stored outcomes are re-applied by every
prefilter pass: a `jobradar run` that ingests a new snapshot (or an on-demand one that re-runs the prefilter on an
already processed snapshot), `jobradar workday lookup`, `jobradar screen role`, `jobradar screen facts`, `jobradar screen rules`,
`jobradar screen recheck` and `jobradar screen apply`. A scheduled
run that finds no new snapshot does not apply them. So after changing `rules.enabled` or `roles.removeFamilies`
without a new snapshot, run `jobradar screen apply`. `jobradar profile seed` prints a line
suggesting it when the seeded profile's `roles` or `rules` section differs from the stored one.

```
jobradar eval role --file <path> [--max-usd <amount>] [--out <path>]
```

Measures the role check on labeled postings; the only database write is its spend (the stored profile is read, for its remove
list). The file has one JSON object per line: `id`, `title`, `company`, `location` (or null), `description` and
`expected` (`keep` or `remove`). Each posting goes through the same role check and, when it needs one, the second check,
and the outcome is decided as if the remove rule were live. The report is a markdown table with one row per case (family,
whether the quote was found in the posting, the second check answer, outcome, expected, mismatch), written to `--out` or
standard output, and ends with:

```
false removals: <n>, missed removals: <n>, not checked: <n>, $<spent>
```

A false removal is a `keep` case that would be removed. A case whose call failed, whose answer was invalid or that the
cap left alone is "not checked". Exit 0 when there are no false removals and nothing is unchecked, 4 otherwise, 1 for a bad
option, a bad file, no key, an `--out` path that cannot be written (checked before any call) or a held run lock. The cap
is `--max-usd` or `Screening:MaxRunUsd`, lowered to what is left of the daily and monthly budget; the spend is recorded in
`EvalSpend`, so the budget counts it.

## Full screening

Jobs whose role outcome is `pass` or `flaggedUnsure` get two more reads of the stored description: request A (the
header facts: location options, pay, pay extras, clearance, employer type, contract or W2, seniority, OTE, travel) and request B
(languages, infrastructure-as-code years, cloud, agents, security domain, enterprise platforms, staff scope, mentoring,
devrel, stack hits and a few more). Jobs in `wouldRemove` or `needsVerifier` are skipped.

- **Pay in request A.** Each salary item has `min` and `max` (one figure fills both, an open end is null), a `bound`
  (`range`, `exact`, `minimum` for "starting at", `maximum` for "up to"), a period (`year`, `hour`, `week`, `month` or
  `unknown`), a kind and its places. `compensation_extras` lists bonus, sign-on bonus, commission and equity with their
  percent or amount when stated; a bare "competitive bonus" counts, "bonus points" for a skill does not. An extra is shown
  only when its quote verifies (`compensation_extras[i]`).
- **The stack list.** Request B's user turn carries the profile's stack names, sorted and joined with `, `. Aliases are
  never sent and are free to change: a changed alias re-reads nothing. A changed name changes B's prompt version, so
  every job is re-read by B only (A is kept).
- **Long postings.** At most 60,000 characters of description are sent, then `[Description truncated]`. The quote checks
  use the same text, and the job gets the flag `description truncated`.
- **Quotes.** Each positive fact must quote the posting. Fact quotes need at least 2 words after normalization; stack hit
  and `location_options` quotes need 1 (they quote short fields, and the term check also applies); role quotes need 3.
- **Where a quote sits.** Besides `quote_ok`, each verified quote of `languages_required[i]`,
  `iac_years_required`, `cloud`, `clearance`, `agent_requirement`, `security_domain_required`,
  `enterprise_platform_years_required[i]`, `stack_hits[i]` and `seniority_fit` gets stored checks, all computed from the
  posting text with no API call:
  - `section`: the class of the nearest recognized heading above the quote (`required`, `preferred`, `neutral`, or
    `unknown` with no heading). Headings are Markdown headings, wholly bold lines, short lines ending in `:`, long lead-in
    lines ending in `:` that hold a preferred phrase, bare lines such as "Nice to Have", and plain short lines (at most 60
    characters, not a list item, no closing `:`, `.`, `!` or `?`) that hold a preferred phrase, such as "Preferred
    Qualifications" or "Bonus Points" (a list item such as "- Python preferred" is left to `preference_near`). The
    preferred list is matched at
    the start of a word ("nice to haves", "preferred", "desirable") and wins over a required word in the same heading. A
    heading that matches no list is skipped.
  - `in_description`: some occurrence of the quote is in the description, not in the ATS header lines (the title, for one).
  - `preference_near`: the quote's own line (its sentence, when the line is over 300 characters) holds a preferred phrase
    ("3+ years preferred", "a plus", "Preferred:").
  - `alternatives` (languages, cloud and platform only): words such as "or", "similar", "such as", "like" or "e.g." within
    80 characters of the quote; for a language, also a second language from a fixed list; for a cloud or platform, also
    "other", "any", "etc" and "a major".

  A quote found more than once takes the preferred section if any occurrence is preferred, and a flag is true if any
  occurrence says so. A regex timeout omits the key's `section` and sets `preference_near` and `alternatives` true.
  `FactChecks.Version` is the one text-check version: it moves with any change to the quote normalizing, `Find`, the term
  check, the section or alternatives lists, the posting block layout or the item-selection rules. A stored check of another
  version is recomputed with no API call.
- **Cloud.** The cloud fact names no preferred cloud: `aws_only_required`, `specific_clouds` (with the clouds named),
  `cloud_agnostic`, `not_mentioned` or `unknown`.
- **Facts never remove a job by themselves.** They add flags and, for a profile with active prune rules, rule candidates;
  a job is removed only by a rule's agreeing second check (see [Prune rules](#prune-rules)).

### What the states mean

| State | Meaning |
|---|---|
| `kept` | screened, nothing needs a look; carries only informational flags, and none says "read it" |
| `flagged` | needs a look (`role unsure, read it`, `facts not read, read it`, or a would-remove flag) |
| `not_screened` | the AI has not read the job yet |

### Flags

Flags are stable text: they never contain a count, an age, a cost or a quote.

| Flag | Meaning |
|---|---|
| `role unsure, read it` | the role answers disagree or a role quote is not in the text, or the second check ran out of attempts |
| `role not checked, read it` | no usable role answer after the attempts, or the stored role answer no longer parses; the job goes on to facts |
| `would remove: not a software role: <family>` | shadow removal (see below) |
| `would remove: <reason>` | shadow removal by a prune rule, with the rule's fixed reason (see [Prune rules](#prune-rules)) |
| `<rule label> unsure, read it` | a prune rule's second check is unclear or ran out of attempts (for example `language unsure, read it`, `iac years unsure, read it`) |
| `<Name> required alongside` | a `languages.primary` language is required but is not the main language, or another language or stack item is required beside it; the job is kept |
| `<Name> required, alternative nearby` | a listed language, cloud or platform would be a candidate, but the quote offers an alternative nearby; the job is kept |
| `<Name> primary` | the main language is one of `languages.flagPrimary` |
| `listed as preferred` | a fact that would be a candidate of an active rule sits in a preferred section or says it is preferred (once per job) |
| `on site in home metro` | the `location` rule is active and its request A answer is fields-current: a work arrangement is on site or hybrid in the home metro (verified quote) and none is eligible; never a removal (on-site days are your call) |
| `pay not in USD` | the `salary` rule is active, the prefilter could not decide pay and request A's pay (fields-current) reads in another currency |
| `salary: local range unclear` | from the `salary` rule (same conditions): request A's pay cannot be read (a period that cannot be read, figures that are not a plausible yearly pay); the prefilter adds the same flag for description pay |
| `may need a credential` | the posting names a credential the candidate may lack, with a verified quote; needs no active rule and changes no state |
| `description cut, rules not applied` | the posting was truncated and the profile has active prune rules; a truncated posting never gives a candidate |
| `agency, client not named` | an agency posting that does not name its client |
| `reposting account` | a reposting account |
| `clearance sponsored` | a clearance that the employer sponsors |
| `contract or W2` | a contract or W2 role |
| `heavy travel` | heavy travel |
| `pay is OTE` | the quoted pay is on-target earnings, not base |
| `staff-level` | a staff-level or higher role |
| `mostly mentoring` | mostly mentoring |
| `devrel` | developer relations |
| `org-wide scope` | org-wide technical direction |
| `unverified: <flag>` | the fact is positive but its quote was not found in the text, so the flag itself is not set |
| `description truncated` | the posting was cut before sending |
| `facts partly read` | one of A and B is stored and the other is not read yet (the job stays `kept`) |
| `AI read failed, will retry` | A or B has no answer yet and a counted failed call, with attempts left: the next run retries it (a note; the job stays `kept`) |
| `facts not read, read it` | A or B ran out of attempts, its stored answer no longer parses, or its stored checks were made by another check version and no recheck has run yet (every prefilter pass rechecks first) (the job is `flagged`, and the other kind's flags are kept) |

### Failed and exhausted reads

A failed read is retried by a later run until `MaxAttempts` counted failures; meanwhile the job carries the note
`AI read failed, will retry`. After that it is exhausted: the job is flagged `facts not read, read it` and is never
removed for it. When the data cannot tell, the job is kept and flagged.

## Prune rules

Twelve rules read the stored facts and remove a job whose posting states a hard requirement the profile rules out, or
whose work arrangements or pay the profile rules out. They are `language`, `iac_years`, `cloud`, `clearance`,
`agents_product`, `security_domain`, `enterprise_platform`, `seniority`, `location`, `location_unstated`, `salary` and
`travel`. They run on jobs whose role outcome is `pass` or `flaggedUnsure`.

**What a rule needs.** A rule runs only when the profile turns it on: it is listed in `prune.rules` (see
[docs/profile.md](profile.md#prune)), and the lists it works from exist. `language` needs `prune.languages.required` or
`prune.languages.primary`, `cloud` needs `prune.clouds.pruneWhenOnly`, `enterprise_platform` needs `prune.platforms`;
`location` needs at least one `metro.places` entry; the other rules need no list. With no `prune` section no rule is
active.

**Candidates cost nothing.** A candidate is built from the stored facts and their stored checks, with no API call, so
changing a prune list recomputes every candidate on the next prefilter pass. A fact becomes a candidate only when its
quote was found in the posting text, lies in the description (not only in the ATS header lines; `location` and `salary`
read the header too, which the fields hash covers; `travel` reads request A's `travel_heavy`, which has no section check), is not in a preferred
section and does not say it is preferred inline, and the posting was not truncated. An `unknown` or `unclear` answer
never makes a candidate. A job has at most one candidate per rule: the first qualifying item. The examples use generic
names.

| Rule | A candidate when | Reason (and removal reason) |
|---|---|---|
| `language` | a hard-required language with no accepted equivalent and no alternative nearby, in a required section, or one of a closed list of two or more languages, none in `languages.known`, in a duty (responsibilities). Required branch: it is in `languages.required` (for example `Fortran`). Primary branch: it is in `languages.primary` (for example `COBOL`), is the main language, and nothing is required beside it (no other required language, no other stack hit that is not preferred) | `requires <Name>` |
| `iac_years` | years of infrastructure as code are required of a named tool, in a required section; the quote has a digit, is not an example ("such as", "like", "e.g.", "or similar") and does not count general software experience | `requires years of infrastructure as code` |
| `cloud` | the required clouds are all in `clouds.pruneWhenOnly` (for example `ExampleCloud`), in a required section, with no alternative nearby | `requires <Names>` (the matched item names joined with ` or `) |
| `clearance` | an active clearance is required to be held, not preferred, and its sentence does not say it can be obtained, sponsored or is only eligibility | `requires an active clearance` |
| `agents_product` | agents are the product and a named agent framework is required, in a required section | `agents are the product` |
| `security_domain` | security specialist experience is required, in a required section | `requires security specialist experience` |
| `enterprise_platform` | experience with a platform in `platforms` (for example `ExamplePlatform`) is required, in a required section, with no alternative nearby; a number of years is not needed | `requires <Name> years`, or `requires <Name> experience` when no years are stated |
| `seniority` | the role is junior or manager level, with a verified quote | `junior role` or `manager role` |
| `location` | every work arrangement request A reports (`location_options`) has a verified quote (one word suffices) and is ineligible, and the prefilter's structured group location (`Verdicts.GroupLocation`, the best class among all open members of the posting group) is `ineligible` or `ambiguous` (no member has an eligible structured location, so the verified facts and the second check decide). A member's class reads only its structured location and labels: a remote entry is `eligible` only when it is US-wide (`Remote`, `Remote - US`, `United States (Remote)`) or names the home state (any US state or US place when none is set); one that names a non-US place, an unrecognized city or another state is `ambiguous`, and a remote listing whose location scope leaves out the home state is `ineligible`. Code maps each arrangement with the profile's metro and home state: remote is ineligible only when the home state is excluded or the allowed states leave it out, or, when neither list names a state, when its quote with the profile's remote terms and label words taken out names only US states and not the home state (`Location: Remote - DC`, `Wisconsin Remote`; a state named for another reason, such as travel or headquarters, a state offered as an alternative to remote (`New York or Remote`, `Remote / Texas`), a city with its state (`Remote - Austin, TX`) and the bare `OK` (`Remote OK`) do not count); on site or hybrid is ineligible only when no place is in the metro; a non-US country is ineligible; an unknown kind, no places or a place the metro check cannot tell keeps the job. The quote is the arrangements' quotes joined with ` \| ` | `location not eligible` |
| `salary` | the prefilter could not decide pay (`Verdicts.PayBasis` is `open` or `multiple`: no member of the posting group has pay the salary rules can judge), and request A's verified salary items give USD base pay through the pay resolver (see [Pay](#pay) below; when the summary said "Multiple Ranges" or similar, only a range chosen by a place counts). Items whose quote did not verify are dropped first. Also when the prefilter decided the group but the job's full pay (board, text and AI) comes from the AI, such as a range the AI read at a metro place. On-target earnings, another currency or pay that cannot be read keeps the job | `pay below floor` (yearly top below `salary.floorUsd`) or `pay above max bottom` (yearly bottom at or above `salary.maxBottomUsd`, when set; never for "up to X") |
| `location_unstated` | the prefilter kept the job with no location signal (a `cannot tell:` flag that is not a metro place named without its state, nor the metro check's timeout), the group's structured location (`Verdicts.GroupLocation`) is `ambiguous` or `ineligible`, and request A's read lists no work arrangement at all (`location_options` is empty). An arrangement that is stated, however unclear, keeps the job. Decided in code with no second check: enforcing removes, shadow flags `would remove: location not stated`. A request A answer read under other ATS fields needs a re-read first, as for the other field rules | `location not stated` |
| `travel` | request A's `travel_heavy` is `yes` with a verified quote (the same condition as the rank's `heavy travel` penalty and flag; the fact has no section, description or preference check) | `requires heavy travel` |

Rules are evaluated in the table's order, which is also the order for picking a removal reason.

**Flags that do not remove.** `<Name> required alongside` and `<Name> primary` (see [Flags](#flags)) keep a job a
primary-branch rule would have removed, or only mark a main language from `languages.flagPrimary`;
`<Name> required, alternative nearby` keeps a job whose requirement offers an alternative; `listed as preferred` marks a
fact moved out of the rules by its section or an inline preference.

**The second check.** A candidate is removed only when a blind second call agrees. For each (job, rule) one call
(`verify:<rule>` in the stop state, counted as `rule checks`) sees only the posting and the rule's question, never the
first answer, and is asked to look for reasons the requirement is not hard. Code, not the model, then compares its answer
and quote with the exact candidate it was asked about and stores that comparison and the check versions, so a stored
second check counts only for that same candidate. The judgment is:

- `Agree`: the answer confirms the requirement (required, no alternative accepted, years that apply to the tool or
  platform, the clearance held, and so on), its quote is found in the text, near the candidate's quote (`seniority` and
  `security_domain` are exempt from that test; for `cloud` a quote elsewhere also counts when it sits in a required section with no preference
  phrase near it), and the check versions are current. For `clearance`, `agents_product` and `security_domain` the
  verifier's quote must also not sit in a preferred section or beside a preferred phrase; the other rules rely on the
  quote being near the candidate's, whose own section and preference were checked when it became a candidate. For a
  primary-branch `language` candidate the verifier must also name the language as the main one. For `cloud` the
  verifier must also rate the requirement `core` (central to the job, deep hands-on expertise demanded of the cloud
  itself; a cloud listed among other technologies under one shared "strong expertise with" lead-in is `working`, and years or strong words about other work done on the cloud, such as backend development on it, are `unclear`); `working` or
  `basic` disagrees and `unclear` is unclear. A cloud from `clouds.keepWhenNamed` named anywhere in the description
  (not the ATS header) disagrees once the quote and text checks pass (a failed check, an unverified quote or an unparseable answer is still unclear); a regex timeout in that check counts as named. For `enterprise_platform` the verifier's platform must be the listed name or an alias, or a longer product name that holds one as a whole term ("ExamplePlatform Integration Suite"); an answer joining several platforms with `/`, `,`, `&`, "or" or "and" is unclear.
- `Disagree`: a clear answer the other way with a verified quote (the requirement is not required, an alternative is
  accepted, or another language is also required beside a primary one). The quote may sit anywhere in the posting, not
  only near the candidate's (a verifier that disagrees usually quotes the contrary text, such as an "or equivalent"
  line). The job is kept with no flag.
- `Unclear`: unclear values, an unverified quote, or failed or missing checks. The job is kept and flagged
  `<rule label> unsure, read it`.
- `location` and `salary` are judged by the same code that built the candidate, from the profile's metro, home state,
  floor and max bottom; the second check's prompt names none of them. The location check lists every work arrangement,
  arguing for remote work or more places; the salary check lists every pay range, looking for signs a range is not base
  pay or does not apply everywhere. Every item's quote must verify (one word for an arrangement, two for a range); the
  quotes may come from several lines and from the ATS header, so the same-span test does not apply. `location` agrees
  when every arrangement is ineligible, disagrees when one is eligible or on site in the home metro, and is unclear
  otherwise. `salary` reads its ranges the way request A's are read (prompt version `verify-salary-v2`, with `bound` and
  `week`) and agrees when the resolved pay is on the candidate's side of the limit (chosen by a place when the posting
  lists multiple ranges; never a full span then, or beside on-target earnings), disagrees when it is on the other side or
  the range at those places is on-target earnings, and is unclear otherwise (also for `pay above max bottom` when no max
  bottom is set, or when the pay is "up to X", which shows no bottom).
  A changed floor or max bottom rejudges the stored check with no call, and a second check counts only under the ATS
  fields it was asked with.
- `travel` asks whether the role requires frequent or heavy travel (roughly 25% of the time or more, or regular
  overnight trips) and how much (prompt version `verify-travel-v1`). It agrees when the answer is `heavy_required`,
  disagrees when the travel is `light`, `optional` or `none`, and is unclear otherwise. Its quote must be near the
  candidate's, as for the other requirement rules.

A candidate with no counting second check and attempts left is `pending`. A rule candidate's second check is asked again
when the candidate changes: for example `profile seed` changed the stack names, so B is read again and the new candidate
has a different identity. A stored check for another candidate is never reused, but reverting a profile edit reuses an
older matching check.

**Outcomes per rule.**

| Outcome (`ruleOutcomes` key) | Meaning |
|---|---|
| `pending` | a candidate with no counting second check and attempts left |
| `needsReread` | a field rule's candidate whose request A answer was read under other ATS fields (or has no fields hash); acts like `pending` until A is read again |
| `unsure` | the second check is `Unclear` or attempts ran out; kept and flagged `<rule label> unsure, read it` |
| `kept` | the second check disagrees; kept with no flag |
| `wouldRemove` | the second check agrees and the rule is not in `rules.enabled`; kept and flagged `would remove: <reason>` |
| `removed` | the second check agrees and the rule is in `rules.enabled`; removed with `RemovedBy` set to the rule name |

Combining: the role outcome comes first. Then the first enforcing rule (in rule order) that is `removed` removes the job.
Otherwise a job with an enforcing rule `pending` or `needsReread` is `pending_recheck`, and such a shadow rule changes no state.
Otherwise the job is `flagged` when any rule is `unsure` or `wouldRemove`, and `kept` when not. The outcome line prints
`rules: <n> pending, <n> need a re-read, <n> unsure (flagged), <n> would remove (flagged), <n> removed`, summed over the rules (per rule in
`ruleOutcomes`).

**Rollout.** Every rule starts in shadow: it makes second checks and flags `would remove: <reason>`, and removes nothing.
Whether a rule becomes enforcing is your choice: read its would-removes first, then add it to `rules.enabled` in the
profile (it must already be in `prune.rules`). After changing the profile, run `jobradar screen apply`; no API call is
made. Activate rules a few at a time, and pilot each with a small run, for example
`jobradar screen rules --rule language --max 20`, reading the flagged jobs before a full run. Do not use `run` while a
newly active rule has not been piloted.

**The ATS fields and re-reads.** The field rules (`seniority`, `location` and `salary`) read request A facts that can
come from the ATS header lines (title, locations, workplace, salary), which the description hash does not cover. So
every stored call also stores `FieldsHash`: the first 16 hex characters of the SHA-256 of the `[ATS fields]` lines the
model saw (the description does not affect it). A request A answer is *fields-current* when its hash equals the hash of
the job's current fields.

- A field rule's candidate from an answer that is not fields-current (the fields changed since, or the row was stored
  before the hash existed and has none) is `need a re-read`: no second check counts, no flag is added and nothing is
  removed. An enforcing rule makes the job `pending_recheck`; a shadow rule changes nothing. Stored rows are never
  re-read in bulk, and rows without a hash are not backfilled.
- The facts pass (`run`, `screen facts`) reads request A again only for a job with a `need a re-read` outcome of an
  active field rule, whose role outcome allows facts and which no enforcing rule already removes, through the same spend
  cap and newest-first order as the jobs missing A or B. Failed re-reads count from the stale row on; after
  `Screening:MaxAttempts` of them the rule is unsure (`<rule> unsure, read it`) and no more re-reads are made.
- A second check of a field rule counts only when it was stored under the current fields hash; one stored under other
  fields counts for nothing and uses no attempt.
- `screen apply` (free) prints the count in its outcome line (`<n> need a re-read`). A re-read costs about one request
  A call (an estimate of $0.0005 per job). A re-read gives A a new row, so a stored `clearance` second check of that job
  is asked again once. The rules that read only the description (the request B rules and `clearance`) ignore the hash.

**The recheck and the check version.** The text checks (the quote's section, whether it lies in the description, the
inline preference, the alternatives and the sentence words) are computed from the posting text and stored with the
answer under `FactChecks.Version`, which is also stored on every second check. It moves with any change to
the quote normalizing, `Find`, the term check or the same-span test (`QuoteCheck`), the section lists
(`PostingSections`), the alternatives lists (`Alternatives`), the posting block layout (`PostingBlock.Build`) or the
item-selection rules. A change to the header layout of `PostingBlock.Build` also changes every `FieldsHash`, which sends
every field rule's candidate to `need a re-read`. A change only to the second check's own stored JSON or its judgment inputs moves
`VerifyChecks.CurrentVersion` instead. A stored check of another version is recomputed for free before every override
rebuild (see `screen recheck` above): fact rows first, then candidates, then second checks that were asked about the
same candidate. A fact row whose checks throw is left as it is (it reads as not read, so the job is flagged, never
removed), counted as left unread in the output, and the other rows go on. Any other recheck failure (a database error,
say) fails the step it runs in: in `run`, a failure while merging a new snapshot (stage B) leaves the work for the next
run to retry, and a failure after the paid screening step still records that step's counts (and the money spent) in the
run, then fails.

## Inside `jobradar run`

With `Screening:Enabled` true and a key available, a run that ingested a new snapshot runs the full screening (the role
check, the second check, the rules pass, the facts reads and the rules pass again for the jobs read just now, so a
facts backlog cannot hold back the rules) under the run lock after the Workday lookup, with the `MaxRunUsd` cap
shared by all of it, then one more prefilter pass on stored data. It prints the same summary line as `screen role`,
named `screening`. The run's `CountsJson` gets `screening` (the counts printed above, with `ruleCalls`, `spentUsd`,
`stoppedOnErrors`, `rejectedKinds`, `errorStoppedKinds` and `writerFaulted`; also written when the screening failed),
`prefilterAfterScreening` (the second pass, same shape as `prefilter`) and, when the step or that pass failed,
`screeningError`. The never-fail rule applies to `run`: a screening failure prints one line `screening failed: <message>`,
and the run keeps its state and exit code. A prefilter-only run on an already processed snapshot does not call the model.

Every prefilter entry in `CountsJson` (`prefilter`, `prefilterAfterLookup`, `prefilterAfterScreening`) has
`roleOutcomes` (jobs per outcome below, counting only jobs the prefilter kept in that pass), `factOutcomes` (`read`,
`partlyRead`, `notRead`, `notScreened`, counting only those jobs whose role outcome is `pass` or `flaggedUnsure`, the
ones that get facts) and `overridesUpdated` (verdict rows whose AI columns changed in that pass). The outcome line
prints the same fact counts as `<n> read, <n> partly read, <n> not read (flagged), <n> not screened`, so `not screened`
reaches 0 when every job that gets facts has been read. `ruleOutcomes` has one entry per prune rule name, each with
`pending`, `needsReread`, `unsure`, `kept`, `wouldRemove` and `removed` (rule outcomes over the same jobs as `factOutcomes`); the outcome
line prints them summed over the rules as `rules: <n> pending, <n> need a re-read, <n> unsure (flagged), <n> would remove (flagged), <n> removed`.
Each prefilter entry also has `ranked`: the verdict rows whose score columns changed in that pass.

## Ranked jobs and the report

Every prefilter pass scores the jobs that count as kept: `kept` or `flagged`, or `pending_recheck` while the role
passed (the job waits only on a prune rule's second check). A job waiting on the role's second check is "still
checking" and gets no score, nor does a removed or unscreened job. The score is the sum of the profile's rank weights
(see `rank` in [docs/profile.md](profile.md#rank)); it is stored in `Verdicts.Score` with its reasons in
`Verdicts.ScoreReasonsJson`. Age is measured against the latest snapshot time, so the same data always gives the same
score. A weight change is applied by `screen apply`, with no API call. A score never changes a state, a removal or a flag.

The same pass first writes each job's pay to `JobPay` (see [Pay](#pay) below); the rank reads it.

```powershell
jobradar report write --to <file> [--run <id>] [--top <n>]
```

`report write` writes a markdown report of a run (the latest when `--run` is not given): the counts per stage (from the
run's `CountsJson`, the last prefilter entry present), the spend of the run, the run day and the month against the
budget, the ranked jobs (score, then newer first, then job Id; at most `--top` rows, default `Report:Top`), the AI
removals grouped by rule with the reason and the quote that decided them, the removals on agency postings in their own
lower-confidence section, and the prefilter audit. It takes the run lock (exit 1 with `another run is in progress` when
it is held) and makes no API call; two reports on the same data are identical. A folder that does not exist, or no run
at all, gives exit 1.

With `Report:Path` set, `run` writes the same report to that file as its last step. A failure there is recorded as
`reportError` in the run's `CountsJson` and never changes the run's state or exit code. Keep the path outside the repo.

| Key | Default | Meaning |
|---|---|---|
| `Report:Path` | empty | where `run` writes the report; empty writes none |
| `Report:Top` | 200 | the ranked rows shown |

## Pay

One resolver (`JobRadar.Core/Pay`) reads a job's pay for the salary step, the `salary` rule and its second check, the rank
and the inbox. Every job gets a yearly lower and upper bound; a single figure is both.

- **Sources.** The board's salary fields (when they give no figure, the salary summary is read as pay: one range or
  figure, and nothing when it names other money; the board's currency field wins over the summary's), the description's
  pay ranges and single figures (the text facts), and request A's salary items whose quotes verified, from an answer read
  under the job's current ATS fields or written before fields were hashed. The same test gates every reader of request
  A's pay: the pay shown, the `salary` rule (an answer read under other fields needs a re-read first), its flags and the
  prefilter audit. The location and seniority rules still re-read an answer with no fields hash.
- **Board markers.** A summary with OTE, on-target earnings or commission makes the band on-target earnings (shown, never
  judged); a bonus percent ("+ 10% bonus") leaves it base pay with a bonus extra; any other marker ("Multiple Ranges")
  leaves it unreadable, and the inbox shows the summary text itself.
- **Periods.** An hour is 2,080 a year, a week 52, a month 12. A day, or a period that cannot be read, is not converted.
  A USD yearly amount must lie between 20,000 and 2,000,000 (the board's band is checked on its top); another
  currency has no such window.
- **Within a source**, the metro's range, else the home state's, else the catch-all, else the only range; when the local
  range cannot be told, the full span of the ranges, the lowest bottom to the highest top.
- **Between sources**: a range chosen by a metro or home-state place (the text's, then the AI's); else the board's
  usable band, unless the description lists two or more ranges; else the text's reading; else the AI's. When the text and
  the AI both read pay and differ beyond rounding, the pay is marked `sources differ` and spans both, unless a metro or
  home-state place chose it, which then stands.
- **Single figures from the text.** A pay that is only a single figure read from the description is shown but never
  decided by the salary step: the job neither keeps nor blocks its group and its pay basis stays open, so the `salary`
  rule and its second check make any removal.
- **Open ends.** "Starting at X" counts as X–X for both the floor and the max bottom; "up to X" is judged on the floor
  only.
- **Not judged.** Pay in another currency (no conversion; shown as `CAD 110k–140k` and flagged `pay not in USD`) and
  on-target earnings (shown as `OTE …`) are shown but never filtered. A bottom at or above `salary.ceilingUsd` is not
  judged either.

The same prefilter pass that ranks jobs writes the result to `JobPay`, one row per job with a verdict (status `ok`, `none`
or `unreadable` with the reason, the yearly bounds, currency, shape, kind, source, how the range was chosen, the pay as
stated, bonus, equity and extras), just before the rank. Every job with a verdict is recomputed, closed ones from their
stored fields, facts and latest request A answer. A currency that was not stated shows as "(currency unknown)". The rank counts a readable pay
(`JobPay.Status` `ok`) as "salary published". The inbox shows the pay line (for example `$120k–$150k + bonus 15%,
equity`, `from $135k`, `up to $150k`, `$103k–$171k (all locations)`), filters "Has pay" on a yearly pay, and the job page
lists the pay by the year, as stated, its basis, bonus, equity and the pay flags.

## The spend cap and budget

Each call reserves its worst-case cost (from the request's size and its output limit) before it is sent, and the real
cost is counted when it returns. When the cap cannot cover the next call, no further call is made in that run; the jobs
not called are counted as "left for the cap" and are picked up by a later run. The cap is `Screening:MaxRunUsd` for
`run` and the default for `screen role`, `screen facts` and `screen rules`; `--max-usd` overrides it for one command. Both take digits with an
optional decimal point, read the same in every culture (`0.50`); a sign, a comma or any other form is refused with
exit 1, so `0,5` is never read as 5. `--max-usd 0` makes no call.

Under that cap sits a daily and a monthly budget (`Screening:DailyBudgetUsd`, default 5.00, and
`Screening:MonthlyBudgetUsd`, default 30.00). "Spent" is the sum of `Screenings.CostUsd`, failed calls included, plus
`EvalSpend.CostUsd` (what `eval role` and the in-memory part of `eval screen` spent, since those calls store no row), since
the start of the run day (10:00 UTC; a call at 09:59 belongs to the day before) or since the first of the UTC month. At
the start of each screening command the cap becomes the smallest of the run's cap, what is left of the day's budget and
what is left of the month's, never below 0. It is read once, under the run lock, so two commands can never both spend
the same money. When the budget set the cap, the summary says so on its own line:
`budget: $<left> left of the <daily|monthly> budget, so the cap was $<cap>`. The run's `CountsJson` `screening` entry
records `capUsd` and `capLimit` (`run cap`, `daily budget` or `monthly budget`).

## Failed calls

**Retries are ours.** The SDK makes one attempt per call (`MaxRetries = 0`), and each attempt may take at most
`RequestTimeoutSeconds`. A 408, 409, 429 or 5xx is retried up to `TransportRetries` times, and any other failure that may
have been billed (below) at most once, within the same limit. The wait before retry k is 2^k seconds, or the response's
`retry-after` when longer, at most 30 seconds, plus up to half a second of jitter. Each retry reserves its worst case
again; a retry the cap cannot cover is not made.

**What a failed attempt costs.** Each attempt is charged against the cap:

- a call never sent (the request could not be built, or the connection was never made): nothing;
- a 4xx, or a 529 (overloaded): nothing, since a refused request is not billed;
- a failure that may have been billed, charged at the attempt's reservation: a 5xx other than 529 (an intermediary may
  have cut a request the API finished), or a request sent with no error status that then failed (a timeout, a dropped
  connection, a cut or unreadable body).

A stored row's cost is the sum over its attempts, so the stored costs add up to the printed spend.

**Which failures use an attempt.** Each request kind (`role`, `verify`, `screen_a`, `screen_b`) is tracked on its own
for the whole run, across its passes. A failed call uses one of the job's `MaxAttempts` only after a call of the same
kind in the same run returned an answer (`end_turn`, `max_tokens` or `refusal`). A bad key, an account block, a request
defect shared by every call of a kind, an outage or being offline therefore never uses up attempts, and an answer of
one kind never makes another kind's rejection count. Once the kind has had an answer, a 400, 413 or 422 and a failure
that may have been billed (other than a 5xx) use an attempt; a 401, 403, 408, 409, 429, 5xx or a call never sent never
does. One exception: a failure that may have been billed after a status below 400 (such as a 200 whose body could not
be read) uses an attempt even before the kind's first answer, because that status already shows the key, the account
and the request are fine. So a job whose answer can never be read is given up after `MaxAttempts` runs, even when it
is the only job of its kind.

A 400, 413 or 422 before the kind's first answer is stored without using an attempt. After 3 of them that kind starts
no new call in the run (the summary says `<kind> calls stopped after repeated request rejections`), and the other kinds
go on, so one job whose request is always rejected cannot stall the run. Every other failure counts toward
`MaxConsecutiveErrors` twice: once for the run, where any successful call resets the count and reaching it stops the
whole run, and once for its kind, where only a successful call of the same kind resets it and reaching it stops only
that kind (the summary says `<kind> calls stopped after repeated API errors`). So a kind that keeps failing stops even
while another kind answers between its failures.

A 401 or 403 is a refused key (invalid, expired or revoked, or not allowed), which every later call would get too: the
first one stops the whole run at once, and the screening fails with `the Anthropic API key was refused (HTTP 401): <the
API's words>`, which says how to set a new key. Like any screening failure it is recorded as `screeningError`, printed
as `screening failed: ...` (to the morning log for scheduled runs), and shown as the run's error by the connector's
`run_status`; `run` still exits 0, so the morning task does not retry the import, and `screen role`, `screen facts` and
`screen rules` exit 2.

## Shadow and the remove list

`rules.enabled` in the profile names the AI rules that are enforcing. While `role` is not listed (the default), the
rule runs in shadow: a job that would be removed is flagged `would remove: not a software role: <family>` and stays
in the list. Add `role` to make those removals real. The prune rules work the same way: `prune.rules` makes a rule active, and an active rule
stays in shadow, flagging `would remove: <reason>`, until it is also in `rules.enabled` (see [Prune rules](#prune-rules)). `roles.removeFamilies` lists the role families that count as not
a software role (see [docs/profile.md](profile.md#roles) for the known names).

## Role outcomes

| Outcome (`roleOutcomes` key) | Meaning |
|---|---|
| `needsRoleCheck` | no usable answer yet; the job stays as the prefilter left it |
| `pass` | the family is not on the remove list |
| `needsVerifier` | the family is on the remove list with a verified quote; waiting for the second check |
| `flaggedUnsure` | the answers disagree, a quote is not in the text, or the second check ran out of attempts; kept and flagged `role unsure, read it` |
| `wouldRemove` | both checks agree it is not a software role, in shadow; kept and flagged |
| `removed` | both checks agree and `role` is enforcing; removed with `RemovedBy = role` |

A removal by the prefilter's own rules always comes first: the role check only looks at jobs the prefilter kept.

## Eval

`eval screen` measures how often each rule would prune a job you would keep, on a labeled set you keep private.

```powershell
jobradar eval screen --file <labels.jsonl> [--max-usd 0.50] [--dry-run] [--cache <cache.jsonl>] [--out <report.md>]
```

**The label file** is UTF-8 JSON lines, one case per line; blank lines are skipped. Required: `id` (unique), `title`,
`company`, `description` and `expected` (`keep` or `remove`). Optional: `location`; `rule` (for a `remove` case, `role`
or a prune rule name; ignored for `keep`); `fact` (the deciding fact in words, shown only in the report); `jobId` (the
job in the database; its stored text and fields then win over the line's); `source` (free text such as `tracker` or
`regression`); and `ats`, the ATS header fields `labels`, `workdayLocations`, `workdayRemoteType`, `workplace`,
`salaryMin`, `salaryMax`, `salaryCurrency`, `salaryPeriod` and `salarySummary`. An unknown property, a wrong type, a
duplicate `id` or an unknown `rule` stops the command with exit 1 and the line number. An `eval role` file reads
unchanged. A synthetic example:

```json
{"id":"syn-03","title":"Platform Engineer","company":"Fabrikam Invented","location":"Remote, US","description":"...","expected":"remove","rule":"language","fact":"Fortran required, no alternative","source":"synthetic"}
```

**Two paths.** A case with a `jobId` of an open job with usable text is screened by the same service as `screen` with
an explicit job set, so stored answers are reused for free and a job the prefilter removed is still screened; it is
then decided from the stored rows, and its current prefilter removal, if any, is shown beside it. Every other case
(and a linked job that is closed or has no text, with a note) goes through the same requests and the same decisions in
memory, writing only its spend (`EvalSpend`) to the database. One `--max-usd` cap (default `Screening:MaxRunUsd`)
covers both paths, and both stay inside the daily and monthly budget. The run lock is taken, except by a dry run with no
linked case.

**The cache.** With `--cache`, each answer of an in-memory call is appended to that file, keyed by the request kind,
rule, model, prompt version and posting block. A re-run pays only for requests whose prompt version changed. Keep the
cache beside the label file, outside the repo.

**The dry run.** `--dry-run` makes no call, needs no key and writes nothing. It prints
`eval screen (dry run): <cases> cases, <linked> linked (<free> need no call), <calls> calls expected, about $<expected>, at most $<atMost>`.
The expected cost uses the average cost of each kind of answer stored in the last 30 days (or measured defaults); the
at-most cost prices every call a case could need at its worst case.

**Reading the report.** Each case is `pruned` (by the role check or the first rule in rule order that removes or would
remove it: a rule in shadow counts, since the question is whether it would prune wrongly), `kept` (an unsure rule keeps
the job and is listed) or `not checked` (a failed call, the cap, or a rule still pending). Then one line per rule:
`<rule>: <k> false prunes of <n> keep cases (<rate>%, 95% CI <low>% to <high>%)`, where n counts the checked keep cases
the rule ran on (the role check always; a prune rule when it is in `prune.rules`, the facts were read and it could fire,
so not location or salary in memory) and k every keep case the rule would prune (not only the first rule), or
`<rule>: not evaluated` for a rule that ran on no checked case; an `any rule` line (n all checked keep cases), missed prunes by expected rule, the cases not checked, keep cases the prefilter removed, and the
spend. The interval is a Wilson interval: with no false prune its upper bound still shows, so a small set never reads
as proof. The exit code is 4 when any keep case was pruned or any case was not checked. In memory, the location and
salary rules make no candidate (they read the prefilter's inputs of a stored job), so link those cases by `jobId`.

## Prefilter audit

The free prefilter removes most jobs without asking the model. The audit measures how often it is wrong: it screens a
small sample of prefilter-removed jobs with the full screening and compares the AI's decision with the prefilter's.

```powershell
jobradar audit prefilter [--sample 10] [--max-usd 0.05] [--dry-run]
```

**Settings.** The `Audit` section: `Enabled` (default false; true runs the audit inside `run`, after the main
screening), `SampleSize` (default 10) and `MaxUsd` (default 0.05, the audit's own cap; the daily and monthly budget
apply too). `--sample` and `--max-usd` override them for one command. The command takes the run lock, refuses an
unpriced model, and with `--dry-run` prices the sample with no call and no row.

**Reasons and the sample.** The audited reasons are `title`, `location`, `remote_signal`, `remote_state` and `salary`,
drawn round-robin in that order, newest first within each reason, so the same data gives the same sample. A job is
drawn once and needs usable stored text; an audited open job of the last 30 days that still reads `cannot tell` (its
calls cut short by the cap or the budget) is screened again by each later audit, and when the cap or the budget
leaves nothing the audit draws and records nothing; jobs removed before their text is fetched (title and location removals
often are) cannot be drawn. Not audited: `ingest_filter`, `dedupe` and `unconfirmed_gone` (no fit question),
`decision` (your own call) and `stale_posting` (the model cannot judge age). Membership is recorded in
`PrefilterAudits`; the answers are ordinary `Screenings` rows, reused if the prefilter changes later. The audit never
changes a verdict: the prefilter removal still wins.

**Outcomes**, computed from the stored answers each time (no call): `confirmed` when the AI would remove the job too
(the role check or any rule removes or would remove it); `wrong` when it would keep it; `cannot tell` while the role
check, the facts or a rule are not decided, or when the reason's rule is not active. `title` is judged by the role
check, `location`, `remote_signal` and `remote_state` by the `location` rule; a reason whose rule is not in `prune.rules`
is always `cannot tell`. A `salary` removal has pay the prefilter decided, so the `salary` rule never runs on it: after the
role check and any removing rule, it is judged from request A's local base range (the rule's range picking and quote
check, read from a fields-current answer, without the rule's pay-basis gate or second check): top below the floor or
bottom at or above the max bottom is `confirmed`, a range in between is `wrong`, and no range read is `cannot tell`. Known limit: a location audit where the posting says
nothing about location gives the location rule no candidate, so it reads `wrong`; read every `wrong` by hand.

**The rate**, per reason over the last 30 days of samples (counted from the latest snapshot):
`<reason>: <wrong> wrong of <n> (<rate>%, 95% CI <low>% to <high>%), <c> cannot tell`, where n is confirmed plus wrong.
A reason whose lower bound is above 5% is marked `check this step`. `audit prefilter` prints one line per reason, the
report's "Prefilter audit" section shows the same lines, and `run` records `audit` (`sampled`, `byReason`, `spentUsd`,
`noDescription`, `retried`) in its `CountsJson` when the audit ran.

## Settings

The `Screening` section (appsettings.json, user secrets or `JOBRADAR_Screening__<Key>`):

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | false | true runs the full screening inside `run` |
| `Model` | `claude-haiku-5-5` | the model called; it must be in the price table (see Unpriced models under [Commands](#commands)). The model is part of the screening key, so changing it hides every stored outcome (removed jobs come back and screened jobs show `not_screened`) until the new model has answered; changing it back restores them |
| `Concurrency` | 4 | calls in flight at once |
| `MaxRunUsd` | 0.50 | the spend cap per run, in US dollars |
| `DailyBudgetUsd` | 5.00 | the most all calls may cost in one run day (from 10:00 UTC) |
| `MonthlyBudgetUsd` | 30.00 | the most all calls may cost in one UTC month |
| `MaxAttempts` | 2 | attempts per job and check before it is given up on |
| `MaxConsecutiveErrors` | 5 | failed calls in a row that stop the run's calls, or those of one request kind (see [Failed calls](#failed-calls)) |
| `RoleMaxTokens` | 4000 | the output limit of one role call |
| `FactsMaxTokens` | 16000 | the output limit of one facts call |
| `TransportRetries` | 2 | retries of a failed attempt within one call (0 turns them off) |
| `RequestTimeoutSeconds` | 120 | the longest one attempt may take |

A value that is not a number, or below its minimum (1 for counts, 0 for the cap and `TransportRetries`), makes `run`, `screen role`,
`screen facts`, `screen recheck`, `screen apply` and `workday lookup` exit 1 with the setting's name.
