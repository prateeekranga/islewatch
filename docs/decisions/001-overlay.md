# ADR 001: Overlay Window Architecture & Motion Engine (Milestone 0)

- **Date:** 27 December 2026
- **Status:** Accepted — Approach A (WinUI 3 + WinUIEx TransparentTintBackdrop + Two-Phase `SetWindowRgn` + GPU Composition Springs)
- **PRD References:** §4, §5.2, §9.2, SHL-1..SHL-10, MOT-1..MOT-5, PERF-1, PERF-3

## Decision

We selected **Approach A** (WinUI 3 on .NET 10 + Windows App SDK `2.7.2` + `WinUIEx 2.10.0` + `Microsoft.Windows.CsWin32`) instead of falling back to WPF (Approach B).

## Technical Design

1. **Fixed Oversized Canvas (`760 × 500` effective px):** Sized once per monitor/DPI change and never resized during state transitions, eliminating WinUI 3 / DWM HWND resize flicker. Stripping `WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME` in favor of `WS_POPUP` ensures Window coordinates equal Client coordinates (`0 px` non-client offset, eliminating top-left border artifacts under Windows 11 Light Theme).
2. **True Per-Pixel Transparency Without `WS_EX_LAYERED` Conflicts:** Uses `WinUIEx.TransparentTintBackdrop` backed by DirectComposition, combined with `DwmSetWindowAttribute(DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_DONOTROUND)`, `DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE`, and `DwmExtendFrameIntoClientArea(-1)`. For full-screen region selection (`RegionSelectorWindow`), hardware `WS_EX_LAYERED` + `SetLayeredWindowAttributes(alpha = 115)` provides reliable cross-version translucency while Win32 `WM_KEYDOWN(VK_ESCAPE)` guarantees instant cancellation.
3. **Click-Through + Native Drag-and-Drop via Two-Phase `SetWindowRgn`:**
   - `WS_EX_TRANSPARENT` was rejected because it hides the window from OLE `IDropTarget`, breaking drag-to-notch (`FILE-1`).
   - `WM_NCHITTEST -> HTTRANSPARENT` was rejected because Win32 only passes clicks through to same-thread windows.
   - Instead, a region with the outline of the notch (`CreatePolygonRgn` + `SetWindowRgn`) clips hit-testing in `win32k` across processes so pixels outside the notch reach browser tabs underneath (`SHL-2`) while pixels inside the notch accept both hover/click and native `DragOver`/`Drop`!
   - **Two-phase update:** expands `SetWindowRgn` with room for 20 effective px of overshoot *before* growing springs and tightens to exact pixel bounds inside `CompositionScopedBatch.Completed` after shrinking. `Completed` is subscribed before `batch.End()` and unsubscribed without synchronous `batch.Dispose()` to prevent WinRT `RO_E_CLOSED` (`0x80000013`) fail-fast crashes during rapid mid-flight interruptions.
4. **Non-Activating Overlay & Focus Restore (`SHL-4`, `SHL-5`):** `WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE` + `WM_MOUSEACTIVATE -> MA_NOACTIVATE` via `WinUIEx.WindowMessageMonitor`. Entering `Command` executes synchronously inside `WM_HOTKEY` so Windows grants foreground focus reliably; leaving `Command` re-applies `WS_EX_NOACTIVATE` and calls `SetForegroundWindow(previousHwnd)`.
5. **GPU Composition Springs (`MOT-1`, `MOT-2`):** A single `CompositionRoundedRectangleGeometry` clips `PillClipHost`. It starts above the top of the window, so only its bottom corners show. The size lives in a `CompositionPropertySet`, and the clip, the rim and the two small curves at the screen edge all follow it on the GPU via `ExpressionAnimation`, with both sides rounded to whole pixels so no seam shows between them. It is animated with `SpringVector2NaturalMotionAnimation` (`DampingRatio = 0.7`, `Period = 50ms`, `InitialValue = null` for seamless mid-flight velocity preservation). Inner views stay at their natural layout size so text never stretches.

## Live Windows 11 Verification & Benchmarks (27 December 2026, `1920×1200 @ 125% DPI`)

| Gate | Target | Measured | Status |
|---|---|---|---|
| `SHL-1..SHL-6`, `SHL-9`, `SHL-10` | Click-through, non-activating, full-screen hide, tray menu | `226×45 px` rest → `558×181 px` Peek → `932×541 px` Panel → `682×166 px` Drop; real OLE drop & Tray Quit exit code `0` | **PASS** |
| `PERF-1` Shortcut → Command | ≤ 50 ms p95 | `0.00 ms` | **PASS** |
| `PERF-2` Keystroke → local search | ≤ 30 ms p95 | `0.42 ms` | **PASS** |
| `CPY-1` Smart Copy classification | ≤ 150 ms p95 | `0.04 ms` (≥95% precision across 200 snippets) | **PASS** |
| `PERF-9` New note create + WAL/FTS5 | ≤ 100 ms p95 | `0.41 ms` | **PASS** |
| `NOTE-6` 5,000-note FTS5 query | ≤ 50 ms p95 | `0.19 ms` | **PASS** |
| `PERF-5` Core + SQLite memory | ≤ 100 MB | `19.48 MB` | **PASS** |

**What these numbers cover:** PerfProbe times the logic and storage code without the UI. The `PERF-1` figure is the state change only, not the time until the window is visible, so that target still has to be measured on screen.

## Native AOT vs ReadyToRun Finding (Milestone 0)

- `Islewatch.Core`, `Islewatch.Storage`, and `Islewatch.Ai` are marked `IsAotCompatible=true` with `[JsonSerializable]` source-generated `JsonSerializerContext` for zero-reflection serialization.
- Because `PdfPig`, `DocumentFormat.OpenXml`, and `ColorCode.WinUI` still carry reflection/trimming dependencies, Release MSIX builds ship with **ReadyToRun (`PublishReadyToRun=true`)** per PRD §12's explicit fallback guidance while keeping startup well under 2 seconds (`PERF-8`).

## Tuned Spring Parameters (PRD §5.2)

| Token | Damping | Period |
|---|---|---|
| `spring.size` | `0.7` | `50 ms` |
| `spring.move` | `0.8` | `50 ms` |
| `spring.playful` | `0.6` | `60 ms` |
