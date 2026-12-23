# Copilot Adoption scripts

## Compare-CopilotAdoptionWorkbooks.ps1

Compares two Copilot Adoption workbooks exported from the portal (the **Excel report** button on the
Copilot Adoption page) and lists what changed between them. The product does not save prior
analyses, so keep the original workbook to compare it with a later export.

Before listing changes, the script checks that both files have:

| Check | Read from |
|---|---|
| The same product build | *Report* sheet, "Product build" |
| The same settings | *Settings* sheet. `fromUtc`, `toUtc` and `toExclusiveUtc` place the period in time and are not compared |
| The same reporting period length | *Report* sheet, "Period covered" |
| The same reported scope | *Report* sheet: the title, the banner lines above the table and "Population", which show an email-domain narrowing and any people filter, including an administrator's |

If any of these differs, the script stops with exit code 1, names each failed check and shows both
values. `-Force` compares anyway, and reports the failed checks prominently.

It then lists every key on the *Snapshot facts* sheet that changed: the value before, the value after,
the change, and a note when a key exists in only one file (added or removed by a later build) or is
blank in one file. A blank is unknown, never zero. For example, if workload coverage cannot support a
licence or Cowork forecast, its cohort, volumes and hours are blank; the candidate-list cap and observed
Copilot use can still be reported. If the candidate query itself failed, its cap is unknown too:
both the licence forecasts and the Cowork forecast for people without a seat are blank, even when
the workload imports are verified. No change is calculated against a blank. An assessed zero stays
numeric. The script never reads *Run diagnostics*, whose keys vary from run to run.

### What these comparisons can tell you

This is an **observational comparison of two exported snapshots**, not a pilot or control
estimator. Matching the scope text only confirms the reported filter; the people it selects can
change even when the headcount stays the same. Two differently filtered populations can overlap.
The script does not check source coverage, read the individual sheets or verify cohort membership.
An unchanged result in a separately compared scope does not make that scope a valid control.
`-Force` does not add evidence.

Keep the original baseline and follow-up files private. Use settled, equal-length, nonoverlapping
periods with the same settings and scope. Check the workbook's source dates, incomplete-data
warnings, and analysed and eligible denominators before quoting a rate. Treat blanks as unknown,
keep observed activity separate from modelled hours, and report the two scopes separately if
you have exports for both. Do not subtract their changes or attribute either change to an
intervention. The report is not a privacy-suppressed sharing export: before sharing an approved
aggregate summary, withhold small groups and results that could reveal them by subtraction.

```powershell
.\Compare-CopilotAdoptionWorkbooks.ps1 -Before .\copilot-adoption-28d-2026-01-05.xlsx -After .\copilot-adoption-28d-2026-04-05.xlsx

# A private review CSV, UTF-8 with a byte-order mark so Excel opens it correctly
.\Compare-CopilotAdoptionWorkbooks.ps1 .\baseline.xlsx .\latest.xlsx -Format Csv -OutFile .\copilot-adoption-change.csv
```

`Get-Help .\Compare-CopilotAdoptionWorkbooks.ps1 -Full` describes every parameter and the exit codes.

**Requirements:** Windows PowerShell 5.1 or PowerShell 7. No modules and no Excel: the script reads
the `.xlsx` package directly. A script downloaded from the internet is blocked by the `RemoteSigned`
execution policy until you unblock it (`Unblock-File .\Compare-CopilotAdoptionWorkbooks.ps1`), or run
it with `powershell.exe -ExecutionPolicy Bypass -File .\Compare-CopilotAdoptionWorkbooks.ps1 ...`.

The procedure for taking a baseline, and what each key on *Snapshot facts* means, are in the wiki:
[Comparing two exports](https://github.com/pnp/Microsoft365-Analytics-Insights/wiki/Copilot-Adoption-Reviews-and-Exports#comparing-two-exports).

Tested by `CopilotAdoptionWorkbookComparisonScriptTests` in `src/AnalyticsEngine/Tests.UnitTests`, which
builds real workbooks with the product's own writer and runs this script against them.
