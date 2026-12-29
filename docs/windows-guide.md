# Pointling: the complete guide

Pointling is an AI companion that sits next to your cursor. You hold a key and ask about what's on your screen; Pointling looks
at your monitors, answers out loud, flies its blue cursor to what it's talking about, draws on the screen as it explains,
and can walk you through a task one step at a time.

Pointling started as a Windows port of an open-source Mac app ([CREDITS.md](../CREDITS.md)) and adds walkthroughs,
drawing, tools and local speech. Earlier builds were called "Clicky"; some folder names on your PC still are (see [Files Pointling keeps](#9-files-pointling-keeps)).

**Contents**

1. [Requirements](#1-requirements)
2. [Install and first run](#2-install-and-first-run)
3. [Using Pointling](#3-using-pointling)
4. [What Pointling can show you](#4-what-pointling-can-show-you)
5. [Guided walkthroughs](#5-guided-walkthroughs)
6. [Tools: memory, clipboard, cards, links, web, background jobs](#6-tools)
7. [Settings](#7-settings)
8. [Privacy and safety](#8-privacy-and-safety)
9. [Files Pointling keeps](#9-files-pointling-keeps)
10. [Troubleshooting](#10-troubleshooting)
11. [How it works inside](#11-how-it-works-inside)
12. [Building, testing and contributing](#12-building-testing-and-contributing)

---

## 1. Requirements

- **Windows 10 version 2004 (build 19041) or later, or Windows 11**, 64-bit (x64).
- **A microphone.**
- **One AI backend** (Pointling has no AI of its own and stores no API keys for it):
  - **Claude Code CLI** (recommended): install [Claude Code](https://docs.anthropic.com/en/docs/claude-code) and run
    `claude` once to log in. Pointling uses that login.
  - **Codex CLI**: install Codex and log in. It works the same way but is slower to start answering.
  - **An API endpoint** (**API**): any vision model behind an API, in the **OpenAI** format (`/chat/completions`: llama.cpp's
    `llama-server`, LM Studio, Ollama, OpenRouter, OpenAI…) or the **Claude** format (Anthropic's `/messages`: Anthropic's
    own API with your key, or a server that speaks it). A local model keeps everything on your PC but needs a strong
    GPU: on a laptop's built-in graphics a 2B model took 3–11 s and pointed at the right thing about 2 times in 8, against
    Claude's 5 and Codex's 8.
- **To build from source:** the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- **Disk space:** about 1.2 GB downloaded on first run: the live speech model (Nemotron, about 700 MB), its backup
  (Whisper base.en, about 140 MB, freed from memory once Nemotron is ready) and the voice (Kokoro, about 320 MB). The
  dictation clean-up model (0.8 to 1.1 GB) downloads at your first dictation, not at start-up.

A GPU isn't needed. Speech runs on the CPU (Whisper can use a Vulkan GPU if there is one).

## 2. Install and first run

### Install

1. Open the releases page, [github.com/ahmadifzal21/pointling-releases/releases/latest](https://github.com/ahmadifzal21/pointling-releases/releases/latest),
   and download **`PointlingApp-win-Setup.exe`** (the other files there are for updates).
2. Run it. Windows may show **"Windows protected your PC"** (SmartScreen), because the setup isn't signed with a paid
   code-signing certificate yet. Click **More info**, then **Run anyway**.
3. Setup installs Pointling for your Windows user only (no admin password), into `%LOCALAPPDATA%\PointlingApp`, adds
   **Pointling** to the Start menu and to **Settings > Apps > Installed apps**, and starts it. Nothing else needs
   installing: .NET and Microsoft's Visual C++ runtime come inside Pointling.

Windows 10 version 2004 or later, or Windows 11, 64-bit, is needed; Setup says so on anything older.

### Updates

Pointling looks for a new version a minute after it starts and then every 4 hours, and downloads it quietly in the
background. Nothing changes while you use it. When an update is ready:

- the panel (left-click the tray icon) shows **"Pointling 1.2.3 is ready. Restart now?"** with a **Restart** button,
- the tray menu's first item is **Restart to update to 1.2.3**,
- and one Windows notification says so, unless you're taking meeting notes (it would show in a screen share).

**Restart** closes Pointling, installs the update and opens it again, in a few seconds. If Pointling is busy (answering,
listening, speaking, dictating, taking meeting notes, or running a background job), it says it will restart once it's
free and waits for that; it never cuts one of those off. If you never press Restart, the update installs the next time
Pointling starts (after a reboot, or when you quit and open it again). Settings, history, models and logs are kept. The
tray icon's tooltip shows the version you are running. A failed check is only written to the log and tried again later.

### Uninstall

**Settings > Apps > Installed apps > Pointling > Uninstall**. It removes the program folder (`%LOCALAPPDATA%\PointlingApp`), the
Start menu shortcut and the **Start with Windows** entry. Your settings (`%APPDATA%\Clicky`) and the models, logs and
meeting notes (`%LOCALAPPDATA%\Clicky`, or the models folder you chose) stay; delete those folders too to remove
everything.

### Moving from a build called "Clicky"

Earlier builds of this port were called Clicky and installed as **Clicky** (`%LOCALAPPDATA%\ClickyApp`). Pointling is a
separate install that does not replace it: quit Clicky from its tray menu, uninstall it (**Settings > Apps > Installed
apps > Clicky > Uninstall**; your data stays), then install Pointling. Pointling keeps using the same settings, history
and models. Turn **Start with Windows** on again in Pointling's panel, since the old entry belonged to Clicky.

### Build and start

```powershell
git clone https://github.com/ahmadifzal21/pointling.git
cd pointling\windows
dotnet build Clicky.Windows.sln -c Release
.\Clicky.Windows\bin\Release\net10.0-windows10.0.22000.0\Pointling.exe
```

### A portable build

```powershell
pwsh -File windows\publish.ps1            # for this PC: uses the installed .NET, which keeps getting security patches
pwsh -File windows\publish.ps1 -Giveaway  # for another PC: includes .NET, so nothing needs installing there
```

`-Giveaway` and `-Installer` also need Visual Studio 2022 or later (or its Build Tools) with the "MSVC C++ x64/x86 build
tools" and "C++ redistributable" components: the build copies Microsoft's C++ runtime from there.

The output is a folder in `windows\publish\` named after the commit, plus a zip of it (with a `.sha256` file) in
`releases\`. `Pointling.exe` needs the DLLs and the `runtimes\` and `voices\` folders beside it, so copy the whole folder.
Keep the previous zip until the new build has run for a day: it is the way back.

### What happens the first time

1. Pointling appears as an icon in the **system tray** (it has no main window). If you don't see it, open the tray's overflow
   arrow `^`; you can drag the icon onto the taskbar to keep it visible.
2. It creates its settings file, `%APPDATA%\Clicky\clicky.config.json`, with the defaults.
3. It downloads the speech models into `%LOCALAPPDATA%\Clicky\models`. Progress shows in the panel (left-click the tray
   icon) and on the tour's Set up cards. Until the voice is ready, replies use the built-in Windows voice.
4. Windows may ask for microphone access. If Pointling only ever hears silence, check **Settings > Privacy & security >
   Microphone > Let desktop apps access your microphone**.
5. A small card opens beside the tray icon and offers **Show me around**: a short tour that has you actually do each
   thing. **Set up** comes first: pick the AI that answers (Claude Code, Codex or an API key); cards to install it (an
   **Install** button), sign in, or enter your API's address, key and model show only when it still needs them. Then
   Pointling's voice: **Woof Juno**, the most natural voice, free for personal, non-commercial use only, so picking it
   accepts Underdog's licence and sets it up in the background, adding Python if this PC has none, while the card shows
   the progress; or **Kokoro**, for any use including work. Then meeting transcripts: **This PC**, free and private, or
   ElevenLabs, AssemblyAI or Deepgram with your own key. Then **Try it**: talk (hold the shortcut and ask, and Pointling
   answers out loud and points; then talking hands-free and typing a question), dictate (**Open Notepad**, then dictate;
   done when your words land in Notepad) and a practice run of meeting notes (start it from the tray, say a sentence,
   then press **Stop & save**, which the card points at). The last card, **You're all set**, closes with **Done**.
   Every card has **Next** and **Back**, **Skip chapter** and **×**. A step you complete for real gets a tick and
   moves on; nothing moves on by itself otherwise. The tour never speaks. **Later** closes it, and the tray's
   **Show me around…** reopens it at the first chapter you haven't finished. It only opens by itself on a first launch
   (no conversation history yet); its progress is in `guide.json` next to the settings file.

Only one Pointling runs at a time; starting it again does nothing.

## 3. Using Pointling

### Ask with your voice

| Gesture | What happens |
|---|---|
| **Hold `Ctrl + Alt`, speak, let go** | Pointling takes a screenshot of every monitor when you press, transcribes while you talk, and answers when you let go. |
| **Double-tap `Ctrl + Alt`** | Hands-free: keep talking without holding the keys (up to 60 seconds). Press the shortcut once more to send. |
| **A quick tap** | Ignored, so brushing the keys doesn't start a turn. |
| **Press again while Pointling is talking** | Stops the current answer and starts listening to you. |

The shortcut can be changed (see [Settings](#7-settings)), for example to `ctrl+shift+space` or `win+alt+f12`.

### Ask by typing

Right-click the tray icon and choose **Ask about my screen…**, type your question and press **Shift + Enter** (or Send).
Enter starts a new line; Esc cancels. Typed answers appear as text next to the cursor, each
line shown long enough to read, without speech.

### Point while you ask ("what's this?")

While you hold the talk key, move the mouse over or around what you mean: circle a chart, underline a sentence, scribble
over a button. Pointling draws a highlighter trail as you move. When you let go, it knows the shape you drew and where, the
trail is painted into the screenshot it sends, and the text under it is read (password boxes are always skipped). So "what
does this mean?" while circling a word just works.

### The tray menu and the panel

**Left-click** the tray icon for the panel:

- **Status**: Ready, listening, thinking, or downloading models.
- **Show Pointling**: keep the blue cursor on screen all the time, or only while it's answering.
- **Start with Windows**: open Pointling in the tray when you sign in.
- **AI backends**: which backend answers (**Answer**) and the **Fallback** tried once if the first fails: Claude, Codex,
  API, or None. Below them is a row for the backend that answers, and only for that one: with **Claude**, the Claude model
  (Sonnet, Opus, Haiku); with **Codex**, the Codex model (Luna, Sol, Terra, or Default, which uses your
  `~/.codex/config.toml`); with **API**, the **API format**: **Claude** (Anthropic's Messages API) or **OpenAI** (Chat
  Completions).
- **Complex questions go to Codex.** A question with words like *why, explain, write, fix, debug, plan, draft, compare,
  set up* (or more than 12 words) is answered by Codex, which points more accurately; the rest go to your Answer choice,
  which is faster. The panel says so under the pickers, and each decision is a `Route:` line in the log. Change or turn it off with `jobRouting.complex`.
- **Open config file**, **Open memory file**.
- **Background jobs**: the jobs list, **Open jobs folder**, **Stop running jobs**.
- **Quit Pointling**.

**Right-click** for the menu: the same pickers (Answer, Fallback, and the answering backend's row), Start with Windows, **Instant listening**, **Show conversation**, **Clear conversation history…**, Open config file, Ask about my screen…, Test pointing, Speak test line, Save debug
screenshots, Quit Pointling.

### The meeting notes window

Right-click the tray icon > **Start meeting notes** opens a small window at the top right. It never takes the
keyboard from your call and never shows in a screen share. **Stop & save** ends the meeting and writes the notes;
**Open notes** then opens them. While you're sharing your screen in the call, **Open notes** waits (your notes would
show in the share): stop sharing, then press it again. The same goes for **Add a service key…**, which opens Settings.
The window has no taskbar button and isn't in Alt+Tab, since both would show in a screen share. **–** hides it while
the notes keep running: the transcript, suggested answers and **Ctrl+Shift+Space** go on, and an answer that's ready
meanwhile waits in the window. Bring it back where it was with the tray's **Show meeting notes**, the meeting shortcut
(**Ctrl+Alt+M**) or **Ctrl+Shift+Space**. While notes run, neither the tray item nor the shortcut stops them: that's
**Stop & save** on the window.

**✕** asks first while the meeting runs: **Stop & save**, or **Keep running**. It's greyed out while the notes save, and
so is **–**; if saving failed it asks again: **Close anyway** closes the window without the notes, and the tray offers
**Start meeting notes** again; **Keep open** keeps it. Once they're saved it just closes the window.

While meeting notes run, Pointling stays silent, so the people on the call never hear it: answers to your questions
(spoken or typed) show in their bubble without being read out, with no "one moment" first, and an answer still playing
when you start the notes stops. **Speak test line** still speaks, because you asked for it.

### Looking back at a conversation

Rest the pointer at the **top centre of your main screen**. A thin bar appears and fills over half a second, then the
conversation drops down: your questions on the right, Pointling's answers on the left, each with a **Copy** button when you
hover it. The arrows in its header step to older and newer conversations. Move the pointer away and it closes half a second
later.

- A new conversation starts when Pointling starts, or after 30 minutes without a question.
- It doesn't open while you drag a window (a mouse button is held) or while a fullscreen game, video or presentation is in
  front, and it lets clicks through to the app below while it's closed.
- Without the mouse: tray menu > **Show conversation** opens it with the keyboard on your latest question and answer.
  **Up** and **Down** move between turns, **Tab** reaches that turn's **Copy** (Enter or Space copies), and **Esc** closes
  it and puts the keyboard back in the app you were using. Narrator reads each turn as "You, 2:14 PM: your question.
  Pointling: the answer".
- Like the rest of Pointling, it is left out of screenshots, so the AI never sees it.

### What goes with each question

Besides your words and the screenshots, every question carries a short line of context: the time, the app in front and its
window title, whether you spoke or typed, and the walkthrough step. If Chrome or Edge is in front, the page's address, title
and visible text are read too (it can be turned off, see `readBrowserPage`). Your saved memory and your background jobs'
status go along as well. That's why Pointling can say "in VS Code, press Ctrl+K then Ctrl+T" rather than guessing which app
you mean.

## 4. What Pointling can show you

Pointling doesn't just talk. Each answer is a short script of spoken lines, and each line can bring drawings with it. They
appear while that line is being spoken, so the drawing follows the words like someone sketching as they explain.

| Mark | Looks like | Used for |
|---|---|---|
| **Cursor flight** | The blue cursor flies to a spot with a small label | "This one here" |
| **Ring** | A hand-drawn circle | An icon, a button, a small area |
| **Box** | A rounded rectangle | A panel, a field, a group of controls |
| **Underline** | A line under text | A word, a menu item, a sentence |
| **Highlight** | A translucent marker stroke | A passage of text |
| **Arrow** | A curved arrow | From one thing to another, or "drag from here to there" |
| **Trace** | A freehand path | The route through a diagram, a shape to follow |
| **Label** | A small text tag | Naming something on screen |
| **Scroll hint** | An animated chevron | "Scroll down here" |
| **Card** | A small panel with a title, short text, bold and bullets | A shortcut, a definition, a formula |
| **3D figure** | A lit, optionally spinning 3D scene (boxes, spheres, cylinders, cones, arrows) | Shapes and how things fit together: gears, molecules, a box in perspective |

Drawings work on every monitor and at any display scaling. They disappear once the screen changes under them (you click,
switch apps, or move the window), so they never point at something that's no longer there, and otherwise fade out 30
seconds after the last one is drawn. That includes a guided step's circle: if you don't click it within 30 seconds, it
fades and Pointling stops waiting for that step. Pointling's own drawings are
excluded from its screenshots, so it never confuses them with your apps.

## 5. Guided walkthroughs

Ask how to do something that takes several steps ("export this as a PDF", "turn on dark mode", "bookmark this page") and
Pointling guides you **one step at a time**, the way a friend next to you would:

1. It looks at your screen and tells you only the **next step you can do right now**.
2. If that step is a click, it puts a **ring on the exact button**. The ring is snapped to the real control on screen, so it
   fits the button even when the AI's guess was a few pixels off.
3. **You do the step.** Pointling notices:
   - **you clicked the ringed button** (or rested the mouse on it, when the step is "hover over this");
   - **you did something else that changed the screen**, like scrolling, choosing from a dropdown or typing in a box, when
     the step had no button to ring;
   - **a page it opened is now in front**: a Windows Settings page, or a web page you opened from its card.
4. It **waits for the screen to settle** (menus finish opening, dialogs appear), takes a fresh screenshot, and gives the
   next step. No need to ask again.
5. When the task is done, it says so. If what you asked for is already set ("dark mode is already on"), it tells you and
   rings where that shows.

Some rules make it behave sensibly:

- It never describes steps it can't see yet. Every step comes from the screen as it really is.
- If you click somewhere else, it stops guiding and asks what you'd like to do.
- If a dialog asks to **replace, overwrite or delete** something, it tells you what would be lost and points you to the
  choice that keeps it, unless you said to replace it.
- A walkthrough ends after 15 steps, after 10 minutes without a step, or when you switch to another app.
- Pressing the talk key at any point asks a new question and ends the walkthrough.

On a typical PC with Claude, the next step is spoken about 4 to 5 seconds after your click, including the wait for the
screen to settle.

## 6. Tools

Pointling can do a few things for you, not only explain. Anything with a lasting effect needs your **own click** whenever text
from a web page, a search or your screen could have suggested it (see [Privacy and safety](#8-privacy-and-safety)).

### Memory

Say "remember that I use the Dvorak layout" or "remember my project is called Atlas". Pointling keeps one fact per line in a
plain text file, `memory.md`, next to its settings file, and reads it with every question. "Forget that…" removes a fact.
Open the file from the panel (**Open memory file**) to read or edit it yourself.

### Clipboard and result cards

- Ask it to **copy** something ("copy that command for me") and it goes straight to your clipboard.
- Longer results (a checklist, a summary, a snippet) appear on a **result card**: a small window that stays put, never steals
  focus, and has Copy and Close buttons.

### Opening Settings pages and web links

- **Windows Settings pages** (Bluetooth, Display, Colors, and so on) open immediately, and the walkthrough continues from
  the page that opened.
- **Web links** appear on a card first. The link opens in your browser only when you click **Open**, and the walkthrough
  continues once the page is in front.
- Only `https`, `http` and `ms-settings` links can be opened. Nothing else can start a program or open a file.

### Web search and page reading

- With Claude, Pointling can **search the web** when your question needs fresh facts (prices, versions, news). With Codex it
  uses Codex's own search. Fetching arbitrary web pages is deliberately not allowed.
- When Chrome or Edge is in front, the **visible text of the page** goes with your question, so "summarize this article" or
  "what does this error mean?" works without copying anything.

### Background jobs

For bigger tasks ("write a script that renames these photos by date", "draft a reply to this and save it"), Pointling can start
a **background job**: a separate Claude Code (or Codex) agent that works for minutes while you carry on.

- It **asks first**, and the job starts only when you click **Start** on its card.
- Each job works inside its own folder, `%USERPROFILE%\Clicky Jobs\<job>`. A Claude job can read, edit and write files
  there and search the web; it can't run commands or read files elsewhere. A Codex job runs in Codex's `workspace-write`
  sandbox: it can run commands, but can only write inside its folder.
- Pointling tells you when a job needs you or has finished, and shows its result on a card. While you're taking
  meeting notes it only shows the card, so the call doesn't hear it.
- The panel lists jobs and has **Open jobs folder** and **Stop running jobs**.

## 7. Settings

Most settings are in the panel. Everything else is in `%APPDATA%\Clicky\clicky.config.json` (tray menu > **Open config
file**). Edit it with Pointling closed, or restart Pointling afterwards.

```json
{
  "jobRouting": { "answer": "claude-code-cli", "fallback": "codex-cli", "complex": "codex-cli" },
  "pushToTalkShortcut": "ctrl+alt",
  "isClickyCursorAlwaysVisible": true,
  "startWithWindows": false,
  "readBrowserPage": true,
  "saveTurns": false,
  "claudeCodeCli": { "executablePath": "claude", "model": "sonnet", "effort": "low", "keepSessionAlive": true, "webTools": true },
  "codexCli": { "executablePath": "codex", "model": "gpt-6-luna", "reasoningEffort": "low", "webSearch": true },
  "apiEndpoint": { "baseUrl": "http://127.0.0.1:8080/v1", "apiFormat": "openai", "model": "", "apiKey": "", "responseTimeoutSeconds": 120 },
  "voice": { "speechToText": "foundry-local", "whisperModel": "base.en", "kokoroVoice": "af_heart", "instantListening": false },
  "agents": { "backend": "claude-code-cli", "model": null, "jobsFolder": "%USERPROFILE%\\Clicky Jobs" },
  "history": { "keep": true, "hoverReveal": true, "revealSeconds": 0.5, "retentionDays": 30 }
}
```

| Setting | What it does |
|---|---|
| `jobRouting.answer` / `.fallback` | Which backend answers questions, and which is tried once if the first fails: `claude-code-cli`, `codex-cli`, `api-endpoint` (fallback defaults to `null`). |
| `jobRouting.complex` | The backend for questions the keyword rule calls complex (default `null`). `null`, or the same as `answer`, sends every question to `answer`, so a new config does. If it fails, the fallback is tried, or `answer` when the fallback is the same backend. |
| `pushToTalkShortcut` | The talk key, e.g. `ctrl+alt`, `ctrl+shift+space`, `win+alt+f12`. |
| `isClickyCursorAlwaysVisible` | Keep the blue cursor on screen ("Show Pointling"). |
| `startWithWindows` | Start Pointling when you sign in. |
| `readBrowserPage` | Send the visible text of the Chrome or Edge page with each question. |
| `saveTurns` | Developer option: save each turn's screenshots, request and reply to `%LOCALAPPDATA%\Clicky\turns` (for the bench). Off by default. |
| `logText` | Developer option: also write what you said, Pointling's replies, dictated text and remembered facts to the log, for debugging. Off by default: the log then holds timings, lengths and names only. Replaces `dictation.logText`. |
| `claudeCodeCli.model` | `sonnet` (default, fastest), `opus` (about 1 s slower, points better) or `haiku` (no faster here). Any Claude Code model name works. |
| `codexCli.model` | `gpt-6-luna` (default: the fastest and most accurate Codex model in the bench), `gpt-6.1-sol`, `gpt-6.1-terra`, any other Codex model, or `null` for your `~/.codex/config.toml` choice. |
| `claudeCodeCli.effort` | How long Claude thinks: `low` (default, fastest), `medium`, `high`. |
| `claudeCodeCli.keepSessionAlive` | Keep one Claude process across questions, so follow-ups start faster and Claude remembers earlier screens. |
| `claudeCodeCli.webTools` | Allow Claude to search the web. |
| `codexCli.reasoningEffort` / `webSearch` | The same two for Codex. |
| `apiEndpoint.apiFormat` | `openai` (POST `{baseUrl}/chat/completions`, key as a Bearer token) or `anthropic` (POST `{baseUrl}/messages`, key as `x-api-key`, `anthropic-version: 2023-06-01`). The **API format** buttons set it. |
| `apiEndpoint.baseUrl` / `.model` / `.apiKey` | Where the API backend sends questions, usually ending in `/v1`. It must be `https://` unless the server is on this PC (`127.0.0.1` / `localhost`), so your key and screenshots never cross the network unencrypted; redirects aren't followed. See the provider table below. Leave `model` empty only for servers that use their loaded model. The model must accept images. |
| `voice.speechToText` | `foundry-local` (default: Foundry Local's streaming speech model, with Whisper as fallback), or `whisper-local`. |
| `voice.whisperModel` | `base.en` (about 140 MB) or `small.en` (about 470 MB, more accurate). |
| `voice.voiceEngine` / `voice.woofLicenseAccepted` | `kokoro` (until you choose) or `woof-juno`, chosen in the tour or Settings > Voice. Woof Juno (Voice by Underdog Woof) is free for personal, non-commercial use only; choosing it records that you accept its licence, then Pointling downloads it (41 MB), with numpy and, only if your PC has none, Python for your user. Only the voice in use stays in memory: with Woof Juno, Kokoro is kept on disk and loads only while Woof isn't ready or fails (the Windows voice speaks while it loads); picking Kokoro ends Woof's helper. |
| `voice.kokoroVoice` | Kokoro's voice, e.g. `af_heart`, `am_michael`, `bf_emma`. Kokoro runs on your PC. |
| `voice.instantListening` | Keep the microphone open while Pointling runs, so every press records at once, including the 0.3 s before it. Off by default: Windows shows the microphone icon the whole time, and Bluetooth headsets switch to call quality. When off, the microphone stays open for 2 minutes after each question, so follow-ups start at once, and Pointling keeps it open for 10 seconds after it starts, so the first press of the session isn't slower (the microphone icon shows for those 10 seconds). |
| `agents.backend` / `model` / `jobsFolder` | Which CLI runs background jobs, its model, and where job folders go. |
| `history.keep` | Save each question and answer (text only, encrypted for your Windows account) so you can look back at earlier conversations. Off keeps only this run's, in memory. |
| `history.hoverReveal` | Resting the pointer at the top centre of the main screen opens the conversation. Off: only the tray menu opens it. |
| `history.revealSeconds` | How long the pointer must rest there first (0.3 to 5, default 0.5). |
| `history.retentionDays` | Saved conversations older than this are deleted when Pointling starts (default 30; 0 keeps them all). |
| `dictation.speechModel` | What hears the dictation notepad: `nemotron` (default, on your PC: words appear as you speak) or `api` (the API below: the note's audio goes to that service and the words appear when you stop). Have an API key? Dictation can use your API's transcription instead. The tray's **Dictation model** menu, the companion panel and the buttons at the bottom of the notepad all set it; a change made mid-note applies from the next note. If the API fails, Nemotron hears the note. An older `parakeet` value reads as `nemotron`. |
| `dictation.polishModel` | The model that cleans up each phrase: `qwen2.5-1.5b-gguf` (**Best quality**, the default; LLamaSharp on the graphics card, 1.1 GB) or `qwen2.5-0.5b` (**Lighter**, for a PC without a usable graphics card; Foundry Local on the CPU, about 820 MB, noticeably weaker). It downloads at your first dictation, loads when the notepad opens and is unloaded after 2 minutes without dictation; until it's ready, phrases get the rule cleanup only. A removed model (Gemma, Quill, `qwen2.5-0.5b-gguf`) reads as the default. |
| `dictation.api.baseUrl` / `.model` / `.apiKey` | Any OpenAI-compatible transcription API, the kind OpenWhispr and VoiceInk call: OpenAI (`https://api.openai.com/v1`, `gpt-4o-mini-transcribe`), Groq (`https://api.groq.com/openai/v1`, `whisper-large-v3-turbo`), or a server on this PC such as speaches (`http://127.0.0.1:8000/v1`). It must be `https://` unless the server is on this PC; redirects aren't followed. Put the key in as plain text: Pointling encrypts it for your Windows account (`dpapi:...`) the next time it reads the file. Paid APIs charge per minute of audio. |
| `dictation.api.language` / `.prompt` / `.timeoutSeconds` | The spoken language as an ISO code (`en`; empty lets the API detect it), words to expect such as names, and how long to wait for the API (default 60 s). |

| Provider | `apiFormat` | `baseUrl` | Key | `model` |
|---|---|---|---|---|
| llama.cpp `llama-server` (start it with `--mmproj` for images) | `openai` | `http://127.0.0.1:8080/v1` | none | optional |
| LM Studio | `openai` | `http://127.0.0.1:1234/v1` | none | the loaded model's id |
| Ollama | `openai` | `http://127.0.0.1:11434/v1` | none | required, e.g. `qwen2.5vl:7b` |
| OpenRouter (paid) | `openai` | `https://openrouter.ai/api/v1` | required | required, an id from openrouter.ai/models |
| OpenAI (paid) | `openai` | `https://api.openai.com/v1` | required | required; reasoning models get `max_completion_tokens` automatically |
| Anthropic (paid) | `anthropic` | `https://api.anthropic.com/v1` | required | required, e.g. `claude-sonnet-5-5` |

Azure OpenAI isn't supported: it uses deployment URLs and an `api-key` header. Paid APIs charge their normal price for every question: Pointling's ~5k-token instructions plus one image per screen.

## 8. Privacy and safety

**What leaves your PC.** Your screenshots, your words, and the context line (app, window title, page text when a browser is
in front, your memory file) go to the AI backend you chose: Anthropic through Claude Code, OpenAI through Codex, or the
API endpoint you set up (and, for a service like OpenRouter, the model's company). Speech-to-text and text-to-speech always stay on your PC.

**What Pointling can and can't do on its own.**

- It can't run programs, run commands, or open files. The only links it can open are `https`, `http` and `ms-settings`.
- Web links and background jobs always wait for your click on a card.
- When text Pointling didn't get from you (a browser page, web search results, or text read from under your highlight)
  reached the AI, side effects need your click on a card, both in that answer and for a while after it: copying, starting or
  messaging jobs. Remembering and forgetting are refused during that time. This stops a web page from talking Pointling into
  doing things for it.
- Background jobs are confined to their own folder (Claude jobs have no shell; Codex jobs use Codex's sandbox).

**What stays visible only to you.** Pointling's cursor, drawings, cards, panel and the Ask about my screen… box are left
out of screenshots and screen sharing, except during the very first tour after installing: while it's open they show when you share your whole screen,
so someone helping you can follow. Once it ends (finished, skipped or closed) they're hidden for good, also in Show me
around. The meeting notes window never shows, and neither do Pointling's menus (the tray icon's right-click menu
included) and the tooltips in its windows, the first tour included. Still visible in a share: Settings, the key box, the
tray icon's own tooltip and the tip on the tray menu's Instant listening item, so open Settings when you're not sharing.
Pointling's own screenshots leave out the windows hidden from sharing (Settings and the key box are in them).
Text read from under your highlight is never written to the log, and password boxes are never read.

**Logs.** `%LOCALAPPDATA%\Clicky\logs` (one file per day; files more than 7 days old are deleted) holds timings and status
lines. What you said and what Pointling answered go there only with `logText` on. Read a log before sharing it.

## 9. Files Pointling keeps

The data folders are still named `Clicky`, from before the rename, so your settings, history, models and logs carry over
unchanged. Only the installed program moved (to `%LOCALAPPDATA%\PointlingApp`).

| Path | What |
|---|---|
| `%APPDATA%\Clicky\clicky.config.json` | Settings. A `clicky.config.json` next to `Pointling.exe` takes precedence (handy for a portable copy). |
| `%APPDATA%\Clicky\memory.md` | What you asked Pointling to remember (next to the config file in use). |
| `%APPDATA%\Clicky\history` | Your conversations, one file per conversation, encrypted for your Windows account; text only, never screenshots. Kept 30 days. Tray menu > **Clear conversation history…** deletes them all. |
| `%APPDATA%\Clicky\guide.json` | Whether the first-run tour was offered and which chapters you finished (next to the config file in use). Delete it, with no conversation history, to see the tour again on the next start. |
| `%LOCALAPPDATA%\Clicky\models` | Speech models (Foundry Local, Whisper, Kokoro). Delete to re-download. |
| `%LOCALAPPDATA%\Clicky\logs` | Daily logs, 7 days. |
| `%LOCALAPPDATA%\Clicky\turns` | Saved turns, only if `saveTurns` is on. |
| `%USERPROFILE%\Clicky Jobs` | One folder per background job. |
| `%LOCALAPPDATA%\PointlingApp` | The installed program and its downloaded updates (Setup's copy only). Uninstall removes it; nothing of yours is kept there. |

## 10. Troubleshooting

| Problem | What to check |
|---|---|
| Nothing happens when I hold the keys | Is Pointling in the tray? Is another app using `Ctrl + Alt`? Try another `pushToTalkShortcut`. Apps running as administrator don't pass keys to a normal app; run Pointling as administrator too if you need it there. |
| It hears only silence | Windows microphone privacy setting (see [first run](#what-happens-the-first-time)) and the default input device in Sound settings. |
| "Claude Code was not found" | Install Claude Code, or set `claudeCodeCli.executablePath` to the full path of `claude.exe` / `claude.cmd`. |
| "Claude Code is not logged in" | Run `claude` in a terminal and log in, then ask again. |
| Answers are slow | Use Claude rather than Codex for **Answer** (Codex takes about 6 to 8 s before its first word, Claude about 2). Keep `effort` at `low`. Model choice changes speed by only about 1 s. |
| The voice sounds robotic | The voice is still downloading or loading (or Woof Juno is still setting up); the Windows voice fills in until then. |
| The ring is in the wrong place | Use **Test pointing** in the tray menu to check pointing on each monitor, and **Save debug screenshots** to see what Pointling saw. |
| A walkthrough step didn't move on | It moves on after a click on the ring, or after a click or scroll that visibly changes the screen. Typing alone doesn't count; ask "next?" by voice. |

When reporting a problem, the day's log in `%LOCALAPPDATA%\Clicky\logs` shows each turn's timings and the raw reply.

## 11. How it works inside

```
Hold Ctrl+Alt ──► capture every monitor (Windows Graphics Capture) ──► start the AI process early
      │
   speak ──► live speech-to-text (Foundry Local / Whisper, on your PC)
      │
Let go ──► question + screenshots + [context] ──► Claude Code / Codex / API
                                                        │ streams a reply script
                                                        ▼
            ┌───────────── reply script (read as data, never run) ─────────────┐
            │ say("open the File menu.")   ring(...)   click(18, 52, 44, 76, …) │
            └──────────────────────────────────────────────────────────────────┘
                     │ each line spoken by Kokoro (on your PC); its marks drawn as it's spoken
                     ▼
     overlay on each monitor (excluded from capture) ──► ring armed on the real control (UI Automation)
                     │
        your click / scroll / page opening ──► wait for the screen to settle ──► next step
```

**Main parts** (all in `windows/Clicky.Windows/`):

| Folder | Role |
|---|---|
| `App.xaml.cs` | Start-up and wiring: single instance, tray, overlays, hooks, backends. |
| `Companion/` | The turn loop (`TypedScreenQuestionRunner`), the reply-script reader and pacer (`ReplyProgramReader`, `ReplyPlayback`), walkthroughs (`GuidedWalkthrough`), highlight gestures, memory, actions, conversation history, and the system prompt (`Prompts/companion.md`). |
| `AI/` | The backends: `claude -p` in stream-json mode with one session kept across turns, `codex exec`, the API endpoint (OpenAI or Claude format); the router with keyword routing and fallback. |
| `Overlay/` | The per-monitor transparent overlay, the blue cursor, the drawing layer, cards, 3D figures and result-card windows. |
| `Input/` | Low-level keyboard hook (push-to-talk gestures) and mouse hook (walkthrough clicks, highlight trail), installed only while needed. |
| `ScreenCapture/` | Multi-monitor capture (WGC with a GDI fallback) and the screen-settle waiter. |
| `Automation/` | UI Automation: snapping rings to real controls, reading the browser page, reading text under a highlight. |
| `Voice/` | Microphone, speech-to-text (Foundry Local, Whisper) and text-to-speech (Kokoro). |
| `Agents/` | Background jobs. |
| `Tray/`, `Configuration/`, `Display/`, `Logging/` | Tray icon and panel, settings, monitor and DPI handling, daily logs. |

**The reply script.** The AI answers with a fenced block of calls such as `say("…")`, `ring(x, y, r)`,
`click(x1, y1, x2, y2, "label")`, `card(…)`, `remember(…)`, `seen("…")`. Pointling reads it with its own small tokenizer that
only understands strings, numbers and lists. It never runs it as code, and unknown calls are ignored. Coordinates are in
screenshot pixels and are mapped to each monitor's physical pixels, whatever its scaling. Plain text and the original
`[POINT:x,y:label]` tags from the Mac app still work.

**Speed.** The AI process starts while you're still talking. Claude keeps one session across questions, so a follow-up
step doesn't pay start-up time and the prompt stays cached. The first spoken line plays as soon as it has arrived, before
the rest of the reply. Long sessions are restarted from a short text history to stay fast.

## 12. Building, testing and contributing

```powershell
cd windows
dotnet build Clicky.Windows.sln
dotnet test Clicky.Windows.Tests        # every test (about 2,700): parsing, pacing, drawing, walkthroughs, sessions, tools
pwsh -File test-affected.ps1            # each change (needs Python 3.10+ and git): the tests it reaches, then every changed line, branch and file covered
pwsh -File test-all.ps1                 # full gate: every test, serial, 100% line + branch coverage; stamped per code version
```

- **Drawing preview:** set `CLICKY_DRAWING_PREVIEW=C:\path\preview.png` and run the tests to render every mark kind to a
  PNG.
- **Pointing and speed bench:** set `CLICKY_BENCH=1` to run the opt-in bench over `windows/bench/cases`. It asks each
  backend and model to find known controls and reports hits and timings to `windows/bench/results/`. Real cases can be
  captured with `saveTurns`.
- **Releases:** pushing a version tag made by the full test gate
  (`pwsh -File windows\test-all.ps1 -Tag 1.2.3 && git push origin v1.2.3`) runs `.github/workflows/release.yml`: a check
  that the tag carries the gate's pass for exactly this code, tests, publish, Velopack pack and upload to the releases
  repo, from which installed copies update themselves.
  `pwsh -File windows\publish.ps1 -Installer` packs the same Setup locally into `releases\velopack\`.
- **Architecture notes for coding agents:** [AGENTS.md](../AGENTS.md) and [windows/archive/PORTING-PLAN.md](../windows/archive/PORTING-PLAN.md).

Pull requests are welcome. Please keep the safety rules in [section 8](#8-privacy-and-safety) intact.

---

Pointling's code is open source under the MIT License;
the models it downloads keep their own licences ([CREDITS.md](../CREDITS.md)). See [LICENSE](../LICENSE).
