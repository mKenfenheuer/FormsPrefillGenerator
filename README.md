# FormsPrefillGenerator

CLI tool that generates prefilled Microsoft Forms response URLs in bulk from a CSV data file.

Given a Forms config JSON (the `ResponsePageStartup.ashx` response), an input CSV, and a column-to-question mapping, it produces a copy of the input CSV with an added `prefilled_link` column — one ready-to-share link per row.

## Requirements

- .NET 10 SDK

## Build

```
dotnet build
```

## Workflow

The tool has two steps. Step 1 produces a mapping template you fill in once; step 2 consumes it to generate URLs.

### 1. Obtain the Forms config JSON

Fetch the form's startup payload (replace the `id=` value with your form's ID):

```
curl 'https://forms.microsoft.com/handlers/ResponsePageStartup.ashx?id=<FORM_ID>&mobile=false' \
  -H 'Content-Type: application/json' \
  -H 'Referer: https://forms.microsoft.com/Pages/ResponsePage.aspx?id=<FORM_ID>' \
  -o forms_config.json
```

The form ID is the `id=` query parameter from the form's response URL.

### 2. Generate the mapping template

```
dotnet run -- generate-mapping \
  --config forms_config.json \
  --data   input.csv \
  --out    mapping.csv
```

This writes `mapping.csv` with one row per question:

| Column | Description |
| --- | --- |
| `question_id` | Forms internal question ID (e.g. `r6b83afe601a445a695903ef0d9f8972c`) |
| `title` | Question title from the form |
| `type` | `TextField`, `SingleChoice`, or `MultiChoice` |
| `mapped_column_index` | **Empty — you fill this in.** 0-based column index in `input.csv`. Leave blank to skip the question. |

The available input-CSV columns and their indexes are printed to stdout for reference.

### 3. Fill in the mapping

Open `mapping.csv` and set `mapped_column_index` for each question you want to prefill. Leave it blank for questions you don't want to populate.

### 4. Generate the prefilled URLs

```
dotnet run -- generate-urls \
  --config  forms_config.json \
  --data    input.csv \
  --mapping mapping.csv \
  --out     output.csv
```

`output.csv` is a copy of `input.csv` with an added `prefilled_link` column.

## Value encoding

The tool matches Microsoft Forms' own prefill URL format:

| Question type | Encoding |
| --- | --- |
| `TextField` | URL-encoded raw text |
| Single Choice (`ChoiceType=1`) | `"<value>"` (quoted, then URL-encoded) |
| Multi Choice (`ChoiceType=2`) | `"[\"v1\",\"v2\"]"` (JSON array, escaped, quoted, URL-encoded) |

Multi-choice CSV values may be provided either as a JSON array (`["a","b"]`) or as `;`- or `|`-separated tokens.

## Validation

Choice values are validated against the form's allowed choices. Invalid values:

- are **skipped** (omitted from the URL) with a warning like
  `[row 5] question 'Auf welches OS?' (r...): value 'FreeBSD' is not a valid choice (valid: Windows | Windows Server | Linux | macOS | Ist mir unbekannt)`
- are **passed through** if the question has `AllowOtherAnswer: true` (the form accepts arbitrary "Other" text)

Empty cells are skipped (the question is omitted from the URL, leaving its default state in the form).

The summary line reports the row count and total warning count.
