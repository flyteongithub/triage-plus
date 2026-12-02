<h1 align="center">
  <img src="src/TriagePlus.App/Assets/TriagePlus.png" width="64" alt=""><br>
  Triage+
</h1>

<p align="center">
  A troubleshooting collector for Windows PCs.<br>
  One click pulls the event logs, hardware details, drive health, crashes, drivers, network, security and software into a single report you can hand to Claude (or read yourself).
</p>

<p align="center">
  <a href="https://github.com/flyteongithub/triage-plus/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/flyteongithub/triage-plus?include_prereleases&label=download"></a>
  <a href="https://github.com/flyteongithub/triage-plus/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/flyteongithub/triage-plus/actions/workflows/ci.yml/badge.svg"></a>
  <img alt="Windows 10 and 11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4">
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-green"></a>
</p>

## Download and run

1. Grab the latest `.exe` from **[Releases](https://github.com/flyteongithub/triage-plus/releases/latest)**. Pick `win-x64` for almost any PC, or `win-arm64` for Snapdragon and other ARM laptops. It's a single file with nothing to install, so it runs from a USB stick.
2. Double-click it. Windows asks for admin rights because event log exports, drive health, TPM, BitLocker and DISM need them.
3. The app isn't code-signed yet, so Windows may say **"Windows protected your PC"**. Click **More info**, then **Run anyway**.
4. Type what the customer reported, press **Collect**, wait a minute or two, then press **Copy for Claude** and paste.

Reports go in a `Triage+ Reports` folder next to the `.exe` (or in Documents if that isn't writable). Each run makes a folder and a `.zip`:

```
DESKTOP-AB12CD_20261202-104512/
  report.md          the report: paste or upload this to Claude
  raw/
    events-system.csv, events-application.csv    every error and warning, full messages
    evtx/            full System, Application, Setup and boot logs for Event Viewer
    minidumps/       the newest crash dumps, for WinDbg or BlueScreenView
    dxdiag.txt, battery-report.html, drivers.csv, installed-programs.csv, smart.csv,
    ipconfig-all.txt, route-print.txt, dism-checkhealth.txt and more
DESKTOP-AB12CD_20261202-104512.zip
```

## What it collects

Nothing on the PC is changed. Every check only reads.

| Part | What's in it |
|---|---|
| **System** | Make, model, serial, chassis, Windows edition/version/build, install date, uptime, Fast Startup, activation, BIOS and boot mode, Secure Boot, pending restarts |
| **Processor, memory and running programs** | CPU, current speed and load, each RAM stick (size, type, rated vs actual speed, part number), slots used, page file, busiest programs by CPU and memory |
| **Storage** | Every physical disk with health, temperature, wear and power-on hours; NVMe health log (critical warnings, spare, media errors, unsafe shutdowns); SATA SMART attributes (reallocated, pending, uncorrectable, CRC); volumes, free space, dirty bit |
| **Graphics and displays** | GPUs with driver version/date and real VRAM, monitors with size and connection type, dxdiag notes |
| **Battery and power** | Design vs full-charge capacity, health %, cycles, charger state, power plan, sleep states, what's keeping it awake, last wake source, battery report |
| **Devices and drivers** | Device Manager problems with the error code explained, third-party drivers |
| **Crashes and stability** | Blue screens with stop codes, Kernel-Power 41 decoded (bugcheck, power button or power loss), WHEA hardware errors, disk/NTFS errors, controller resets, GPU driver crashes, CPU throttling, power history, crash dump settings and files, program crashes grouped by app and module, Reliability Monitor index and recent installs |
| **Event logs** | System and Application errors and warnings grouped with counts, Setup log, Windows' own boot time measurements and what slowed boot down, `.evtx` exports |
| **Network** | Adapters with IPs, gateways and DNS, ping/DNS/HTTP/HTTPS tests, clock drift, Wi-Fi signal and drop-out history, proxy settings, hosts file |
| **Security** | Antivirus products and state, Defender status and threats found in the last 90 days, firewall, UAC, TPM, BitLocker, local accounts and admins |
| **Software, startup and updates** | Windows Update history and failures, installed programs (and anything installed in the last 30 days), startup items with their on/off state, non-Microsoft scheduled tasks and services, automatic services that aren't running |
| **Windows health checks** | DISM component store check, recovery environment, time sync. Optional: `sfc /verifyonly` and a full msinfo32 report |

The top of the report has a **Findings** list: simple automatic checks such as a failing or nearly full drive, a worn battery, blue screens, WHEA errors, yellow-bang devices, no antivirus, failed updates, a wrong clock or BitLocker being on (so you get the recovery key before board work). They're leads, not conclusions; the evidence is in the sections below them.

## Command line

The same collection runs without a window, which is handy over remote support:

```
TriagePlus.exe --cli --symptoms "Restarts while gaming" --ticket J-10482 --out D:\Reports
```

Run `TriagePlus.exe --cli --help` for every option, including `--days`, `--sections`, `--sfc` and `--no-evtx`.

## What it can't do

- **CPU and GPU temperatures.** Reading those needs a kernel driver (like HWiNFO's), and the common open-source one is flagged by Microsoft Defender as a vulnerable driver, so Triage+ doesn't ship one. Drive temperatures are included.
- **Analyse crash dumps.** It copies the newest minidumps; open them in WinDbg or BlueScreenView.
- **Fix anything.** It's deliberately read-only.

## Requirements

Windows 10 or 11, x64 or ARM64. Nothing else: the .NET runtime is built into the `.exe`.

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet test tests/TriagePlus.Core.Tests
dotnet publish src/TriagePlus.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

CI builds both `.exe` files on every push, runs a real collection on a Windows runner and renders the window. Publishing a GitHub release attaches the `.exe` files to it.

## Project layout

```
src/TriagePlus.Core        report model, Markdown output, event grouping, SMART/NVMe parsing, checks (plain .NET, tested)
src/TriagePlus.App         WPF window, command line and the collectors (WMI, event logs, registry, Windows tools)
tests/TriagePlus.Core.Tests
```

## Licence

[MIT](LICENSE)
