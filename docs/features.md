# Feature reference

What Islewatch does today, in detail. IDs such as `WAT-1` point to the requirement in the [product spec](PRD.md). For a short overview, see the [README](../README.md). Known problems are in the [changelog](../CHANGELOG.md).

## The notch (`SHL-1` to `SHL-10`, `MOT-1` to `MOT-5`)

- Six sizes: `Resting`, `Alert`, `Peek`, `Command`, `Panel` and `Drop`. It hides for full-screen apps and presentations.
- Hangs from the top edge of the screen: flat on top, with small curves where it meets the edge and round bottom corners.
- Spring animations run on the GPU. A new state redirects the running animation instead of restarting it, and text never stretches.
- Clicks outside the notch reach the app underneath. Files can still be dropped on it.
- Works across several monitors with different scaling. Only one copy runs, with a tray icon.

## Music (`MED-1` to `MED-5`)

- Shows what is playing in any app that supports Windows media controls, with cover art.
- Play, pause, next, previous and seek. You can switch between players.
- The accent colour comes from the cover art and is checked for a 4.5:1 contrast ratio.
- An optional alert on each song change lasts 2.5 seconds.

## Messages (`MSG-1` to `MSG-7`)

- Shows notifications from other apps. Each app can be set to Show, Quiet or Never.
- Message text can be hidden, leaving only the app name.
- More than 3 messages from one app within 10 seconds become one.
- Dismissing a message here also removes it from the Windows notification centre.
- Alerts for new messages need the packaged build.

## Running tasks (`RUN-1` to `RUN-5`)

- Lists the same open windows as `Alt+Tab`. Click one to switch to it.
- Up to 5 timers, created by typing `10 min tea`. They survive a restart.
- Alerts for due tasks and note reminders.
- Shows the top 3 apps by processor and memory, measured only while the list is visible.

## Search (`SRC-1` to `SRC-7`)

- Searches installed apps, files, notes, Windows settings and open windows as you type.
- Offline calculator and unit converter: `15% of 2400`, `72 F in C`.
- Uses Everything as an extra file source if its command-line tool, `es.exe`, is on your `PATH`.

## Smart copy (`CPY-1` to `CPY-6`)

- Recognises web addresses, errors and stack traces, tables, tracking numbers, dates, addresses, amounts of money, text in another language, and long text.
- Runs entirely on your PC. Password managers and private clipboard formats are skipped before any text is read.
- Offers steps such as removing tracking parts from a link or saving a table as CSV.

## Watch this (`WAT-1` to `WAT-8`)

- Draw a box over a progress bar or any part of a window. It keeps watching when the window is covered.
- Estimates the time left after 5 readings, and reports when something is stuck or out of sight.
- Checks less often when nothing changes. Images stay in memory and are never saved.
- Up to 3 watches at once.

## AI (`AI-1` to `AI-10`)

- Uses the official Anthropic .NET SDK: `claude-haiku-5-5` for quick tasks, and `claude-opus-5-6` for harder ones and web answers with sources.
- Ask, summarise (text, PDF, Word, plain text and Markdown), rewrite, translate and explain.
- Replace puts the result back only if the original window and selection are still there.
- Reply for me drafts an answer in your tone from samples you provide. It never sends anything.
- Brain dump to plan turns loose notes into separate tasks.
- Screenshot to something useful gives a CSV table, an `.ics` calendar file, an explanation of an error, or clean text.

## Sticky notes (`NOTE-1` to `NOTE-11`, `DEV-1` to `DEV-5`, `RES-1` to `RES-4`)

![The panel open on the Notes tab, with a list of four notes on the left and a packing list open on the right.](images/notes.png)

- Four types: text, checklist with a progress count, code with exact spacing, and source notes that keep the page link and your own thoughts.
- Each note has its own colour, font, size and see-through level, and can have a reminder.
- Pinned notes remember their place on each monitor. A note can appear only when a chosen app or window is active.
- Warns when a note looks like it contains a password, token or private key.
- Collect mode saves every copy as a source note until you stop it.
- Full-text search, a 30-day bin, templates, and Markdown export.

## File shelf (`FILE-1` to `FILE-11`)

![Dragging a file onto the notch shows four targets: Hold, Ask AI, Note and Copy path.](images/file-shelf.png)

- Drop files on the notch to hold them, ask the AI about them, attach them to a note, or copy their path.
- Drag one item or all of them out again. This copies by default; hold `Shift` to move.
- Removing an item from the shelf never deletes the file.
