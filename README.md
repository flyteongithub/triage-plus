<h1 align="center">
  <img src="src/TriagePlus.App/Assets/TriagePlus.png" width="64" alt=""><br>
  Triage+
</h1>

<p align="center">Collects a Windows PC's logs, health and temperatures into one report to paste into the AI chat of your choice.</p>

<p align="center">
  <a href="https://github.com/flyteongithub/triage-plus/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/flyteongithub/triage-plus?include_prereleases&label=download"></a>
  <a href="https://github.com/flyteongithub/triage-plus/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/flyteongithub/triage-plus/actions/workflows/ci.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-green"></a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshot-dark.png">
    <img src="docs/screenshot-light.png" alt="Triage+ after a check, with the verdict, counts and findings" width="860">
  </picture>
</p>

## Download

From **[Releases](https://github.com/flyteongithub/triage-plus/releases/latest)**, Windows 10 or 11 (`arm64` files are for ARM laptops):

- **Installer** (`TriagePlus-Setup-x64.exe`): a normal Windows setup. Choose where to install, shortcuts, PawnIO for CPU temperatures and update checks. Installed copies ask to update when a new version is out.
- **Portable** (`TriagePlus-<version>-win-x64.exe`): nothing installed. Shows when a new version is out but doesn't update itself. Best for other people's PCs.

Neither is code-signed, so on **"Windows protected your PC"** click **More info**, then **Run anyway**.

## Use

1. Pick a check type and type the symptoms, or leave them empty for a health check.
2. Press **Start check**. Nothing on the PC is changed.
3. Press **Copy for AI** and paste into Claude, ChatGPT, Gemini or any other AI chat. It adds a prompt that fits the check type.

Each run saves `report.md`, a `raw` folder (full logs, crash dumps, dxdiag, battery report) and a zip in `Triage+ Reports`.

| Check type | For | Time |
|---|---|---|
| Storage check | Failing, slow or full drives | ~2 min |
| General PC check | Crashes, freezes, errors, health checks | ~3 min |
| Gaming PC | General check plus stutter and lag checks | ~4 min |
| Stutter check only | Stutter, micro-stutter or lag | ~2 min |
| Temperature check | Overheating, throttling, loud fans | ~11 min |

## What's in the report

- **Findings**: failing or full drives, worn batteries, blue screens, driver problems, overheating and more, each with what to check
- System, CPU, RAM, GPU, monitors, BIOS, uptime and activation
- Drive health (SMART and NVMe), free space and TRIM
- Temperatures, fans and power, judged against the CPU and GPU load measured at the time
- Blue screens, unexpected shutdowns, hardware errors, program crashes and recent changes
- Event log errors and warnings, grouped with counts
- Network, DNS, Wi-Fi, proxy and hosts file
- Remote access tools, Defender exclusions, cleared logs, suspicious tasks, adware and paused updates
- Antivirus, firewall, TPM and BitLocker
- Installed programs, startup items, services and update history
- **Stutter checks** (Gaming and Stutter): about 50 settings and drivers known to cause stutter, plus a 60-second driver latency test like LatencyMon

CPU, motherboard and RAM temperatures need the free [PawnIO](https://github.com/namazso/PawnIO.Setup) driver. The installer (or the button in Triage+) installs it after checking the download is signed by its author. FACEIT anti-cheat blocks PawnIO, so skip it on PCs that play FACEIT games.

## Command line

```
TriagePlus.exe --cli --profile storage|general|gaming|stutter|thermal --symptoms "..." --out D:\Reports
```

`--cli --help` lists every option.

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet test
dotnet run --project src/TriagePlus.App
```

`TriagePlus.Core` (report, checks, parsing) is plain .NET and tests anywhere. `TriagePlus.App` has the window and the collectors. See [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Licence

[MIT](LICENSE). Not affiliated with Microsoft. Uses [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0) and [TraceEvent](https://github.com/microsoft/perfview) (MIT).
