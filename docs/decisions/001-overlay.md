# ADR 001: Overlay Window Architecture & Motion Engine (Milestone 0)

- **Date:** 27 December 2026
- **Status:** Accepted — Approach A (WinUI 3 + WinUIEx TransparentTintBackdrop + Two-Phase `SetWindowRgn` + GPU Composition Springs)
- **PRD References:** §4, §5.2, §9.2, SHL-1..SHL-10, MOT-1..MOT-5, PERF-1, PERF-3

## Decision

We selected **Approach A** (WinUI 3 on .NET 10 + Windows App SDK `2.7.2` + `WinUIEx 2.10.0` + `Microsoft.Windows.CsWin32`) instead of falling back to WPF (Approach B).

## Technical Design

1. **Fixed Oversized Canvas (`760 × 500` effective px):** Sized once per monitor/DPI change and never resized during state transitions, eliminating WinUI 3 / DWM HWND resize flicker.
2. **True Per-Pixel Transparency Without `WS_EX_LAYERED` Conflicts:** Uses `WinUIEx.TransparentTintBackdrop` backed by DirectComposition, combined with `DwmSetWindowAttribute(DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_DONOTROUND)`, `DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE`, and `DwmExtendFrameIntoClientArea(-1)`.
3. **Click-Through + Native Drag-and-Drop via Two-Phase `SetWindowRgn`:**
   - `WS_EX_TRANSPARENT` was rejected because it hides the window from OLE `IDropTarget`, breaking drag-to-pill (`FILE-1`).
   - `WM_NCHITTEST -> HTTRANSPARENT` was rejected because Win32 only passes clicks through to same-thread windows.
   - Instead, `CreateRoundRectRgn` + `SetWindowRgn` clips hit-testing in `win32k` across processes so pixels outside the pill reach browser tabs underneath (`SHL-2`) while pixels inside the pill accept both hover/click and native `DragOver`/`Drop`!
   - **Two-phase update:** expands `SetWindowRgn` with +16px overshoot *before* growing springs and tightens to exact bounds (+2px transparent AA pad) inside `CompositionScopedBatch.Completed` after shrinking. Zero 120 Hz region thrashing.
4. **Non-Activating Overlay & Focus Restore (`SHL-4`, `SHL-5`):** `WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE` + `WM_MOUSEACTIVATE -> MA_NOACTIVATE` via `WinUIEx.WindowMessageMonitor`. Entering `Command` captures `GetForegroundWindow()`, clears `WS_EX_NOACTIVATE`, activates; leaving `Command` re-applies `WS_EX_NOACTIVATE` and calls `SetForegroundWindow(previousHwnd)`.
5. **GPU Composition Springs (`MOT-1`, `MOT-2`):** A single `CompositionRoundedRectangleGeometry` clips `PillClipHost`, horizontally centered on the GPU via `ExpressionAnimation`, animated with `SpringVector2NaturalMotionAnimation` (`DampingRatio = 0.7`, `Period = 50ms`, `InitialValue = null` for seamless mid-flight velocity preservation). Inner views stay at their natural layout size so text never stretches.

## Native AOT vs ReadyToRun Finding (Milestone 0)

- `Island.Core`, `Island.Storage`, and `Island.Ai` are marked `IsAotCompatible=true` with `[JsonSerializable]` source-generated `JsonSerializerContext` for zero-reflection serialization.
- Because `PdfPig`, `DocumentFormat.OpenXml`, and `ColorCode.WinUI` still carry reflection/trimming dependencies, Release MSIX builds ship with **ReadyToRun (`PublishReadyToRun=true`)** per PRD §12's explicit fallback guidance while keeping startup well under 2 seconds (`PERF-8`).

## Tuned Spring Parameters (PRD §5.2)

| Token | Damping | Period |
|---|---|---|
| `spring.size` | `0.7` | `50 ms` |
| `spring.move` | `0.8` | `50 ms` |
| `spring.playful` | `0.6` | `60 ms` |
