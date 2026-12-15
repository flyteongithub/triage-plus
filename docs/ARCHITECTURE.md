# Architecture

```
check type (Profiles)        which areas, options and AI prompt
  -> ReportRunner            runs the areas four at a time, each with its own timeout
  -> Collector per area      reads Windows, fills a report section and findings
  -> MarkdownRenderer        report.md, raw files and a zip
  -> Copy for AI             report plus the check type's prompt
```

| Project | Does | Depends on |
|---|---|---|
| `TriagePlus.Core` | Report model, Markdown output, event and crash parsing, health rules, lookups | nothing |
| `TriagePlus.App` | WPF window, command line, collectors, Windows interop, installer updates | Core |

## Areas

Each area is a `Collector` in `src/TriagePlus.App/Collectors` with an id, a title and `CollectAsync`. It writes to its section, adds findings and saves raw files. Repeated findings with the same advice are merged before the report is written.

| Area | Main sources |
|---|---|
| System, processor, storage, graphics | WMI, registry, SMART/NVMe, display APIs |
| Temperatures | LibreHardwareMonitorLib (PawnIO for CPU and board sensors), measured load |
| Crashes, events | Event logs, minidumps, live kernel reports, Reliability Monitor |
| Stutter | Power, timer and graphics settings, drivers, network tests, kernel latency trace (TraceEvent) |
| Security, risks, software | Defender, firewall, TPM, BitLocker, remote access tools, tasks, installs |

## Check types

`Profiles` defines each check type: the areas it ticks, default options (latency test, temperature recording, dxdiag) and the prompt added by **Copy for AI**. Changing areas by hand makes it a custom selection.

## Installing and updating

The portable exe is a self-contained single file. `installer/TriagePlus.iss` (Inno Setup) wraps it in a normal setup with install location, shortcuts, an optional PawnIO install and an update setting. On launch Triage+ checks GitHub's latest release; an installed copy downloads `TriagePlus-Setup-<arch>.exe` and runs it silently, which closes, updates and reopens the app.
