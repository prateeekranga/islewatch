# PRD: AI island for Windows

| | |
|---|---|
| Document | Revision 2, 27 December 2026 |
| Status | Ready to build. Items marked **[Assumption]** are defaults you can change |
| Product name | Not chosen. Code uses the placeholder `IslandApp` |
| Platform | Windows 11 (build 22000 or later), x64 and ARM64 |
| Stack | C#, .NET 10, WinUI 3 (Windows App SDK 2.7), MSIX |

**How to use this file.** Build the milestones in section 14 in order. Each requirement has an ID such as `MED-3`; use it in commits, issues and tests. **P0** means version 1.0 cannot ship without it. **P1** means it should be in 1.0 but may slip to 1.1. Anything in section 3.3 is out of scope for 1.0.

## Contents

1. Product summary
2. Users and jobs
3. Scope
4. The island: sizes and behaviour
5. Visual design and motion
6. Feature requirements
7. AI system
8. Architecture
9. Windows integration
10. Data and settings
11. Privacy and security
12. Speed and quality targets
13. Testing
14. Build plan
15. Release
16. Success measures
17. Risks
18. Assumptions and open questions
19. Sources
20. Change log

---

## 1. Product summary

A small black pill sits at the top centre of the Windows screen. It grows smoothly into a music player, a message, a task list or an AI search bar, then shrinks back.

**Promise:** the island keeps track of your work so you don't have to.

**Why it can win.** At least 13 Windows island apps exist and most are free [S1]. Music, timers, file shelves and clipboard history are common. This product leads with three things instead:

1. **Watch this:** draw a box around anything on screen and be told when it finishes, changes or gets stuck.
2. **Smart copy:** copy something and the likely next step appears at once.
3. **AI on whatever you selected:** in any app that allows it, from one shortcut.

**Principles, in priority order.** When two conflict, the higher one wins.

1. **Never in the way.** It does not steal focus, block clicks or cover full-screen content.
2. **Instant.** Local actions never wait for the network.
3. **Ask before acting.** The AI never sends, deletes or overwrites anything without a click.
4. **One moving shape.** The pill changes size; separate windows do not pop up. The one exception is a sticky note the user chooses to pin.
5. **Quiet by default.** It moves only when there is something worth knowing.

## 2. Users and jobs

| User | Situation | Job to be done |
|---|---|---|
| Creator | Exports video and uploads files all day | "Tell me when it's done so I can stop checking" |
| Office worker | Many chats, emails and documents | "Help me reply and rewrite without switching to a chat website" |
| Student | Reads, takes notes, juggles deadlines | "Explain this, and turn my messy thoughts into a plan" |
| Developer | Long builds, error messages | "Watch the build and explain the error" |
| Developer | Snippets, commands and to-dos scattered across files | "Keep this next to the project it belongs to" |
| Content researcher | Collects quotes, links and images from many pages | "Save this with its source, so I can cite it later" |
| Anyone moving files | Dragging between overlapping windows and folders | "Hold these for a second while I find where they go" |

**Core story.** Sam starts a video export, presses the shortcut, picks *Watch this* and draws a box around the progress bar. The pill shows 34%. Sam copies an error from another app and the pill offers *Explain*. A message arrives, drops out of the pill, and shrinks away. At 100% the pill opens with a gentle bounce: "Export finished".

## 3. Scope

### 3.1 Version 1.0

| Area | Included | Priority |
|---|---|---|
| Island shell | Six sizes, motion, shortcut, click-through, full-screen hiding, multi-monitor | P0 |
| Music | Now playing and controls | P0 |
| Messages | Notifications from other apps | P0 |
| Running tasks | Open apps, timers, top CPU and memory users | P0 |
| Search | Apps, files, settings, calculator, web | P0 |
| AI actions | Ask, plus summarise, rewrite, translate, explain, web answer | P0 |
| Smart copy | Dates, errors, tables, links, tracking numbers and more | P0 |
| Watch this | Progress, change and stuck detection | P0 |
| AI tools | Reply for me, brain dump to plan, screenshot to something useful | P0 |
| Sticky notes | Text, code, checklist and source notes; pin to desktop; search; templates | P0 |
| File shelf | Drop files on the pill to hold them, drag them out anywhere, or drop onto an action | P0 |

### 3.2 Version 1.1

Dictation and battery status (moved from 1.0 to make room for notes and the shelf), the notes and shelf items marked 1.1 in 6.11 and 6.12, Pick up where I left off, Pomodoro, volume and brightness pop-ups, calendar, two-minute meeting brief, meeting helper, ask my files, next small step.

### 3.3 Not in 1.0

- Clipboard history, lyrics, widgets, desktop pets, themes
- Accounts, cloud sync, team features, a hosted AI plan
- Windows 10, macOS, Linux, mobile
- AI that clicks or types in other apps by itself
- A full Task Manager replacement

## 4. The island: sizes and behaviour

### 4.1 Sizes

Sizes are in effective pixels (Windows scales them per monitor). They are starting values to tune in milestone 0.

| State | Size (W × H) | Corner radius | Shows | Takes keyboard focus |
|---|---|---|---|---|
| `Resting` | 180 × 36 | 18 | Time, or cover art and a small sound wave; up to 2 activity dots | No |
| `Alert` | 380 × 84 | 28 | One message, result or warning | No |
| `Peek` | 420 × 132 | 32 | Player controls, timers, watches | No |
| `Command` | 680 × 64, grows to 680 × 460 with results | 28 | Search and AI | **Yes** |
| `Panel` | 720 × 420 | 36 | Tabs: Now, Tasks, Messages, Notes, Shelf, AI | Only after a click |
| `Drop` | 520 × 120 | 32 | Drop targets while something is being dragged | No |

`Hidden` is an extra, invisible condition used for full-screen apps.

### 4.2 Transitions

| From | Trigger | To |
|---|---|---|
| `Resting` | Mouse stays over the pill for 120 ms | `Peek` |
| `Resting`, `Peek` | An event arrives | `Alert` |
| `Peek` | Click | `Panel` |
| `Peek` | Mouse leaves for 300 ms | `Resting` |
| Any visible state | Something is dragged onto the pill | `Drop` |
| `Drop` | Item dropped | `Alert` with the result for 2 seconds, then `Resting` |
| `Drop` | Drag leaves or is cancelled | Previous state |
| `Alert` | 5 seconds pass and the mouse is not over it | `Resting` |
| `Alert` | Mouse over | Stays open; timer restarts on leave |
| Any visible state | Main shortcut | `Command` |
| `Command` | Escape with text in the box | Clears the text |
| `Command` | Escape with an empty box, or a click elsewhere | `Resting` |
| `Panel` | Escape, or a click elsewhere | `Resting` |
| Any | A full-screen app takes over that monitor | `Hidden` |
| `Hidden` | Full-screen app closes | `Resting` |

### 4.3 Which event wins

One event is shown at a time. Higher priority replaces lower; equal priority waits in a queue of up to 5.

| Priority | Events |
|---|---|
| 1 | Watch finished or stuck, timer finished |
| 2 | Result the user asked for (AI answer, screenshot result) |
| 3 | Smart copy suggestion |
| 4 | Message from another app |
| 5 | Song change; battery (1.1) |

More than 3 messages from one app within 10 seconds become one: "4 messages from Teams".

### 4.4 Shell requirements

| ID | Requirement | Priority |
|---|---|---|
| SHL-1 | The pill sits at the top centre of the chosen monitor, 6 px from the edge, above other windows | P0 |
| SHL-2 | Clicks outside the visible shape reach the app underneath | P0 |
| SHL-3 | It does not appear in the taskbar or Alt+Tab | P0 |
| SHL-4 | It never becomes the active window except in `Command`, or in `Panel` after a click | P0 |
| SHL-5 | On leaving `Command`, focus returns to the window that had it | P0 |
| SHL-6 | It hides when a full-screen app covers its monitor, and when Windows reports presentation mode | P0 |
| SHL-7 | It handles monitors being added, removed or rescaled without a restart | P0 |
| SHL-8 | The user can choose the main monitor (default), the monitor with the mouse, or a fixed monitor | P1 |
| SHL-9 | Only one copy runs. A second launch opens `Command` in the first | P0 |
| SHL-10 | A tray icon offers Settings, Pause for 1 hour, and Quit | P0 |

### 4.5 Shortcuts

| Action | Default | Notes |
|---|---|---|
| Open search and AI | `Alt+Space` | Other launchers use this too. If it is taken, first run asks for another |
| Act on selected text | `Alt+Shift+Space` | Opens `Command` with the selection attached |
| Watch this | `Alt+Shift+W` | Starts area selection |
| Screenshot to something useful | `Alt+Shift+S` | Starts area selection |
| New sticky note | `Alt+Shift+N` | Opens ready to type |
| Save selection as a note | `Alt+Shift+C` | Keeps the source when it is known |
| Dictation (1.1) | Hold `Alt+Shift+D` | Records while held |

## 5. Visual design and motion

### 5.1 Look

| Token | Value |
|---|---|
| `surface.rest` | `#000000`, fully opaque |
| `surface.panel` | `#0B0B0D` at 88% over acrylic |
| `text.primary` / `text.secondary` | `#FFFFFF` / `#FFFFFF` at 64% |
| `accent.default` | `#4C9BFF`; replaced by cover-art or sending-app colour |
| `status.good` / `warn` / `bad` | `#34C77B` / `#FFB340` / `#FF5C5C` |
| Font | Segoe UI Variable: 13 body, 15 title, 11 caption |
| Spacing | 4 px grid; 16 px inside padding |
| Icons | Segoe Fluent Icons or your own set. Do not copy Apple's icons |

### 5.2 Motion

| Token | Damping | Period | Used for |
|---|---|---|---|
| `spring.size` | 0.7 | 50 ms | Width, height, corner radius |
| `spring.move` | 0.8 | 50 ms | Position |
| `spring.playful` | 0.6 | 60 ms | "Finished" moments only |

- MOT-1: A new state redirects the running animation from its current position. It never jumps or waits (P0)
- MOT-2: Text is never stretched while the shape changes (P0)
- MOT-3: If Windows animations are off, shapes change instantly and content fades for 100 ms (P0)
- MOT-4: Nothing animates in `Resting` unless music is playing or a watch is active (P0)
- MOT-5: The sound wave stops when music pauses, the pill is hidden or the PC is on battery saver (P0)

### 5.4 Accessibility
- ACC-1: Everything can be done by keyboard, with a visible focus ring (P0)
- ACC-2: Narrator reads alerts politely, without interrupting speech (P0)
- ACC-3: Layout survives 200% text size (P1)
- ACC-4: Colour is never the only signal (P0)

## 6. Feature requirements

- 6.1 Music: MED-1..MED-5
- 6.2 Messages: MSG-1..MSG-7
- 6.3 Running tasks: RUN-1..RUN-5
- 6.4 Search: SRC-1..SRC-7
- 6.5 Smart copy: CPY-1..CPY-6
- 6.6 Watch this: WAT-1..WAT-8
- 6.7 AI actions: AI-1..AI-10
- 6.8 AI tools: Reply for me, Brain dump to plan, Screenshot to something useful
- 6.10 First run: 6 skippable screens
- 6.11 Sticky notes: NOTE-1..NOTE-11, DEV-1..DEV-5, RES-1..RES-4
- 6.12 File shelf: FILE-1..FILE-11

## 7-14 Summary
- Models: Quick `claude-haiku-5-5`, Deep `claude-opus-5-6`, official `Anthropic` NuGet 13.x.
- Architecture: `Island.App`, `Island.Core` (zero Windows refs), `Island.Windows`, `Island.Features`, `Island.Ai`, `Island.Storage`, `tests/Island.Core.Tests`, `tests/Island.Windows.Tests`, `tests/Island.Ai.Evals`, `tools/PerfProbe`.
- Privacy & Security: SEC-1..SEC-11, Clipboard privacy formats 9.4.
- Performance: PERF-1..PERF-10, REL-1.
- Milestones: 0 through 6.
