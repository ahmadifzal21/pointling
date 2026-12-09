# First-run setup, download page and meeting window: design

Date: 8 Dec 2026. Status: draft for the owner's approval. Ships as **Pointling 1.3.0**.

## Why

Users told the owner that installing Pointling and getting through the first-run setup is bad. Today:

- Someone landing on the code repo ([ahmadifzal21/pointling](https://github.com/ahmadifzal21/pointling)) is told to build
  from source. The README never links to the installer, and the repo's Releases tab is empty (releases live in
  [ahmadifzal21/pointling-releases](https://github.com/ahmadifzal21/pointling-releases)).
- On the releases page, each release has no description and five files, only one of which is for people. Its
  "Source code" zip is the download page's README, not Pointling's code.
- Setup stops on any PC without the .NET 10 Desktop Runtime: it asks to download it, Microsoft's installer needs
  administrator rights, and sometimes Windows asks for a restart after which Setup has to be run again. Company
  laptops without admin rights can't get past it.
- Pointling's speech, voice and model files also need Microsoft's Visual C++ runtime, which Setup never checks for.
  On a PC without it, Pointling installs but can't hear or speak.
- The first-run tour can run to 26 cards and asks for the AI that answers near the end (or only after the first
  question fails).
- Clients lose time on WSL and other low-level tools. Pointling uses the Windows version of Claude Code or Codex, so a
  copy inside WSL is invisible to it; neither tool needs WSL any more, but the tour's Codex card sends people to
  OpenAI's docs, which offer a WSL route.
- After a fresh Claude Code install, the tour keeps saying "Not installed" until Pointling restarts: Pointling only
  searches the folder list (PATH) it had when it started (`AI/CliChatProcess.cs`, `ResolveExecutablePath` with the
  process PATH).
- The owner sets up many clients over Teams, but sees nothing of Pointling on their shared screen: every Pointling
  window is hidden from screen capture (so Pointling's own screenshots never show itself), and Teams obeys the same
  Windows setting.
- The meeting notes window sits on top of the call's own buttons, can't shrink, and can only be dismissed with
  Stop & save, then Open notes. People drag it around.

Success: a new user goes from the download link to a working Pointling with no admin prompt, no .NET step, no WSL, a
short tour that sets up first and then lets them try each key, and the owner can watch the first tour over Teams.

## What we're building

1. **Download page**: the code repo and the download repo link to each other; every release says which file to
   download, what's new, and where its source code is.
2. **Setup without a .NET step**: Pointling ships with .NET and Microsoft's C++ runtime inside it (a self-contained
   build).
3. **The new first-run tour**: set up first (AI, voice, meeting transcripts), then try each key. 11 cards, 13 if the
   AI still needs installing and signing in.
4. **Setup help over screen sharing**: during the very first tour only, Pointling shows up in screen shares.
5. **Meeting notes window**: minimize and close buttons.

## Goals

- Anyone on either GitHub page finds the installer in one click and understands which file to take.
- Setup needs no administrator rights, no .NET or C++ runtime install and no restart.
- The tour sets up the AI, the voice and meeting transcription before anything is tried, while the speech models
  download in the background, then has the user try talking, hands-free, typing, dictation and meeting notes.
- Installing Claude Code or Codex is one button, never WSL, and Pointling notices the install without a restart.
- The owner can see the tour, Pointling's cursor and its drawings in a Teams screen share during the client's first
  tour.
- The meeting notes window can get out of the way (minimize) and be closed without losing a meeting.

## Non-goals

- Code-signing the installer. The "Windows protected your PC" warning stays; the download page explains it.
- An ElevenLabs (or any cloud) voice for Pointling. ElevenLabs here means meeting transcription only.
- A separate download website. GitHub itself is the download page.
- Moving downloads and updates into the code repo (installed copies look for updates in pointling-releases).
- A dictation model question in the tour, or switching to the lighter clean-up model automatically on PCs without a
  graphics card. The default stays; Settings > Dictation has the choice.
- The backup AI in the tour. It stays in Settings and the tray menu.
- Running a CLI that lives inside WSL.

## Anti-goals (would be failures even if everything "works")

- Pointling visible in screen shares outside the first tour, or a switch, setting or tray item that turns it on.
- The meeting notes window ever showing in a screen share (it shows other people's words).
- Pointling's own screenshots (what the AI sees) showing Pointling's cards or cursor.
- An installer or command run without the user's click, or without the card saying what it installs.
- Existing users losing settings, guide progress or automatic updates.
- A meeting ending, or its notes being lost, because of a stray click on the new buttons.
- The meeting window or the tour card taking focus away from the app the user is in.

## Constraints

- **Repo rules (AGENTS.md):** everything the user sees says Pointling; data folders keep the name Clicky; long clear
  names; no changes beyond what's asked.
- **Tests:** the test project's gate is 100% line and branch coverage
  (`dotnet test Clicky.Windows.Tests -p:CollectCoverage=true -- xUnit.ParallelizeTestCollections=false`). Win32 calls
  sit behind seams; only thin real-call wrappers get `ExcludeFromCodeCoverage`, as the code already does.
- **Guide text lint (GuideScriptTests):** titles of at most 5 words, bodies of at most 26 words, at most 7 steps
  showing in a chapter at once.
- **The tour never speaks** and never moves on by itself; a step ends when the user does it or presses a button
  (owner decision, 4 Dec).
- **Non-activating windows:** the guide card, the tray panel and the meeting window never take focus.
- **guide.json compatibility:** progress files written by older versions must still load. They store chapter names
  as camelCase strings (`welcome`, `talk`, `dictate`, `meetings`, `keys`, `signIn`); a value the enum doesn't know
  makes `GuideProgress.Load` start fresh today, which would reset progress.
- **Releases:** Velopack packId `PointlingApp` and the releases repo URL stay (installed copies depend on both). A tag
  `vX.Y.Z` on the code repo runs `.github/workflows/release.yml`. Never `git add -A` in the main checkout.
- **GitHub changes outside a commit** (release notes edits, repo settings) are public; the builder asks the owner
  before making them.

## Approaches considered

| Part | Considered | Chosen | Decided by |
|---|---|---|---|
| Download page | **A.** Keep both repos and link them both ways. **B.** One repo for everything (installed copies look for updates in pointling-releases, so both repos would need every release until all copies updated; a copy that missed the changeover stops updating). | A | Owner |
| .NET | **Self-contained** (.NET inside Pointling; Velopack's docs recommend it). **Keep** Setup's .NET step (admin prompt, possible restart). | Self-contained | Owner |
| C++ runtime | **App-local**: copy Microsoft's six runtime files beside `Pointling.exe`. **Velopack's vcredist prerequisite** (the same admin prompt the .NET step had). **Leave it** (no hearing or voice on PCs without it). | App-local | Builder's call |
| Backup and hard-question AI for new users | **No defaults**: every question goes to the AI picked in the tour. **Keep the backup card** in the tour. **Clear both on every pick** (would also wipe an existing user's choices when they rerun the tour). | No defaults | Builder's call |
| Meeting window ✕ during a meeting | **A.** Ask first. **B.** Just hide it, notes keep running. **C.** Stop and save at once. | A | Owner |
| Meeting window – | **Taskbar**, like any Windows window. **Pill** above the clock that keeps a timer on screen. | Taskbar | Builder's call (owner saw both) |
| Screen sharing | **Automatic** during the first tour only. **A switch** the client turns on. | Automatic, first tour only, no switch anywhere | Owner |
| Tour | **Reorder and trim the existing guide card tour.** **A separate setup window** for the choices, then the card for "try it" (same number of clicks, a second look to build and keep). | Existing card tour | Builder's call; the owner approved the mockup built on the card |
| Installing the AI | **One Install button** running the vendor's official Windows installer in a visible PowerShell window. **Copy and paste** the command (today). | Install button | Owner approved the mockup |

---

## Part 1: Download page

### Code repo README (`README.md`)

The top of the README becomes, in this order:

1. The name and the one-line pitch (as today), then the unofficial-port line.
2. A **Download for Windows** button: an image link to
   `https://github.com/ahmadifzal21/pointling-releases/releases/latest/download/PointlingApp-win-Setup.exe` (the
   file the updater also uses). The button is a small SVG committed to the repo (no third-party badge service).
   Next to it: "All versions and what's new" linking to the code repo's Releases.
3. **Install in three steps:**
   1. Download the installer (the button).
   2. Run it. Windows may show "Windows protected your PC" because the installer isn't signed yet: click **More
      info**, then **Run anyway**. No admin rights, .NET or WSL needed.
   3. Pointling appears in the tray (the ^ by the clock), and a short tour sets it up.
4. Requirements in one short list: Windows 10 2004+ or 11, 64-bit; a microphone; about 1.2 GB downloaded at first
   start; an existing Claude or ChatGPT plan, or an API key.

The current "Quick start (Windows)" section (git clone, .NET SDK, dotnet build) moves down to a **Build it yourself**
section next to Documentation. Everything else in the README stays.

### Code repo settings (outside a commit, ask the owner first)

- About sidebar: website set to `https://github.com/ahmadifzal21/pointling-releases/releases/latest`, plus a few
  plain topics (for example windows, ai-assistant, voice-assistant).

### Download repo README (pointling-releases)

- The Download section's first step links straight to the Setup file (same link as the button).
- Remove the .NET runtime sentence (no longer true) and say no admin rights are needed.
- Keep the source-code link to the code repo; add "the code for each version is linked from its release".

### Release notes, written by the release workflow

Each release gets the same notes in both repos:

```
## Download
**PointlingApp-win-Setup.exe** is the only file you need (link). The other files are for Pointling's
automatic updates.
New here? Install in three steps (link to the README section). No admin rights needed.

## What's new
(GitHub's generated list of pull requests merged since the previous version)

## Source code
The code for this version: ahmadifzal21/pointling at vX.Y.Z (link to the tag).
```

In the download repo, add one line under Source code: the "Source code" files GitHub adds to that release are only
the download page, not Pointling.

### Release workflow (`.github/workflows/release.yml`)

- Publish self-contained and pack without `--framework` (Part 2).
- A new small final job (`needs:` the release job) writes the notes and both release pages. It's the only job with
  `permissions: contents: write`, which GitHub's generate-notes API needs; the build-and-test job keeps
  `contents: read`. It:
  - builds "What's new" with the generate-notes API on the code repo (`previous_tag_name` = the latest `v*.*.*` tag
    before this one);
  - sets the download repo release's body (`gh release edit` with `RELEASES_TOKEN`);
  - creates the code repo's release for the tag, with the same notes and `PointlingApp-win-Setup.exe` attached
    (`gh release create --verify-tag`).
- `workflow_dispatch` runs still stop after the tests and publish nothing.

### Backfill (one-off, at build time, after the owner says yes)

- Notes on the three existing releases in the download repo (1.1.0, 1.2.0, 1.2.1).
- A code repo release for v1.2.1 with its Setup attached, so the Releases tab isn't empty before 1.3.0.

---

## Part 2: Setup without a .NET step (self-contained)

- `release.yml` publishes with `--self-contained true` (the csproj already sets `RuntimeIdentifier` win-x64) and
  runs `vpk pack` without `--framework net10.0-x64-desktop`. Velopack's docs say not to pass `--framework` for a
  self-contained app.
- `windows/publish.ps1 -Installer` does the same, staying in step with the workflow (today it refuses
  `-Installer -Giveaway` and packs the framework-dependent folder). The owner's everyday local publish (no switches)
  stays framework-dependent.
- **Microsoft's C++ runtime ships inside too.** A self-contained build carries .NET but not the Visual C++ runtime,
  and almost every native file Pointling ships needs it (checked 8 Dec: `onnxruntime.dll`, `onnxruntime-genai.dll`,
  `foundry_local.dll`, `foundry-local-host.exe`, and the whisper, ggml and llama files). Installing Microsoft's
  redistributable needs admin rights, and Velopack's option for it shows the same admin prompt the .NET step did. So
  the release copies the six files they import beside `Pointling.exe`, and into each subfolder whose native files
  import them (Whisper's and LLamaSharp's DLLs under `runtimes\` load with their own folder searched instead of
  Pointling's; checked 8 Dec with `NativeLibrary.TryLoad`) (Microsoft calls this app-local deployment;
  Visual Studio's redistribution terms allow it): `vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll`,
  `msvcp140_1.dll` and `msvcp140_atomic_wait.dll` from `VC\Redist\MSVC\<version>\x64\Microsoft.VC14*.CRT`, and
  `vcomp140.dll` from `...\x64\Microsoft.VC14*.OpenMP`. `release.yml` and `publish.ps1 -Installer` find those
  folders with `vswhere` by that pattern, never a fixed name: GitHub's build machine (image `windows-2025-vs2026`)
  has Visual Studio 2026 with the redistributable component, the owner's PC has Visual Studio 2022, and the folder
  names carry the version (checked 8 Dec). The step fails if a folder is missing. Windows looks in a DLL's own
  folder (or the app's) before System32, so these copies are used even where an older runtime is installed.
- **A build check instead of a clean test PC.** The owner's PC already has .NET and the C++ runtime, and Windows 11
  Home has no Sandbox or Hyper-V. So after publish, a step reads the import list of every `.dll` and `.exe` in the
  folder (for example with Visual Studio's `dumpbin /dependents`) and fails if one imports a `vcruntime140*`,
  `msvcp140*`, `vcomp140` or `concrt140` file its own folder doesn't have. A package update that needs a new runtime
  file then breaks the build, not a client's PC. (Checked 8 Dec on a trial self-contained build: it needs the same
  six files. .NET's own native files, and WPF's private `vcruntime140_cor3.dll`, need only Windows.)
- Measure and record in the PR: Setup size before (175 MB for 1.2.1) and after (expected +30 to 40 MB), and the
  size of the first update from 1.2.1.
- People on 1.2.1 update as usual; their first update to 1.3.0 is bigger because it carries .NET.
- `publish.ps1 -Smoke` must pass on the self-contained build (natives load from the folder, models load).
- Security fixes for .NET and the C++ runtime now reach people only through Pointling updates. AGENTS.md "Windows
  release" gets a line: after each monthly .NET security release, bump `windows/global.json` and tag a release. (The
  C++ runtime files come from the build machine's Visual Studio, so each release carries the newest one.)
- Docs: the install sections of `docs/windows-guide.md` and the download repo README drop the .NET step.

---

## Part 3: The new first-run tour

### The order

| # | Chapter line | Card | Done when |
|---|---|---|---|
| 1 | Welcome | **Pointling is in your tray** (kept as today; buttons Show me around / Later) | the tray icon is clicked |
| 2 | Set up | **Pick your AI**: Claude Code / Codex / API key, each with its checked state | a choice is clicked |
| — | Set up | Only if needed: **Install Claude Code** or **Install Codex**, **Sign in**, or for an API **Where is your API?** and **Add your key and model** (today's steps 5.2 to 5.7) | as today |
| 3 | Set up | **Pointling's voice**: Woof Juno / Kokoro, Read the licence (today's step 1.5, moved) | as today |
| 4 | Set up | **Meeting transcripts**: This PC / ElevenLabs / AssemblyAI / Deepgram | see below |
| 5 | Try it: talk | **Hold to talk** (today's 1.1 and 1.2 merged) | Pointling answers or points |
| 6 | Try it: talk | **Talk hands-free** (today's 1.3, kept) | as today |
| 7 | Try it: talk | **Prefer typing?** (today's 1.4, kept) | as today |
| 8 | Try it: dictate | **Dictate anywhere** (today's 2.1 and 2.2 merged; Open Notepad button) | the note lands in another app |
| 9 | Try it: meeting notes | **Try meeting notes** (today's 3.1) | a meeting starts |
| 10 | Try it: meeting notes | **Say a sentence, then stop** (today's 3.2 and 3.7 merged; points at Stop & save) | the meeting stops |
| 11 | Done | **You're all set** | Done |

Removed from the tour (still in the app): the backup AI pick and its setup (5.8 to 5.14), the dictation model step
(2.3), the meeting steps for the consent note, devices, speakers and switching service (3.3 to 3.6), and the separate
Service keys chapter (4.1 to 4.3), which the Meeting transcripts card replaces.

Chapters stay separate (Set up; Talk; Dictate; Meetings) so **Skip chapter** can skip, say, meetings. Their chapter
lines read "Set up", "Try it: talk", "Try it: dictate", "Try it: meeting notes". Progress counts steps within the
chapter, as today.

### Card words (the builder may adjust within the lint)

- **Pick your AI:** "Pointling answers with an AI you already pay for. Pick one, and Pointling sets up whatever it
  still needs." Choice states as today (Claude plan · Signed in, ChatGPT plan · Not installed, API key: OpenAI,
  Anthropic, OpenRouter or a model on this PC). The environment-key warning stays.
- **Install Claude Code:** "Press Install. PowerShell opens and installs it; it can sit quiet for a minute. No WSL,
  Git or admin rights needed." Button: **Install**.
- **Install Codex:** "Press Install. PowerShell opens and installs Codex; no WSL needed. When it asks to start Codex,
  press Enter. Pointling notices when it's done." Button: **Install**.
- **Pointling's voice:** today's words, plus one thing they leave out: when the PC has no Python 3.10 or later,
  picking Woof Juno runs python.org's installer quietly (`Voice/WoofSetup.cs`). The card says so, for example "Pick
  how Pointling sounds. Woof sets up in the background, adding Python if this PC has none. Change it later in
  Settings, Voice."
- **Meeting transcripts:** "Who writes down what people say in your meetings? This PC is free and private. A
  service needs your own key." Choices:
  - This PC: "Free, and nothing leaves your PC" (marked as the current one when it is)
  - ElevenLabs: "Best when people talk over each other · your key" ("Key saved" when it has one)
  - AssemblyAI: "Your key" / "Key saved"
  - Deepgram: "Your key" / "Key saved"
- **Hold to talk:** "Hold Ctrl + Alt, ask "What's on my screen?", then let go. Pointling answers out loud and points
  at what it means." (keys from the user's shortcut, as today; Change shortcut button kept)
- **Dictate anywhere:** "Press Open Notepad. Then press Ctrl + Alt + Space, talk, and press it again. Your words land
  in Notepad." (keys from the user's dictation shortcut; the chapter is empty when that shortcut is off, as today)
- **Say a sentence, then stop:** "Your words appear as Me. In a real call, paste the consent note in the chat
  first. Then press Stop & save."
- **You're all set:** hold the talk keys any time; right-click Pointling to type, start meeting notes or see the
  tour again; Pointling now stays hidden when you share your screen.

### Behaviour

- **While setting up, the speech models download.** The set-up cards show the download's status line from the
  existing `GuideSignal.ModelProgress` (the text the panel shows), with a thin bar when the status carries a
  percentage. When the download is done the line disappears.
- **Pick your AI** writes `jobRouting.answer` exactly as today (`SignInChapter.SetMain`, which keeps `complex` in
  step). It no longer offers a backup; `jobRouting.fallback` is left as it is.
- **New installs start with no backup AI and no separate AI for hard questions.** A new config today sets
  `jobRouting.fallback` and `jobRouting.complex` to Codex (`Configuration/ClickyConfiguration.cs`), and the tour's
  backup step was what cleared them. Without that step, someone who picks Claude Code or an API key would have every
  long or "why / explain" question sent to a Codex they don't have, and the "Codex was not found" error would send
  them to the AI chapter as if their own AI were broken. Both defaults become `null`, so every question goes to the AI
  they picked. Existing users keep theirs (the config file stores both values, nulls included). Settings and the tray
  menu still set a backup and a hard-question AI.
- **Install** runs, after the click, Windows PowerShell (the System32 path, as Sign in does) with `-NoExit` and the
  vendor's official Windows command:
  - Claude Code: `irm https://claude.ai/install.ps1 | iex` (from code.claude.com/docs/en/setup; no admin rights,
    Git for Windows optional).
  - Codex: `irm https://chatgpt.com/codex/install.ps1 | iex` with `-ExecutionPolicy Bypass`, as OpenAI's README gives
    it (github.com/openai/codex, checked 8 Dec: `powershell -ExecutionPolicy ByPass -c "irm
    https://chatgpt.com/codex/install.ps1 | iex"`). The bypass covers that one PowerShell window only. The script
    (`scripts/install/install.ps1`, read 8 Dec) installs for the current user without admin rights, puts `codex.exe`
    in `%LOCALAPPDATA%\Programs\OpenAI\Codex\bin` and adds that folder to the user's saved PATH, which the lookup
    below reads. It ends by asking "Start Codex now? [y/N]"; Enter means no.
  - The commands are fixed strings in the code, never built from user input.
- **Pointling notices the install without a restart.** A bare program name (`claude`, `codex`) is searched, in
  order, on the process PATH, then the user's and the machine's PATH as Windows has them saved now (read fresh on
  each lookup), then `%USERPROFILE%\.local\bin` (where Claude Code's installer puts `claude.exe`). A configured full
  path is used as given. The rule that a config beside the exe can't choose the executable stays. The existing 5 s
  polls on the install and sign-in steps then see the new program.
- **A blocked install.** When the 15-minute poll gives up on an install step, its hint says: still not installed? A
  company PC may block installs; press Back and choose API key, which needs nothing installed.
- **Meeting transcripts** does what the tray's Meeting transcription menu does
  (`TrayContextMenu`, `meetingServiceKeyRequested` in `App.xaml.cs`):
  - This PC sets `meeting.transcription.provider` to local. The step is done.
  - A service that already has a key: sets the provider to it. The step is done.
  - A service without a key: opens the existing "Add your <service> key" box (`Settings/ApiKeyDialog.cs`: key,
    prefilled model, Get a key link, Test and save). It saves the key and switches the provider only once the key
    works; that config change finishes the step. Cancel keeps the old provider; the card's hint says no key was
    saved, so meetings stay on This PC, and the user can pick again or press Next.
  - Opening the box must not happen inside the config update that a choice runs (`ClickyGuide.MakeChoice` runs
    `Choose` inside `UpdateAndSave`); the builder routes service choices to the same handler the tray uses.
  - The OpenAI- and Gemini-compatible meeting services stay in Settings > Meetings only.
- **Hold to talk** keeps everything today's 1.1 and 1.2 do: the 20 s "Keys not working?" hint, the main-AI
  pre-flight (today keyed on step id "1.2" in `GuideStepWatcher`) and the divert to the AI chapter when the AI can't
  answer. A divert reruns the Set up chapter, so the voice and meeting cards show only if they weren't chosen in this
  tour (`ShowWhen` on the remembered choices), and the user lands back on Hold to talk.
- **Chapter order and compatibility.** The runner walks chapters by enum order and assumes `SignIn` is the last one
  (`EnterFirstChapterFrom`, `CanGoBack`, `Back`). Reordering must replace those assumptions with an explicit last
  chapter. An old guide.json (with `keys`, `signIn`, `talk`...) must still load with its progress and its
  `firstRunOffered` value; `keys` may stay as an empty chapter or be ignored on load. "Show me around…" still
  resumes at the first unfinished chapter.

---

## Part 4: Setup help over screen sharing (first tour only)

### The rule (owner's words, 8 Dec)

- On automatically while the first "Show me around" is open. There's no switch for it anywhere.
- Off for good as soon as that first tour ends, whether it's finished, skipped or closed. Reopening Show me around
  later keeps Pointling hidden from screen shares, and no setting can turn it back on.
- Closing early counts as the end: "Later" on the very first card ends it.
- The meeting notes window always stays hidden.

### How it maps to the code

- "The first tour" is the guide session that `ClickyGuide.OfferFirstRun` starts (`GuideTrigger.FirstRun`). It only
  happens on a first launch (no `firstRunOffered` in guide.json and no conversation history), and `firstRunOffered`
  is saved as soon as the user acts on or closes the first card. So the window opens once and never again, with no
  new setting or file.
- It ends at the runner's `Closed` (×, Later, Done, Skip on the last card), when the guide restarts from the tray, or
  when Pointling exits. Diverts inside the session don't end it.
- A first tour left open keeps Pointling visible until it's closed or Pointling exits (a reboot, sign-out or update
  restart ends it). There's no time limit: the owner's rule has none, and the card stays on screen, so the client can
  see the tour is still going.
- While it lasts, these windows show in screen captures: the cursor overlays (Pointling's cursor, bubbles, rings and
  drawings), the guide card, the tray panel, the dictation notepad, result cards and the history peek. Windows that
  open during it start visible. When it ends, all of them go back to hidden at once. The meeting notes window is
  never made visible. (The typed-question box, Settings and the key box are ordinary windows and already show.)
- Pointling's own captures never include its windows: while the session lasts, every Pointling capture (screen
  questions, the walkthrough's screen-settle sampling, debug screenshots, anything else using the capture path) first
  hides those windows from capture, waits until the change has reached the screen, captures, then shows them again.
  Someone watching the share sees them blink for a moment; that's accepted.
- Today, four places set the capture setting themselves: `Overlay/CaptureExclusion.cs` (guide card, meeting window,
  notepad, history peek, result card), `Overlay/CursorOverlayWindow.cs` and `Tray/CompanionPanelWindow.xaml.cs`. One
  owner of the setting is needed so it can be switched for all of them, always on the UI thread that owns each window.

---

## Part 5: Meeting notes window (`Meeting/MeetingPanelWindow.cs`)

- **Two header buttons** at the right end, after Stop & save: **–** (Minimize) and **✕** (Close), with the usual
  Windows glyphs, hover colours (✕ turns red), tooltips and screen reader names ("Minimize meeting notes", "Close
  meeting notes").
- **– sends the window to the taskbar**, like any Windows window. To make that possible the window gets a taskbar
  button (title "Pointling meeting notes", Pointling's icon) while it's open. Clicking the taskbar button brings it
  back where it was. Notes keep running while it's minimized.
- **A suggested answer while minimized flashes the taskbar button**, so minimizing doesn't mean missing one. The
  flashing stops when the window comes back.
- **✕ while the meeting runs** shows a row in the window (never a separate dialog, which would take focus): "Stop and
  save your notes?" with **Stop & save** (exactly today's Stop & save) and **Keep running** (hides the row).
- **✕ while the notes are being saved** is disabled, so a failed save is never hidden. A failed save behaves as today
  (status line, Stop & save tries again).
- **✕ after a failed save** asks first, in the same row: "Your notes aren't saved. Close anyway?" with **Close
  anyway** and **Keep open**.
- **✕ once the notes are saved** closes the window at once, without opening them. Open notes keeps working.
- The tray's Stop meeting notes is unchanged. The window stays hidden from screen capture and keeps not taking focus.
- The tour's meeting card finds Stop & save as today; a minimized window counts as not found.
- If Windows won't minimize or restore this non-activating window from the taskbar without taking focus from the
  meeting app, stop and ask the owner: the fallback is the pill above the clock from the mockup.

---

## Docs to update with the code

- `README.md` (Part 1), the download repo README (Parts 1 and 2).
- `docs/windows-guide.md`: install (no .NET step), what happens the first time (the new tour), the meeting window's
  buttons, and privacy (Pointling shows in screen shares during the very first tour only, never the meeting window).
- `AGENTS.md`: the guide's chapters and steps, screen sharing in the first tour, the meeting window buttons, the
  executable lookup, self-contained releases with the C++ runtime files, the release notes and the monthly .NET line.
- `CREDITS.md`: rows for what now ships inside Pointling: the .NET runtime and WPF (MIT) and Microsoft's Visual C++
  runtime files (Visual Studio's redistribution terms).

## How we'll know it works

- The full test gate passes at 100% line and branch coverage, with tests for: the new chapter order, steps, texts
  (lint) and `ShowWhen` rules; an old guide.json loading with its progress; the meeting card's four paths (This PC,
  service with key, service without key, cancel); the Install launch commands; the executable lookup (process PATH
  miss, saved user PATH hit, `.local\bin` hit, full path untouched); the screen-share session (first-run start shows,
  close hides, tray start never shows, the meeting window never shows, a Pointling capture hides then restores); the
  meeting window's – and ✕ states (running, saving, failed, saved) and the flash; a new config's routing (no backup,
  no hard-question AI) and an existing config keeping its saved routing.
- In the real app (the `verify-clicky-windows` skill, isolated config, owner present): a first launch runs Welcome,
  Set up and every Try it card to You're all set. During it, a screenshot taken by another program (for example
  PowerShell's `CopyFromScreen`) shows the card and cursor, while Pointling's own Save debug screenshots doesn't;
  after the tour, the other program's screenshot no longer shows them, including after reopening Show me around.
- The meeting window: – leaves the meeting app focused, a suggestion while minimized flashes the taskbar button, the
  taskbar button brings it back, ✕ asks, Keep running keeps it, Stop & save saves, ✕ then closes.
- A self-contained Setup built with `publish.ps1 -Installer` installs with no .NET step and no admin prompt, and
  Pointling starts, hears and speaks. The owner's PC already has .NET and the C++ runtime (a second Windows account
  shares them), so the proof that a clean PC needs neither is: the import check from Part 2 passes, and the running
  Pointling has `coreclr.dll` and every `vcruntime140*`, `msvcp140*` and `vcomp140` file loaded from its own install
  folder, none from `Program Files\dotnet` or System32 (`(Get-Process Pointling).Modules`). If practical, an update
  from 1.2.1 to the test version works through a local feed.
- On a Windows account without Claude Code, the Install button installs it and the card ticks without restarting
  Pointling.
- After the 1.3.0 tag: both repos show the release with the notes; the code repo's release has the Setup attached;
  the README button downloads the latest Setup.

## Left to the builder

- Exact look of the header buttons, the confirm row and the progress line (design system tokens, existing styles).
- How the capture setting gets one owner, and how to wait for the change to reach the screen before Pointling's own
  capture.
- How service choices on the Meeting transcripts card reach the tray's handler.
- Step ids and test file layout; how old chapter names load.
- The notes-building script and the download button SVG.

## Stop and ask the owner

- Before any change on GitHub outside a commit (release notes, backfill, repo settings) and before tagging 1.3.0.
- If the taskbar minimize can't work without taking focus (fallback: the pill).

## Calls made without the owner (for review)

1. – minimizes to the taskbar; the window gets a taskbar button while open; a suggestion flashes it.
2. ✕ is disabled while saving; after Stop & save from the confirm row, the saved window stays until ✕ or Open notes.
3. "What's new" comes from GitHub's generated list of merged pull requests.
4. The download button links to the download repo's latest Setup; the button is a committed SVG.
5. Only a small final workflow job may write to the code repo; it also builds the notes, since GitHub's
   generate-notes API needs write access.
6. Backfill notes on 1.1.0, 1.2.0, 1.2.1, and a code repo release for 1.2.1.
7. Try-it chapters stay separate so Skip chapter can skip one; "Hold to talk" includes "watch it point"; "Dictate
   anywhere" includes "pick a text box".
8. The set-up cards show the speech model download.
9. Screen sharing is tied to the first-run tour session: no new setting; a Pointling restart mid-tour ends it; all
   Pointling windows except the meeting window; the last card says Pointling now stays hidden in screen shares.
10. Install uses the vendors' PowerShell commands, not winget (missing on some PCs).
11. The meeting card offers This PC, ElevenLabs, AssemblyAI and Deepgram; compatible services stay in Settings.
12. The version is 1.3.0.
13. Microsoft's C++ runtime ships beside `Pointling.exe` and the native files in subfolders that import it (six
    files copied from Visual Studio at build time); a
    build check and a "loaded from Pointling's own folder" check stand in for a clean test PC.
14. New installs start with no backup AI and no separate hard-question AI; existing users keep their settings.
15. A first tour left open keeps Pointling visible in screen shares until it's closed or Pointling exits; no time
    limit.
16. ✕ after a failed save asks before closing.
17. The voice card says that picking Woof Juno may install Python.
