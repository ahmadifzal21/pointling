# First-run setup 1.3.0 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship Pointling 1.3.0: a download page that says which file to take, a Setup with no .NET or admin step, a short
set-up-first tour, Pointling visible in screen shares during the very first tour only, and a meeting notes window that
can minimize and close without losing a meeting.

**Architecture:** Four parts built in order on one branch, each in its own file: (A) release scripts, workflow and docs
(no C#), (B) the meeting notes window, (C) the guide tour and its setup helpers (config defaults, executable lookup,
installers, meeting transcription card), (D) one owner of the window capture setting, switched by the first-run guide
session. Every task leaves the full test suite green.

**Tech Stack:** C# / .NET 10 WPF (`windows/Clicky.Windows`), xUnit + coverlet (`windows/Clicky.Windows.Tests`),
PowerShell 7 scripts, GitHub Actions, Velopack (`vpk`), Win32 interop.

**Spec:** `docs/superpowers/specs/2026-12-08-first-run-setup-design.md` (approved by the owner on 8 Dec 2026). Read it
with this plan; it holds the reasons.

**Part files (the tasks):**
- Part A: `docs/superpowers/plans/2026-12-08-first-run-setup-part-a-release.md` (Tasks A1–A7)
- Part B: `docs/superpowers/plans/2026-12-08-first-run-setup-part-b-meeting-window.md` (Tasks B1–B5)
- Part C: `docs/superpowers/plans/2026-12-08-first-run-setup-part-c-tour.md` (Tasks C1–C12)
- Part D: `docs/superpowers/plans/2026-12-08-first-run-setup-part-d-screen-sharing.md` (Tasks D1–D4)

## Global Constraints

- Gate: `cd windows; dotnet test Clicky.Windows.Tests -p:CollectCoverage=true -- xUnit.ParallelizeTestCollections=false`
  passes with 100% line and branch coverage. One class: `cd windows; dotnet test Clicky.Windows.Tests --filter "FullyQualifiedName~ClassName"`.
- Win32, registry and process calls sit behind seams; only thin real-call wrappers get `[ExcludeFromCodeCoverage]`
  (with a `Justification`), following the existing patterns.
- Everything a user sees says "Pointling"; data folders keep the name Clicky.
- Guide text lint (`GuideScriptTests`): titles at most 5 words, bodies at most 26 words, at most 7 steps showing in a
  chapter.
- The tour never speaks and never moves on by itself. The guide card, the tray panel and the meeting window never take
  focus.
- guide.json files written by older versions still load with their progress and `firstRunOffered`.
- Velopack packId `PointlingApp` and the releases repo `https://github.com/ahmadifzal21/pointling-releases` stay.
- Never `git add -A`; stage exactly the files the task names. Every commit message ends with a blank line and
  `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- Nothing outward-facing without the owner's yes: no push, pull request, workflow run, release edit, repo setting or tag
  (all of those are in Phase 7). Real-app checks that take over the desktop or install anything are in Phase 6.
- Line numbers in the part files are from main at `5e38751`. Earlier tasks shift them: find code by the quoted text.
- AGENTS.md conventions apply (long clear names, comments only for the why, no changes beyond the task).

## Review Focus

1. **Updating from 1.2.1 (framework-dependent) to 1.3.0 (self-contained).** Pointling must start with its settings,
   history and guide.json intact. The updater reads GitHub, so this can't be tried before the tag: Phase 7 has the
   owner update an installed 1.2.1 copy right after tagging, before telling anyone.
2. **A PC with an older Visual C++ runtime installed.** Pointling must load its own copies. Phase 6 step 4 checks every
   `vcruntime140*`, `msvcp140*` and `vcomp140` module comes from Pointling's folder or its subfolders, after a
   dictation (Whisper) and a clean-up run (LLamaSharp), whose DLLs under `runtimes\` search their own folder.
3. **Claude Code or Codex installed while Pointling runs, from the user's own terminal.** The next question must work
   without a restart. Task C2's test covers the lookup every caller uses (`CliChatProcess`, `ClaudeSessionProcess`,
   `AgentJobManager`, the sign-in probe).
4. **Many Pointling captures during the first tour** (a walkthrough samples every 150 ms). Windows must always end in
   the state the tour says: never stuck hidden during it, never left visible after it. Task D1's test covers nested
   captures, a capture that throws, and the tour ending mid-capture.
5. **The key box for a keyless meeting service closed by its own ✕ or Esc instead of Cancel.** The provider stays and
   the card says no key was saved. Task C8's test closes the window directly (`Close()`), which covers every way it
   closes.

## Cross-part interfaces (decided here; the part files follow them)

- **B → C:** `GuideMeetingPanel.StopText` ("Stop & save") and `GuideMeetingPanel.StopId` ("Guide.Meeting.Stop") don't
  change, and only the header's Stop & save button carries the id. `GuideTargetResolver.Resolve` returns null for an
  element of a minimized window. The `MeetingPanelWindow` internal constructor gains a fourth parameter
  `Action<IntPtr, bool> setTaskbarButtonFlashing` (tests pass `(_, _) => { }`).
- **C changes `GuideMeetingPanel.Watch`** to one parameter in Task C10 and updates every caller, including the tests Part
  B added (`MeetingPanelWindowTests.Close_WhileRunning_AsksInARow_ItsStopAndSaveIsTodays_ThenClosesOnceSaved` and
  `GuideDictateAndMeetingsTests.StopAndSave_InAMinimizedPanel_IsNotFound`).
- **C → D:** `ClickyGuide.OfferFirstRun` still calls `Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun)` only
  when `ShouldOfferFirstRun` is true; `ShowMeAround` still starts with `GuideTrigger.Tray`; `GuideRunner.Closed` still
  fires on ×, Later, Done and Skip on the finish card. Part C writes the last card's sentence.
- **B → D:** the meeting window keeps `Overlay.CaptureExclusion.Exclude(handle, "meeting panel")` in
  `OnSourceInitialized`; Part D's tests build it with Part B's four-parameter constructor.
- **A:** no C#. It touches `README.md`, the install step of `docs/windows-guide.md`, the release rows of `AGENTS.md` and
  `CREDITS.md`.

## Phase 0: Worktree and baseline

- [ ] Create the worktree `.claude/worktrees/first-run-setup` on a new branch `feature/first-run-setup-1.3` from main
  (`5e38751`), following superpowers:using-git-worktrees.
- [ ] Copy the spec and the five plan files from the main checkout's `docs/superpowers/` into the worktree and commit
  them: `git add docs/superpowers/specs/2026-12-08-first-run-setup-design.md docs/superpowers/plans/2026-12-08-first-run-setup*.md`,
  message "Add the 1.3.0 first-run setup design and plan".
- [ ] Baseline: run the gate in the worktree. Record the test count, coverage and run time.

## Phases 1–4: the parts

| Phase | Part | Tasks |
|---|---|---|
| 1 | A: download page, release, self-contained | A1–A6 (A7 waits for Phase 7) |
| 2 | B: meeting notes window | B1–B5 |
| 3 | C: the first-run tour | C1–C12 |
| 4 | D: screen sharing in the first tour | D1–D4 |

## Phase 5: Whole-branch review

- [ ] The gate passes at 100% line and branch coverage.
- [ ] A fresh reviewer (superpowers:requesting-code-review) checks the whole branch against the spec and this plan.
  Fix what it finds, then rerun the gate.

## Phase 6: Real-app checks, owner present

Ask the owner to quit Pointling (one instance per Windows user) and keep hands off the PC for about 20 minutes. Use the
verify-clicky-windows skill with an isolated config. Record each result for the pull request.

1. **The tour (C):** a first launch runs Welcome → Set up (Pick your AI, Pointling's voice with the Python note, Meeting
   transcripts) → Try it: talk (Hold to talk, Talk hands-free, Prefer typing?) → Try it: dictate → Try it: meeting
   notes → You're all set. The Set up cards show the speech model download while it runs.
2. **Screen sharing (D4):** during the first tour a PowerShell `CopyFromScreen` screenshot shows the card and the cursor,
   while tray > Save debug screenshots doesn't. After ×, `CopyFromScreen` no longer shows them, also after tray > Show
   me around….
3. **Meeting window (B1, B3, B4),** Notepad standing in for the call:
   - – keeps Notepad in front and typing; the taskbar shows "Pointling meeting notes" with Pointling's icon, and the
     button goes when the window closes.
   - Clicking the taskbar button brings the window back at the same spot, and it isn't the foreground window afterwards
     (`GetForegroundWindow`); keys typed afterwards don't reach it.
   - A `CopyFromScreen` screenshot while hovering the taskbar button and while holding Alt+Tab shows none of the
     window's text.
   - A ready suggested answer while minimized flashes the taskbar button; bringing the window back stops it.
   - ✕ asks; Keep running keeps the meeting; Stop & save saves; ✕ then closes. Tray > Stop meeting notes keeps ✕ greyed
     until saved. The taskbar's Close window asks like ✕.
   - **If – moves the focus, the taskbar button doesn't bring the window back, the window becomes the foreground window,
     or a thumbnail shows the notes: stop and ask the owner.** The spec's fallback is the pill above the clock; don't
     build it without the owner's answer.
4. **Self-contained build (A2):** `pwsh -File windows\publish.ps1 -Installer -Version 1.3.0-test -Smoke` (it moves the
   mouse) ends with `SMOKE PASSED`. Start `windows\publish\<sha>-selfcontained\Pointling.exe`, ask a question (it hears
   and speaks), dictate a sentence (Whisper) with the clean-up model on (LLamaSharp), then run
   `(Get-Process Pointling).Modules | ? ModuleName -match '^(coreclr|vcruntime140|msvcp140|vcomp140)' | Select ModuleName, FileName`:
   every path is in that folder or its subfolders, none in `Program Files\dotnet` or `System32`. Don't run the Setup on the owner's
   account: it would replace an installed 1.2.1 that Review Focus 1 needs.
5. **Install button (C3, C6):** only if the owner has a Windows account or PC without Claude Code or Codex: Install
   installs it and the card ticks without restarting Pointling. Otherwise rely on the C2 and C3 tests.

## Phase 7: Owner decisions

- [ ] superpowers:finishing-a-development-branch: the owner picks push + pull request, merge, keep or discard.
- [ ] After a push, with the owner's yes: `gh workflow run release.yml --ref feature/first-run-setup-1.3`. Expected:
  green; the self-test step prints the runner's `Microsoft.VC14*.CRT` folder; Publish, the C++ step, Pack, Upload and
  the `notes` job are skipped.
- [ ] Task A7, each item only with the owner's yes.
- [ ] The owner tags `v1.3.0`. Then A7 Step 4's checks, and the owner updates an installed 1.2.1 copy and runs the
  module check on it (Review Focus 1) before announcing.
