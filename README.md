<h1 align="center">Islewatch</h1>

<p align="center">
  A small black notch at the top of your Windows 11 screen<br>
  that keeps track of your work, so you don't have to.
</p>

<p align="center">
  <a href="https://github.com/prateeekranga/islewatch/actions/workflows/ci.yml"><img src="https://github.com/prateeekranga/islewatch/actions/workflows/ci.yml/badge.svg" alt="Build and test status"></a>
</p>

<p align="center">
  <img src="docs/images/watch-finished.png" width="800" alt="The notch hangs from the top edge of the screen. It says Export finished and has an Open button. Behind it, a video editor shows a file at 100%.">
</p>

Say it out loud: *I'll watch.* Draw a box around a download, an export or a build and get on with something else. Islewatch tells you when it finishes, changes or gets stuck. The rest of the time it stays small and quiet.

> **Status: pre-release.** It builds and runs from source. There is no signed installer yet.

## What it does

| | |
|---|---|
| **Watch this** | Draw a box around a progress bar, a build log or any part of a window. You are told when it finishes, changes or gets stuck, even if other windows cover it. |
| **Smart copy** | Copy a date, an error, a table, a link or a tracking number, and the likely next step appears at once. Everything is recognised on your PC. |
| **AI on your selection** | Select text in any app, then summarise, rewrite, translate, explain or reply. Uses your own Anthropic API key. |
| **Search** | Apps, files, notes, Windows settings and open windows in one box, plus an offline calculator (`15% of 2400`, `72 F in C`). |
| **Music, messages, timers** | See what is playing and control it, read notifications from other apps, and start a timer by typing `10 min tea`. |
| **Sticky notes** | Text, checklist, code and source notes. Pin them to the desktop, search them, export them as Markdown. |
| **File shelf** | Drag files onto the notch to hold them, then drag them out somewhere else. Your originals stay where they are unless you hold `Shift` to move them. |

The [feature reference](docs/features.md) lists everything in detail.

## What it looks like

| Hover to peek | Copy a date |
|---|---|
| ![The notch, opened a little. It shows a song with playback buttons, an export at 64%, and buttons for Watch, Note and Panel.](docs/images/peek.png) | ![The notch shows a copied date, with the buttons Remind me and Copy as ISO.](docs/images/smart-copy.png) |

Search apps, files and notes in one box:

![The search box with the word trip typed in. Below it are two matching notes and a spreadsheet.](docs/images/search.png)

<sub>These are the app's own views, filled with sample data and placed on a drawn background.</sub>

## Try it

You need Windows 11 (build 22000 or later) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/prateeekranga/islewatch.git
cd islewatch
dotnet run --project src\Islewatch.App\Islewatch.App.csproj -p:Platform=x64
```

A short tour opens the first time. To use the AI features, add an Anthropic API key under **Settings > AI**. Everything else works without one.

Alerts for new messages are off when you run from source this way, because Windows only allows them in a packaged app. [CONTRIBUTING.md](CONTRIBUTING.md) shows how to build the package. The [changelog](CHANGELOG.md) lists known problems.

## Using the notch

Hover to peek, click to open, or drag a file onto it. These shortcuts work anywhere:

| Shortcut | Action |
|---|---|
| `Alt+Space` | Search. Then `Enter` opens the top result, `Tab` asks the AI, `Ctrl+Enter` searches the web |
| `Alt+Shift+Space` | Act on the selected text |
| `Alt+Shift+W` | Watch this |
| `Alt+Shift+S` | Turn a screenshot into a table, calendar event, explanation or text |
| `Alt+Shift+N` | New sticky note |
| `Alt+Shift+C` | Save the selection as a note |
| `Alt+Shift+H` | Hide or show all pinned notes |

If another app already uses one, a free shortcut is chosen instead. On PCs with more than one keyboard layout, the `Alt+Shift` shortcuts become `Ctrl+Alt`. You can change all of them in **Settings > Shortcuts**.

## Privacy

- There is no account and no usage tracking.
- Nothing goes to the AI until you ask. Requests go from your PC straight to Anthropic, using your own key, which is kept in the Windows Credential Locker.
- Clipboard text, watched images, notification text and AI answers are never saved. Anything a password manager marks as private is skipped before it is read.
- Notes, tasks and settings stay on your PC in `%LOCALAPPDATA%\Islewatch`. They are not encrypted, so don't keep passwords in them.
- **Settings > Privacy & Data > Delete everything** removes all of it, including the key.

## How the code is organised

```text
src/
  Islewatch.Core/        State machine, event queue, search ranking, Smart copy and Watch logic. No Windows references
  Islewatch.Storage/     SQLite database, migrations, daily backups
  Islewatch.Windows/     Every call into Windows: overlay, shortcuts, clipboard, capture, media, notifications
  Islewatch.Ai/          Claude provider, prompt files, PDF and Word text extraction
  Islewatch.Features/    One folder per feature, each isolated so a crash in one cannot stop the others
  Islewatch.App/         WinUI 3 windows, animation, tray icon, settings, first run
tests/
  Islewatch.Core.Tests/      Logic, storage and speed tests
  Islewatch.Windows.Tests/   Tests against the real Windows APIs
  Islewatch.Ai.Evals/        Prompt and prompt-injection checks
tools/
  PerfProbe/            Speed and memory checks for the logic and storage code
docs/                   Product spec, feature reference and design decisions
```

In the code, "the island" means the notch on screen, which is why types have names like `IslandWindow` and `IslandState`.

## Contributing

[CONTRIBUTING.md](CONTRIBUTING.md) explains how to build, test and send a change. Two documents give the background:

- [Product spec](docs/PRD.md): what is in 1.0, what comes later, and why
- [Design decisions](docs/decisions): how the overlay works, and how the name was chosen

## License

Islewatch is released under the [MIT License](LICENSE).
