<h1 align="center">
  <img src="src/TriagePlus.App/Assets/TriagePlus.png" width="64" alt=""><br>
  Triage+
</h1>

<p align="center">Collects a Windows PC's logs and system info into one report you can paste into Claude.</p>

<p align="center">
  <a href="https://github.com/flyteongithub/triage-plus/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/flyteongithub/triage-plus?include_prereleases&label=download"></a>
  <a href="https://github.com/flyteongithub/triage-plus/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/flyteongithub/triage-plus/actions/workflows/ci.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-green"></a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshot-dark.png">
    <img src="docs/screenshot-light.png" alt="Triage+ after a collection, showing progress and findings" width="860">
  </picture>
</p>

## Download

1. Get the `.exe` from **[Releases](https://github.com/flyteongithub/triage-plus/releases/latest)**: `win-x64` for most PCs, `win-arm64` for ARM laptops.
2. Run it and accept the admin prompt. Nothing to install. Windows 10 or 11.
3. It isn't code-signed, so on **"Windows protected your PC"** click **More info**, then **Run anyway**. Running it from an exFAT or FAT32 USB stick skips that prompt.

## Use

Type the symptoms, press **Collect**, then **Copy for Claude**. Each run saves `report.md`, a `raw` folder (full logs, crash dumps, dxdiag, battery report) and a zip in `Triage+ Reports` next to the exe.

Pick a **Check type** first:

- **General PC check** (default): customer PCs. Crashes, errors, drive health, logs, everything below.
- **Gaming PC**: the general check plus the stutter and lag checks.
- **Stutter check only**: quick, just the stutter and lag checks with system and graphics basics.

From the command line: `TriagePlus.exe --cli --profile general|gaming|stutter`. "Copy for Claude" uses a prompt that fits the check type.

The stutter and lag checks cover about 40 things: power plan and power mode, CPU caps and core parking, HPET and timer tweaks, Memory Integrity, single-channel RAM and XMP/EXPO, refresh rate per monitor, monitor on the motherboard instead of the GPU, GPU temperature, PCIe lanes and clock limits (NVIDIA), Game Mode and background recording, game libraries on hard drives, TRIM, GPU and storage resets, DPC/interrupt load, RGB software, overlays, third-party antivirus, Wi-Fi signal and band, adapter power saving and a router/internet ping and jitter test. Gaming and stutter checks also run a 60-second driver latency trace like LatencyMon: the longest DPC and interrupt per driver, and hard page faults per program (`--latency <seconds>`, 0 to skip).

Nothing on the PC is changed.

## What's in the report

- **Findings:** automatic checks like a failing or full drive, worn battery, blue screens, driver problems, no antivirus or BitLocker being on
- System, CPU, RAM sticks, GPU, monitors, BIOS, uptime, activation
- Drive health (SMART and NVMe), free space
- Temperatures, fans and power for CPU, GPU (core, hot spot, memory), drives, RAM and motherboard, with lowest and highest values. A 15-second sample by default; tick "Record temperatures for 10 minutes" (or `--thermal <seconds>`) and run a game or stress test for load temperatures. CPU, motherboard and RAM sensors need the free PawnIO driver (`winget install namazso.PawnIO`); Triage+ uses it if it's there but doesn't install it
- Blue screens, unexpected shutdowns, hardware (WHEA) and disk errors, program crashes, recent installs
- Event log errors and warnings, grouped with counts
- Network and DNS tests, Wi-Fi drops, proxy, hosts file
- Remote access tools (AnyDesk, TeamViewer and others common in scams), Defender exclusions, cleared event logs, suspicious scheduled tasks, adware, paused updates, unsupported Windows versions, restore points
- Antivirus, Defender threats, firewall, TPM, BitLocker
- Installed programs, startup items, services, Windows Update history

No CPU or GPU temperatures: that needs a kernel driver.

Command line: `TriagePlus.exe --cli --symptoms "..." --out D:\Reports` (`--cli --help` for options).

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet test tests/TriagePlus.Core.Tests
dotnet run --project src/TriagePlus.App
```

`TriagePlus.Core` is plain .NET (report, checks, parsing) and tests anywhere. `TriagePlus.App` has the window and the collectors.

## Licence

[MIT](LICENSE). Not affiliated with Microsoft.

## Credits

Sensor reading uses [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0) and [TraceEvent](https://github.com/microsoft/perfview) (MIT).
