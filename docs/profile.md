# Profile

The profile is one JSON file that holds every personal setting: salary band, title rules, ingest sources,
remote vocabulary and your home metro. `config/profile.sample.json` is a neutral starter for software
engineers. Copy it, edit your copy, and load it into the database:

```powershell
Copy-Item config/profile.sample.json my-profile.json
dotnet run --project src/JobRadar.Worker -- profile seed --file my-profile.json
```

Keep your copy out of version control. The sample is the only profile in the repo, and it carries no
personal preferences. The loader validates the whole file and reports every problem with its JSON path
(for example `$.titles.removals[3].pattern`).

## Sections

### salary

```json
"salary": { "floorUsd": 120000, "ceilingUsd": 300000 }
```

Both numbers are annual USD. `floorUsd` must be above 0 and below `ceilingUsd`. The prefilter uses the band
when a posting states pay: a posting whose yearly top is below `floorUsd` is removed. A posting whose bottom is at or
above `ceilingUsd` is never removed for pay.

`maxBottomUsd` is optional and off when absent or `null`. When set, a posting whose band starts at or above it is
removed, which screens out roles paid for a higher level than you are targeting. It must be above `floorUsd`.

```json
"salary": { "floorUsd": 120000, "ceilingUsd": 300000, "maxBottomUsd": 220000 }
```

`removeNonUsd` is optional and off when absent, `false` or `null`. When `true`, a posting whose pay is stated only in another
known currency (no USD pay item from the board, the description or the AI) is removed as `pay not in USD`, like pay below
the floor: by the salary step for board and description pay, and by the `salary` rule (with its second check) for pay only
the AI read. Pay in an unknown currency is never removed this way.

Pay is converted to a year before either check: an hour is 2,080, a week 52, a month 12 (a day is not converted). A
single figure is both the bottom and the top. "Starting at X" counts as X for both checks; "up to X" is checked against
`floorUsd` only. Pay in another currency and on-target earnings are shown but never checked. Postings without stated
pay are kept. See [Pay](screening.md#pay) for how the pay is picked when a posting lists several ranges.

### titles

Title rules decide from the job title alone, before any description is read. See
[Title rules](#title-rules) below.

### hardwareCompanies

```json
"hardwareCompanies": ["Example Silicon Corp"]
```

Postings from these companies are removed regardless of title, with the category `hardware company`. Names are
compared after company normalization, so "Example Silicon Corp, Inc." matches. Use `[]` for none.

### ingest

```json
"ingest": {
  "sources": ["greenhouse", "ashby", "lever"],
  "titleTerms": ["engineer", "developer"]
}
```

`sources` lists the ATS types to read; an unknown name is a validation error. `titleTerms` is a
case-insensitive filter: a posting is ingested only when its title contains at least one term. Neither list
may be empty.

### remote

```json
"remote": {
  "locationTerms": ["remote", "anywhere"],
  "descriptionPhrases": ["fully remote", "remote-first"],
  "hybridCountsOnlyInMetro": true,
  "descriptionPhrasesNeedGenericLocation": true
}
```

`locationTerms` are matched as whole words in the location and title. `descriptionPhrases` are searched in the
description and must be multi-word, because a bare word such as "remote" appears in too many unrelated
sentences.

The two switches are optional and default to `true`:

- `hybridCountsOnlyInMetro`: a job marked Hybrid counts only when its location is in your metro. Hybrid in another
  city means commuting to that city.
- `descriptionPhrasesNeedGenericLocation`: a description phrase counts only when the location names no specific
  place (empty, "3 Locations", a country, or "Remote"). An onsite posting in another city often mentions working
  remotely now and then, so the phrase alone is not enough there.

### metro

```json
"metro": {
  "places": [
    { "name": "Minneapolis", "requiresState": null },
    { "name": "Plymouth", "requiresState": ["MN", "Minnesota"] }
  ]
}
```

Postings in these places count as local. `requiresState` is required on every place: `null` means the name is
unambiguous, a list means one of those state tokens must appear in the same location segment (so "Plymouth, UK"
does not count). A place without a state is kept and flagged for review.

`homeState` is optional: a two-letter US state code such as `"MN"`, or `null` (or absent) for off. When set, a
remote job counts only when it is open to that state. A listing limited to other states ("Remote - Texas",
"Remote (CA, NY, WA)") is removed with the reason `remote limited to TX; home state MN`. Listings in your metro
places are never removed this way, and a location that cannot be read as a state limit is kept.

```json
"metro": {
  "homeState": "MN",
  "places": [ { "name": "Minneapolis", "requiresState": null } ]
}
```

The inbox, shortlist and job page also use `metro` to shorten a job that lists several locations: they show only the
locations that fit, the most specific kind any of them reaches (metro places, then remote places naming `homeState`,
then remote places open to the whole US). A job listing "Work At Home-Texas | Work At Home-Minnesota | Remote - US"
shows "Work At Home-Minnesota". When none fits, or the job lists one location, it is shown as stored. This is display
only: the rules, the screening and the stored location do not change.

`unclearIsIneligible` is optional and off when absent, `false` or `null`. When `true`, the `location` rule (and its
second check) counts a work arrangement it cannot place as not eligible. That covers hybrid or on site with no place, a
state or country alone, a place the metro matcher cannot tell, or an arrangement of unknown kind. So a job is kept only
by a remote arrangement open to the home state or an arrangement in the metro.

### freshness

```json
"freshness": { "maxPostingAgeDays": 90 }
```

Optional. Postings with a posted date older than this many days are removed as stale. Postings without a date are
kept. The default is 90 days; any whole number from 1 to 3650 is allowed.

### roles

```json
"roles": { "removeFamilies": ["sales_or_presales", "qa_manual"] }
```

Optional. The AI role check assigns each posting one role family. A posting whose family is listed here, with a quote
that is found in the posting text, is a candidate for removal as "not a software role". Unknown names are rejected.
The known families are: backend_fullstack_frontend, platform_infra_devops_sre, data_ml_engineering,
security_software_engineering, mobile_embedded_firmware, vendor_platform_development, vendor_platform_configuration,
forward_deployed_or_customer_engineering, sales_or_presales, it_admin_support, security_analyst_operations,
analytics_bi, hardware_electrical_mechanical, qa_manual, requirements_systems_engineering,
solutions_or_enterprise_architecture, product_project_program, research_science, non_technical, other.
When the section is absent, the list in `config/profile.sample.json` is used.

A candidate is removed after a second check finds it does not mostly write code. The families whose jobs do write code
(the first five above, vendor_platform_development and forward_deployed_or_customer_engineering) cannot be confirmed
that way, so listing one is a preference. Such a posting is removed as "not wanted: <family>", with no second check, when
the role check's confidence is `medium` or `high` and its quote is found in the posting. Otherwise it is flagged
"role unsure, read it".

### rules

```json
"rules": { "enabled": ["role"] }
```

Optional. Names the AI rules that are enforcing. A rule not listed runs in shadow: its result is recorded but removes
nothing. The known rules are `role` and the twelve prune rules (see `prune`). Unknown names are rejected. A prune rule
can be enforcing only when it is also active in `prune.rules`. When the section is absent, every rule is in shadow.

### prune

```json
"prune": {
  "rules": ["language", "cloud"],
  "languages": {
    "required": [{ "name": "Fortran", "aliases": ["FORTRAN 90"] }],
    "primary": ["COBOL"],
    "flagPrimary": ["Ada"]
  },
  "clouds": { "pruneWhenOnly": [{ "name": "ExampleCloud", "aliases": ["Example Cloud Services"] }] },
  "platforms": ["ExamplePlatform"]
}
```

Optional. Turns on the AI prune rules that read the posting. When the section is absent no rule is active;
the sample profile has `"prune": { "rules": [] }`.

- `rules` lists the active rules: `language`, `iac_years`, `cloud`, `clearance`, `agents_product`, `security_domain`,
  `enterprise_platform`, `seniority`, `location`, `location_unstated`, `salary` and `travel`. An active rule runs in shadow (recorded, never removing)
  unless it is also in `rules.enabled`. Unknown names are rejected.
- `location` reads `metro` (its places and `homeState`): it removes a job whose every work arrangement is outside the
  metro and not open to a remote worker in the home state. `salary` reads `salary` (`floorUsd` and `maxBottomUsd`): it
  removes a job whose pay, as the AI read it, is below the floor or starts at or above the max bottom, when the
  prefilter could not decide pay from the board or the description. `location_unstated` removes a job the prefilter
  kept with no location signal at all when the AI read of the posting states no work arrangement either; it has no
  second check, so in shadow it only flags `would remove: location not stated`.
- Every list item has the same shape as a `stack` item, `{ "name": ..., "aliases": [...] }`; a bare string is a name with
  no aliases. A term matches the name or any alias, ignoring surrounding spaces and, except for short terms, case. A term made only of letters and at most three characters long (such as "Go") matches case-sensitively, so it never matches inside ordinary words. Reasons and flags always use
  the item's name. Blank entries are rejected.
- `languages.required`: a language a hard requirement of which removes the job (with the `language` rule).
  `languages.primary`: a language that removes the job only when it is the main language of the role and no other
  language or stack item is required beside it. `languages.flagPrimary`: a main language that only adds a flag. A term
  may appear in only one of the three lists. `languages.known`: optional, the languages the person knows. When set, any
  other language the posting requires with a stated number of years ("5+ years of Swift"), in a required section with no
  equivalent accepted, removes the job too (with the `language` rule and a second check). A joined name
  ("JavaScript/TypeScript") counts as known when any part is. When set, a duty that does the work in a closed list of
  two or more languages, none known ("Build APIs using Go, Python, or Java"), asks for each listed language on
  `languages.required` as a required line would; one language in a duty is not enough. A known name counts only on its
  own: "JS" is not named inside "Node.js".
- `clouds.pruneWhenOnly`: the `cloud` rule removes a job whose required clouds are all in this list, when the second
  check rates the requirement core.
- `clouds.keepWhenNamed`: optional. A job whose description names one of these clouds (name or alias, as a whole term) is
  never removed by the `cloud` rule. A term may not also be in `pruneWhenOnly`. A term (name or alias, ignoring case)
  may not appear twice within `pruneWhenOnly`, `keepWhenNamed` or `platforms`.
- `platforms`: the `enterprise_platform` rule acts on years of experience with these platforms.
- The `language` rule needs `languages.required` or `languages.primary`; `cloud` needs `clouds.pruneWhenOnly`;
  `enterprise_platform` needs `platforms`; `location` needs at least one `metro.places` entry. A missing list for an
  active rule is rejected. `salary` needs nothing beyond the required `salary.floorUsd`; `travel` needs no list.

After `profile seed` changes this section, run `jobradar screen apply` to apply the stored outcomes.
How each rule picks candidates, the second check and shadow are in [docs/screening.md](screening.md#prune-rules).
Changing a list recomputes candidates with no API call, but a changed candidate (for example after a stack rename) has
its second check asked again.

### stack

```json
"stack": { "items": [ { "name": "PostgreSQL", "aliases": ["postgres"] }, { "name": "Go", "aliases": ["golang"] } ] }
```

Optional. The technologies you work with. The AI facts check is given the names (sorted, without aliases) and reports
which of them a posting names, each with a quote. A reported item counts only when its quote is found in the posting
exactly as written (case and punctuation kept, only spacing may differ) and names the item or one of its aliases. Aliases are other spellings that count as the same item; they stay local and
are never sent. Names and aliases must not be blank, and no name or alias may repeat another item's name or alias,
ignoring case. A name or alias made only of
letters and at most three characters long (for example `Go` or `R`) is matched in quotes with its case exactly as
written, and not where it is followed (ignoring case) by `-to-` or ` to market`. So `Go` does not match "go to market",
"Go-To-Market" or "Go to market", but it still matches a sentence that starts with the word for another reason, such as
"Go above and beyond". Every other name and alias is matched ignoring case.

Changing the names makes the facts check read the stack part of each screened job again, and `profile seed` says so.
Changing only aliases re-reads nothing. When the section is absent, the list is empty.

Each item may also carry `group` (a non-blank name) and `points` (a whole number) for the rank:

```json
"stack": { "items": [
  { "name": "Go", "aliases": ["golang"], "group": "Language", "points": 12 },
  { "name": "Rust", "aliases": [], "group": "Language", "points": 12 },
  { "name": "PostgreSQL", "aliases": ["postgres"], "group": "Database", "points": 8 }
] }
```

Items of one group score once, at the highest-points item the posting names (a tie goes to the item listed first), with
the reason `stack: <item> (+<points>)`. An item with `points` and no `group` is its own group; an item with a `group` and
no `points` is worth `stackHit`. An item with neither counts `stackHit` per hit, under one `stack hits N`
reason. Groups and points change only the score: they re-read nothing.

The job page highlights the items worth the most points (every item when none has points), by name and alias, wherever
the posting names them on their own. Lower-point items are not highlighted.

### rank

```json
"rank": { "weights": { "stackHit": 12, "contract": -10, "payLowTop": -3, "payHighBottom": 3 },
          "pay": { "lowTopUsd": 100000, "highBottomUsd": 140000 } }
```

Optional. Every job that counts as kept (kept, flagged, or waiting only on a prune rule's second check) gets a score:
the sum of the weights below whose fact applies. The ranked list in the report sorts by score, then newer first, then
job Id. Weights are whole numbers; a missing key takes its default, and an unknown key or a value that is not a whole
number is rejected. The sample profile lists every weight at its default. When the section is absent, every weight is
at its default.

| Key | Default | Applies when |
|---|---|---|
| `stackHit` | 12 | per stack item the facts check found with a verified quote |
| `agentExposure` | 10 | agent work is exposure only |
| `agentNone` | 6 | the role has no agent work |
| `agentRequired` | 0 | agent work is required |
| `ageUnderOneDay` | 12 | the job is 0 whole days old |
| `ageOneToThreeDays` | 6 | the job is 1 to 3 whole days old |
| `employerDirect` | 6 | the employer posts directly |
| `agencyNamedClient` | 2 | an agency names its client |
| `agencyUnnamedClient` | 2 | an agency does not name its client |
| `repostingAccount` | -8 | a reposting account, with a verified quote |
| `salaryPublished` | 5 | the job's pay can be read as a yearly amount (from the board, the description or the AI), in any currency |
| `repost` | -3 | the job is a repost of an earlier one |
| `checkLocation` | -10 | the prefilter kept the job without a location signal (a `cannot tell:` flag) |
| `contract` | -10 | a contract or W2 role, verified |
| `iacMentioned` | -6 | infrastructure as code years are required, preferred or mentioned |
| `deepDistributed` | -5 | deep distributed systems work is required, verified |
| `clearanceSponsored` | -5 | a clearance the employer sponsors, verified |
| `selfDisqualifier` | -4 | the posting names a credential the reader may lack, verified |
| `travel` | -4 | heavy travel, verified |
| `devrel` | -3 | a developer relations role, verified |
| `payLowTop` | 0 | the top of the job's yearly USD base pay is at or below `rank.pay.lowTopUsd` (reason `pay top $100k or less`) |
| `payHighBottom` | 0 | the bottom of the job's yearly USD base pay is at or above `rank.pay.highBottomUsd` (reason `pay bottom $140k or more`); never for an "up to" figure, which has no bottom |

"Verified" means the fact's quote was found in the posting. Agent work and employer type count as read, since "none" and
"direct" usually have no quote. Age is measured against the latest snapshot time, not the clock, from the earlier of the
posted date and the first sighting, so the same data always gives the same rank. A fact that was not read scores 0.

`rank.pay` is optional: `lowTopUsd` and `highBottomUsd` are each a positive whole number of dollars a year, and a
threshold that is not set never applies. Only `payLowTop` and `payHighBottom` read a pay amount, and only a readable
yearly pay in USD that is base pay (on-target earnings and other currencies score neither; they still count as
`salaryPublished`). A single figure or "starting at" figure is both the bottom and the top. There is no weight for
seniority or staff scope. Each score's reasons are stored beside it, for example `stack hits 2 (+24)`,
`stack: Go (+12)` or `contract (-10)`. After `profile seed` changes this section, run `jobradar screen apply` to
rescore every job with no API call.

## Title rules

```json
"titles": {
  "removals": [
    { "category": "internships", "pattern": "\bintern(ship)?\b", "rescueTokens": [] }
  ],
  "keepPatterns": ["member of technical staff"]
}
```

Each title is trimmed and whitespace is collapsed to single spaces. Then:

1. Every `keepPatterns` match is blanked out of the title, so its words cannot trigger a removal.
2. Rules in `removals` run in order. A rule whose `pattern` does not match is skipped.
3. When a pattern matches, the matched text is blanked and the rest of the title is split into tokens. If any
   of the rule's `rescueTokens` appears in those remaining tokens, the rule is rescued and the scan continues.
   Otherwise the title is removed at once, with the rule's `category` as the reason.
4. If the scan ends with at least one rescued rule and no removal, the outcome is Borderline, reported under the
   category of the first rescued rule. If nothing matched, the title is kept.

### pattern

A .NET regular expression, matched anywhere in the title. Write `\` for every backslash, because the file is
JSON. Always anchor keywords with `\b` so "intern" does not match "international". A pattern that can match an
empty string is rejected, since it would match every title.

### rescueTokens and Borderline

Rescue tokens are words that make a removal doubtful. Suppose a rule removes titles containing "manager":

```json
{ "category": "management", "pattern": "\bmanager\b", "rescueTokens": ["software", "platform"] }
```

| Title | Outcome |
| --- | --- |
| Manager, Sales | Remove |
| Platform Manager | Borderline |
| Software Engineer | Keep |

Borderline titles are not removed. They continue through the pipeline with a flag
(`title borderline: management`) so a person or later stage can decide.

Tokens are compared case-insensitively against whole tokens, not substrings. A token may be several words
(`"data platform"`); it then has to appear as that exact consecutive run. Trailing periods are ignored, and
`.` and `#` stay inside a token, so `".net"` and `"c#"` work as rescue tokens. Use `[]` when a rule should
never be rescued.

### keepPatterns

Regexes whose matches are blanked before any rule runs. Use them for phrases that contain a risky word but are
fine, such as "member of technical staff", which some companies use as the title for every engineer, when you have a rule on "technical". Only the matched phrase is blanked,
so "Member of Technical Staff, Gadget Systems" is still checked against your rules for "gadget".

### Why lookaheads keep rescue words visible

Rescue tokens are searched in the title after the matched text is blanked. A plain pattern that spans several
words hides all of them:

```json
{ "category": "example", "pattern": "\bgadget\s+(\w+\s+)?engineer\b", "rescueTokens": ["platform"] }
```

"Gadget Platform Engineer" is removed, because the match consumed "Platform". A lookahead only checks the
following words without consuming them:

```json
{ "category": "example", "pattern": "\bgadget\b(?=(\s+[\w&/-]+)?\s+engineer\b)", "rescueTokens": ["platform"] }
```

Now only "Gadget" is blanked, "Platform" stays visible, and the title is Borderline. Use a lookahead whenever
the words between the keyword and the role noun should be able to rescue it. A lookbehind works the same way
for exclusions: `(?<!\bdeluxe\s)\bturbine\b` matches "turbine" unless "deluxe" comes right before it.

### Regex options and timeout

Every pattern and keep pattern is compiled with `IgnoreCase` and `CultureInvariant`, so matching does not
depend on the machine's culture (a Turkish locale does not change how "I" is handled) and you never need
`(?i)`. Each match has a 100 ms timeout. A pattern with catastrophic backtracking, such as `^(a+)+$`, does not
hang the run: the title is flagged `title rule timeout` and kept. Check new patterns against real titles
before relying on them.

## The sample profile

`config/profile.sample.json` removes only non-software engineering disciplines (civil, hardware and chip
design, field and plant, safety, clinical programming and similar), and rescues any title that also mentions
software words. It has no opinion on seniority, specialty or role type. Add your own rules to your own copy,
which is not committed. The rules used by the test suite live in `tests/JobRadar.Tests/Fixtures/test-profile.json`
and are synthetic.
