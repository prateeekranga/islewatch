# Islewatch — AI Island for Windows 11

A fast, unobtrusive, GPU-animated AI island pill at the top center of Windows 11 (`C#`, `.NET 10`, `WinUI 3` / Windows App SDK `2.7.2`, `MSIX`).

> **Promise:** The island keeps track of your work so you don't have to.

## Features (Version 1.0)

- **Island Shell (`SHL-1..SHL-10`, `MOT-1..MOT-5`):** Six states (`Resting`, `Alert`, `Peek`, `Command`, `Panel`, `Drop`) + `Hidden` for full-screen apps and presentations; Composition spring animations with mid-flight velocity redirection and zero text stretching; two-phase `SetWindowRgn` click-through + native drag-and-drop; multi-monitor & mixed-DPI support; single-instance IPC; system tray icon.
- **Music (`MED-1..MED-5`):** Windows GSMTC now playing, cover art, 4.5:1 contrast-checked accent extraction, play/pause/next/previous/seek, multi-player switcher, optional 2.5s song-change alert.
- **Messages (`MSG-1..MSG-7`):** Windows `UserNotificationListener`, per-app Show/Quiet/Never rules, hide-message-text mode, >3-in-10s burst coalescing, dismiss propagation to Windows Notification Centre.
- **Running Tasks (`RUN-1..RUN-5`):** Alt+Tab open window switcher (skips cloaked windows), persistent timers (`"10 min tea"`, up to 5), due task/note alerts, lazy top-3 CPU & memory monitoring.
- **Search (`SRC-1..SRC-7`):** Instant cancellable search across installed apps, files (with optional Voidtools Everything `es.exe`), FTS5 notes, Windows Settings, open windows, and offline calculator/unit converter (`15% of 2400`, `72 F in C`).
- **Smart Copy (`CPY-1..CPY-6`):** 100% local, privacy-first clipboard recognition (URLs + UTM stripping, stack traces, tables -> CSV, tracking numbers with check digits, dates, addresses, money, foreign languages, long text). Skips password managers and Windows private clipboard formats before reading text.
- **Watch This (`WAT-1..WAT-8`):** Draw a box over any progress bar or window region; tracks covered/occluded windows in memory only, computes ETA after 5 readings, detects stuck tasks and lost sight, adapts polling rate.
- **AI Actions & Tools (`AI-1..AI-10`):** Powered by official Anthropic .NET SDK (`claude-haiku-5-5` Quick / `claude-opus-5-6` Deep + verified web citations). Streaming Ask, Summarise (text + PDF/DOCX/TXT/MD), Rewrite + safe Replace, Translate, Explain, Reply for Me (with tone samples), Brain Dump to Plan, Screenshot to Something Useful (CSV / `.ics` / error / text). Key stored solely in Windows `PasswordVault`.
- **Sticky Notes (`NOTE-1..NOTE-11`, `DEV-1..DEV-5`, `RES-1..RES-4`):** Text, Checklist (with live progress count), Code (auto-detected language picker, exact-whitespace copy & secret leak warnings), and Source notes (with browser `SourceURL`, separate "My thoughts" area & Research Collect Mode); per-note 8-colour/custom-hex/font/size/opacity styling, reminders, DEV-2 attached-window auto-show/hide, SQLite WAL + FTS5 search (<1 ms at 5,000 notes); desktop pinning with multi-monitor position memory; 30-day bin; Markdown export; templates; drag-out as text or `.md` file.
- **File Shelf (`FILE-1..FILE-11`):** Drag onto the pill (`Hold`, `Ask AI`, `Note`, `Copy Path`); drag individual items or `Drag all` out (copies by default; move requires `Shift`); copy items to clipboard; removing never deletes original files on disk.

## Architecture

```text
Islewatch.sln
  src/
    Islewatch.Core/         Zero Windows/WinUI references: state machine, EventQueue, ranker, calculator, SmartCopy, Watch, Notes/Shelf/AI contracts
    Islewatch.Storage/      SQLite WAL + FTS5 + numbered migrations + daily 7-copy backup + SEC-8 DataEraser
    Islewatch.Windows/      CsWin32 + WinRT interop: Approach A overlay, hotkeys, clipboard privacy, PasswordVault, GSMTC, notifications, capture/OCR
    Islewatch.Ai/           Anthropic SDK provider, versioned Prompts/, PDF/DOCX extractor, AI tools & .ics builder
    Islewatch.Features/     Fault-isolated IIslandFeature implementations
    Islewatch.App/          WinUI 3 shell, Composition spring motion, Tray, Pinned Notes, Region Selector, Settings, First Run, Package.appxmanifest
  tests/
    Islewatch.Core.Tests/   Unit & acceptance tests (200-snippet SmartCopy precision, 5k-note FTS5 speed, 200-drag safety, Watch video false-positive)
    Islewatch.Windows.Tests/ Windows integration tests (monitors, hotkeys, window list, PasswordVault, shell safety)
    Islewatch.Ai.Evals/     20+ case eval datasets & SEC-3 hostile prompt-injection isolation checks
  tools/
    PerfProbe/           Automated latency & memory gate (PERF-1, PERF-2, PERF-5, PERF-9, CPY-1, NOTE-6)
```

## Build, Run & Test

```powershell
# Build the WinUI 3 app (x64 unpackaged for rapid local run)
dotnet build src\Islewatch.App\Islewatch.App.csproj -p:Platform=x64

# Run the app
dotnet run --project src\Islewatch.App\Islewatch.App.csproj -p:Platform=x64

# Build MSIX-packaged configuration
dotnet build src\Islewatch.App\Islewatch.App.csproj -p:Platform=x64 -p:WindowsPackageType=MSIX

# Run all unit, Windows integration, and AI eval tests
dotnet test tests\Islewatch.Core.Tests\Islewatch.Core.Tests.csproj
dotnet test tests\Islewatch.Windows.Tests\Islewatch.Windows.Tests.csproj -p:Platform=x64
dotnet test tests\Islewatch.Ai.Evals\Islewatch.Ai.Evals.csproj

# Run PerfProbe performance benchmark gate
dotnet run --project tools\PerfProbe\PerfProbe.csproj -c Release
```
