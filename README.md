# OfacMatch OFAC SDN Screening action

Screen a list of names against the OFAC **SDN list** in your GitHub workflow. The action reads a CSV or JSON file from your repository, screens every row with [OfacMatch](https://github.com/krunalsolanki/ofac-match), writes a job summary with the score and an explanation for each potential match, and fails the job when it finds one.

It is free and open source (Apache-2.0), needs no API key or account, and downloads the current list directly from OFAC on each run. It runs on Linux, Windows and macOS runners.

> **Results are potential matches for a person to review. They are not decisions and not legal advice.** A score says how alike two names are written, not whether two records are the same person. Choose your threshold from your own risk assessment, and have someone review every potential match. More in [Using OfacMatch responsibly](https://github.com/krunalsolanki/ofac-match/blob/main/docs/compliance-notes.md).

## Quick start

Add `.github/workflows/ofac-screening.yml` to your repository:

```yaml
name: OFAC screening

on:
  push:
    paths: [data/parties.csv]
  schedule:
    - cron: "0 7 * * *"   # every day, to catch new listings
  workflow_dispatch:

permissions:
  contents: read

jobs:
  screen:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v5
      - uses: krunalsolanki/ofac-match-action@v1
        with:
          file: data/parties.csv
          min-score: 85
```

A CSV file needs a header row with a **Name** column:

```csv
Reference,Name,Year of birth,Country,Type
C001,Emily Carter,1985,United States,Individual
C002,Maple Leaf Bakery Inc,,Canada,Entity
```

When a row has a potential match, the job fails, the row is marked in the file view, and the job summary shows a table like this, with the full explanation under it:

| Row | Name | Score | Listed name | SDN entry | Programs | Matched by | Flags |
|---|---|---|---|---|---|---|---|
| 1 (T01) | Aymen Zawahri | 95.8 | AL ZAWAHIRI, Dr. Ayman | 2676 | SDGT | Name | |
| 4 (T07) | Atlantic Coast Supplies Lda | 65.6 | GOLFRATE HOLDINGS (ANGOLA) LDA | 12453 | SDGT | Identifier | |

```text
Score 95.8 via NameParts against Primary name "AL ZAWAHIRI, Dr. Ayman"
  Entry 2676: AL ZAWAHIRI, Dr. Ayman (Individual; programs: SDGT)
  Full-name score 84.5; name-parts score 95.8
  AYMEN -> AYMAN: similarity 0.907, sounds alike
  ZAWAHRI -> ZAWAHIRI: similarity 0.946, sounds alike
```

The second row was found by its email address, which OFAC lists for that company, even though the name is different.

## Input file

**CSV** with a header row. Column names are read without regard to case, spaces or underscores, so `Year of birth`, `year_of_birth` and `YearOfBirth` are the same.

| Column | Required | Notes |
|---|---|---|
| `Name` (or `First name` and `Last name`) | Yes | In any order: "John Doe" or "DOE, John" |
| `Reference`, `ID` or `Case ID` | No | Your own reference, shown in the summary |
| `Type` | No | `individual`, `entity`, `vessel` or `aircraft`; only screens that kind of entry |
| `Year of birth` or `Date of birth` | No | Any format with a 4-digit year; flags matches whose listed dates of birth differ |
| `Country` | No | Flags matches whose listed addresses are all in other countries |
| `Email`, `Phone`, `Website`, `Crypto address` | No | Found even when the name differs (a listed party that changed its name) |
| `ID number` (or `Passport`, `National ID`, `Tax ID`, `IMO`, `SWIFT`) | No | Passport, national ID, tax ID, company registration, IMO, MMSI, SWIFT/BIC and similar numbers |

**JSON** (a file ending in `.json`): an array of names, or of objects with the same fields.

```json
[
  "Emily Carter",
  { "reference": "C002", "name": "Viktor Bout", "yearOfBirth": 1967, "type": "individual" }
]
```

A row that can't be screened (for example, an email column that holds no email address) fails the job, so that no row is skipped without anyone noticing.

## Inputs

| Input | Default | Description |
|---|---|---|
| `file` | (required) | Path to the CSV or JSON file, relative to the workspace |
| `min-score` | `85` | Lowest name score (0–100) that counts as a potential match. Lower finds more variations and raises more alerts |
| `fail-on-match` | `true` | Fail the job when any row has a potential match. Set `false` to only report |
| `max-results` | `3` | Most potential matches to report for each row |
| `hide-names` | `false` | Leave names and explanations out of the job summary, logs and annotations |
| `data-dir` | (empty) | Folder with an offline copy of the list (`SDN.CSV`, `ALT.CSV`, `ADD.CSV`). Empty means download the current list from OFAC |
| `report` | `ofacmatch-report.json` | Where to write the full results as JSON |

## Outputs

| Output | Description |
|---|---|
| `rows` | Number of rows screened |
| `matches` | Number of rows with at least one potential match |
| `report` | Path of the JSON report |
| `list-fingerprint` | SHA-256 fingerprint of the SDN list that was used; keep it with your records |

Keep the report with the run, and continue when there are matches so that a reviewer gets the file:

```yaml
      - uses: krunalsolanki/ofac-match-action@v1
        id: ofac
        with:
          file: data/parties.csv
          fail-on-match: false
      - uses: actions/upload-artifact@v4
        with:
          name: ofac-screening-report
          path: ${{ steps.ofac.outputs.report }}
      - if: steps.ofac.outputs.matches != '0'
        run: echo "::warning::${{ steps.ofac.outputs.matches }} row(s) need review"
```

## Privacy

The names are screened on the runner; nothing is sent anywhere except the download of the list from OFAC. But **job summaries, logs and annotations can be read by anyone who can read the repository, and in a public repository that is everyone.** Do not screen real customer or employee data in a public repository. In a private repository, consider `hide-names: true` and keep the JSON report as an artifact with a short retention period.

## How it works

The action installs .NET 10 with `actions/setup-dotnet` and runs [`screen.cs`](screen.cs), a single C# file that uses the [OfacMatch NuGet package](https://www.nuget.org/packages/OfacMatch). The matcher is the same one used by the OfacMatch library, REST API, Python client, browser page and MCP server, so a name scores the same everywhere. [How scoring works](https://github.com/krunalsolanki/ofac-match/blob/main/docs/how-scoring-works.md) explains every step.

The action checks the SDN list only, not OFAC's other (non-SDN) lists or other countries' lists. If the list can't be downloaded, the job fails rather than reporting no matches.

## Feedback

Questions, bugs and name variations that score badly are welcome in the [OfacMatch issues](https://github.com/krunalsolanki/ofac-match/issues).
