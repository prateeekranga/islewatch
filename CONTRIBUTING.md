# Contributing to Islewatch

## Set up

You need Windows 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Visual Studio is optional.

```powershell
dotnet build Islewatch.sln -p:Platform=x64
dotnet run --project src\Islewatch.App\Islewatch.App.csproj -p:Platform=x64
```

Quit Islewatch from its tray icon before you rebuild. A running copy locks the files.

To build the MSIX package instead of the plain executable, add `-p:WindowsPackageType=MSIX`. Alerts for new messages only work in the packaged build. **Start with Windows** needs it too, but does not work yet: the startup entry in `Package.appxmanifest` still has unfilled placeholders.

## Test

```powershell
dotnet test tests\Islewatch.Core.Tests\Islewatch.Core.Tests.csproj
dotnet test tests\Islewatch.Windows.Tests\Islewatch.Windows.Tests.csproj -p:Platform=x64
dotnet test tests\Islewatch.Ai.Evals\Islewatch.Ai.Evals.csproj
dotnet run --project tools\PerfProbe\PerfProbe.csproj -c Release
```

The last command times the logic and storage code against the targets in the spec and fails if one is missed. It does not measure the UI. The same four run on every pull request.

Tests cannot judge motion, focus, click-through or drag and drop. If you change any of those, try the app on a real screen and say in the pull request what you checked.

## Rules that keep the project healthy

- **`Islewatch.Core` never references Windows or WinUI.** That keeps its tests fast and lets the shell be replaced.
- **Features never use WinUI types.** They publish an `IslandEvent`, and the app decides how to show it.
- **Logs hold only times, component names and error codes.** Never user text, window titles, file names or keys.
- **Nothing goes to the AI without a user action,** and text from pages, files or messages is always wrapped as content, never treated as instructions.
- **The user's files are never moved, changed or deleted** unless they ask for it.

Requirements have IDs such as `WAT-2` in the [product spec](docs/PRD.md). Mention the ID in code comments, commits and pull requests when one applies.

## Send a change

1. Open an issue first for anything larger than a small fix, so the approach can be agreed.
2. Create a branch, make the change and add a test for it.
3. Write commit messages like the existing ones: `fix(watch): resume after the window is restored`.
4. Open a pull request and fill in the template.
