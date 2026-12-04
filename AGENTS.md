# Clicky - Agent Instructions

<!-- This is the single source of truth for all AI coding agents. CLAUDE.md is a symlink to this file. -->
<!-- AGENTS.md spec: https://github.com/agentsmd/agents.md — supported by Claude Code, Cursor, Copilot, Gemini CLI, and others. -->

## Overview

macOS menu bar companion app. Lives entirely in the macOS status bar (no dock icon, no main window). Clicking the menu bar icon opens a custom floating panel with companion voice controls. Uses push-to-talk (ctrl+option) to capture voice input, transcribes it via AssemblyAI streaming, and sends the transcript + a screenshot of the user's screen to Claude. Claude responds with text (streamed via SSE) and voice (ElevenLabs TTS). A blue cursor overlay can fly to and point at UI elements Claude references on any connected monitor.

All API keys live on a Cloudflare Worker proxy — nothing sensitive ships in the app.

## Architecture

- **App Type**: Menu bar-only (`LSUIElement=true`), no dock icon or main window
- **Framework**: SwiftUI (macOS native) with AppKit bridging for menu bar panel and cursor overlay
- **Pattern**: MVVM with `@StateObject` / `@Published` state management
- **AI Chat**: Claude (Sonnet 4.6 default, Opus 4.6 optional) via Cloudflare Worker proxy with SSE streaming
- **Speech-to-Text**: AssemblyAI real-time streaming (`u3-rt-pro` model) via websocket, with OpenAI and Apple Speech as fallbacks
- **Text-to-Speech**: ElevenLabs (`eleven_flash_v2_5` model) via Cloudflare Worker proxy
- **Screen Capture**: ScreenCaptureKit (macOS 14.2+), multi-monitor support
- **Voice Input**: Push-to-talk via `AVAudioEngine` + pluggable transcription-provider layer. System-wide keyboard shortcut via listen-only CGEvent tap.
- **Element Pointing**: Claude embeds `[POINT:x,y:label:screenN]` tags in responses. The overlay parses these, maps coordinates to the correct monitor, and animates the blue cursor along a bezier arc to the target.
- **Concurrency**: `@MainActor` isolation, async/await throughout
- **Analytics**: PostHog via `ClickyAnalytics.swift`

### API Proxy (Cloudflare Worker)

The app never calls external APIs directly. All requests go through a Cloudflare Worker (`worker/src/index.ts`) that holds the real API keys as secrets.

| Route | Upstream | Purpose |
|-------|----------|---------|
| `POST /chat` | `api.anthropic.com/v1/messages` | Claude vision + streaming chat |
| `POST /tts` | `api.elevenlabs.io/v1/text-to-speech/{voiceId}` | ElevenLabs TTS audio |
| `POST /transcribe-token` | `streaming.assemblyai.com/v3/token` | Fetches a short-lived (480s) AssemblyAI websocket token |

Worker secrets: `ANTHROPIC_API_KEY`, `ASSEMBLYAI_API_KEY`, `ELEVENLABS_API_KEY`
Worker vars: `ELEVENLABS_VOICE_ID`

### Key Architecture Decisions

**Menu Bar Panel Pattern**: The companion panel uses `NSStatusItem` for the menu bar icon and a custom borderless `NSPanel` for the floating control panel. This gives full control over appearance (dark, rounded corners, custom shadow) and avoids the standard macOS menu/popover chrome. The panel is non-activating so it doesn't steal focus. A global event monitor auto-dismisses it on outside clicks.

**Cursor Overlay**: A full-screen transparent `NSPanel` hosts the blue cursor companion. It's non-activating, joins all Spaces, and never steals focus. The cursor position, response text, waveform, and pointing animations all render in this overlay via SwiftUI through `NSHostingView`.

**Global Push-To-Talk Shortcut**: Background push-to-talk uses a listen-only `CGEvent` tap instead of an AppKit global monitor so modifier-based shortcuts like `ctrl + option` are detected more reliably while the app is running in the background.

**Shared URLSession for AssemblyAI**: A single long-lived `URLSession` is shared across all AssemblyAI streaming sessions (owned by the provider, not the session). Creating and invalidating a URLSession per session corrupts the OS connection pool and causes "Socket is not connected" errors after a few rapid reconnections.

**Transient Cursor Mode**: When "Show Clicky" is off, pressing the hotkey fades in the cursor overlay for the duration of the interaction (recording → response → TTS → optional pointing), then fades it out automatically after 1 second of inactivity.

## Key Files

| File | Lines | Purpose |
|------|-------|---------|
| `leanring_buddyApp.swift` | ~89 | Menu bar app entry point. Uses `@NSApplicationDelegateAdaptor` with `CompanionAppDelegate` which creates `MenuBarPanelManager` and starts `CompanionManager`. No main window — the app lives entirely in the status bar. |
| `CompanionManager.swift` | ~1026 | Central state machine. Owns dictation, shortcut monitoring, screen capture, Claude API, ElevenLabs TTS, and overlay management. Tracks voice state (idle/listening/processing/responding), conversation history, model selection, and cursor visibility. Coordinates the full push-to-talk → screenshot → Claude → TTS → pointing pipeline. |
| `MenuBarPanelManager.swift` | ~243 | NSStatusItem + custom NSPanel lifecycle. Creates the menu bar icon, manages the floating companion panel (show/hide/position), installs click-outside-to-dismiss monitor. |
| `CompanionPanelView.swift` | ~761 | SwiftUI panel content for the menu bar dropdown. Shows companion status, push-to-talk instructions, model picker (Sonnet/Opus), permissions UI, DM feedback button, and quit button. Dark aesthetic using `DS` design system. |
| `OverlayWindow.swift` | ~881 | Full-screen transparent overlay hosting the blue cursor, response text, waveform, and spinner. Handles cursor animation, element pointing with bezier arcs, multi-monitor coordinate mapping, and fade-out transitions. |
| `CompanionResponseOverlay.swift` | ~217 | SwiftUI view for the response text bubble and waveform displayed next to the cursor in the overlay. |
| `CompanionScreenCaptureUtility.swift` | ~132 | Multi-monitor screenshot capture using ScreenCaptureKit. Returns labeled image data for each connected display. |
| `BuddyDictationManager.swift` | ~866 | Push-to-talk voice pipeline. Handles microphone capture via `AVAudioEngine`, provider-aware permission checks, keyboard/button dictation sessions, transcript finalization, shortcut parsing, contextual keyterms, and live audio-level reporting for waveform feedback. |
| `BuddyTranscriptionProvider.swift` | ~100 | Protocol surface and provider factory for voice transcription backends. Resolves provider based on `VoiceTranscriptionProvider` in Info.plist — AssemblyAI, OpenAI, or Apple Speech. |
| `AssemblyAIStreamingTranscriptionProvider.swift` | ~478 | Streaming transcription provider. Fetches temp tokens from the Cloudflare Worker, opens an AssemblyAI v3 websocket, streams PCM16 audio, tracks turn-based transcripts, and delivers finalized text on key-up. Shares a single URLSession across all sessions. |
| `OpenAIAudioTranscriptionProvider.swift` | ~317 | Upload-based transcription provider. Buffers push-to-talk audio locally, uploads as WAV on release, returns finalized transcript. |
| `AppleSpeechTranscriptionProvider.swift` | ~147 | Local fallback transcription provider backed by Apple's Speech framework. |
| `BuddyAudioConversionSupport.swift` | ~108 | Audio conversion helpers. Converts live mic buffers to PCM16 mono audio and builds WAV payloads for upload-based providers. |
| `GlobalPushToTalkShortcutMonitor.swift` | ~132 | System-wide push-to-talk monitor. Owns the listen-only `CGEvent` tap and publishes press/release transitions. |
| `ClaudeAPI.swift` | ~291 | Claude vision API client with streaming (SSE) and non-streaming modes. TLS warmup optimization, image MIME detection, conversation history support. |
| `OpenAIAPI.swift` | ~142 | OpenAI GPT vision API client. |
| `ElevenLabsTTSClient.swift` | ~81 | ElevenLabs TTS client. Sends text to the Worker proxy, plays back audio via `AVAudioPlayer`. Exposes `isPlaying` for transient cursor scheduling. |
| `ElementLocationDetector.swift` | ~335 | Detects UI element locations in screenshots for cursor pointing. |
| `DesignSystem.swift` | ~880 | Design system tokens — colors, corner radii, shared styles. All UI references `DS.Colors`, `DS.CornerRadius`, etc. |
| `ClickyAnalytics.swift` | ~121 | PostHog analytics integration for usage tracking. |
| `WindowPositionManager.swift` | ~262 | Window placement logic, Screen Recording permission flow, and accessibility permission helpers. |
| `AppBundleConfiguration.swift` | ~28 | Runtime configuration reader for keys stored in the app bundle Info.plist. |
| `worker/src/index.ts` | ~142 | Cloudflare Worker proxy. Three routes: `/chat` (Claude), `/tts` (ElevenLabs), `/transcribe-token` (AssemblyAI temp token). |

## Build & Run

```bash
# Open in Xcode
open leanring-buddy.xcodeproj

# Select the leanring-buddy scheme, set signing team, Cmd+R to build and run

# Known non-blocking warnings: Swift 6 concurrency warnings,
# deprecated onChange warning in OverlayWindow.swift. Do NOT attempt to fix these.
```

**Do NOT run `xcodebuild` from the terminal** — it invalidates TCC (Transparency, Consent, and Control) permissions and the app will need to re-request screen recording, accessibility, etc.

## Cloudflare Worker

```bash
cd worker
npm install

# Add secrets
npx wrangler secret put ANTHROPIC_API_KEY
npx wrangler secret put ASSEMBLYAI_API_KEY
npx wrangler secret put ELEVENLABS_API_KEY

# Deploy
npx wrangler deploy

# Local dev (create worker/.dev.vars with your keys)
npx wrangler dev
```

## Code Style & Conventions

### Variable and Method Naming

IMPORTANT: Follow these naming rules strictly. Clarity is the top priority.

- Be as clear and specific with variable and method names as possible
- **Optimize for clarity over concision.** A developer with zero context on the codebase should immediately understand what a variable or method does just from reading its name
- Use longer names when it improves clarity. Do NOT use single-character variable names
- Example: use `originalQuestionLastAnsweredDate` instead of `originalAnswered`
- When passing props or arguments to functions, keep the same names as the original variable. Do not shorten or abbreviate parameter names. If you have `currentCardData`, pass it as `currentCardData`, not `card` or `cardData`

### Code Clarity

- **Clear is better than clever.** Do not write functionality in fewer lines if it makes the code harder to understand
- Write more lines of code if additional lines improve readability and comprehension
- Make things so clear that someone with zero context would completely understand the variable names, method names, what things do, and why they exist
- When a variable or method name alone cannot fully explain something, add a comment explaining what is happening and why

### Swift/SwiftUI Conventions

- Use SwiftUI for all UI unless a feature is only supported in AppKit (e.g., `NSPanel` for floating windows)
- All UI state updates must be on `@MainActor`
- Use async/await for all asynchronous operations
- Comments should explain "why" not just "what", especially for non-obvious AppKit bridging
- AppKit `NSPanel`/`NSWindow` bridged into SwiftUI via `NSHostingView`
- All buttons must show a pointer cursor on hover
- For any interactive element, explicitly think through its hover behavior (cursor, visual feedback, and whether hover should communicate clickability)

### Do NOT

- Do not add features, refactor code, or make "improvements" beyond what was asked
- Do not add docstrings, comments, or type annotations to code you did not change
- Do not try to fix the known non-blocking warnings (Swift 6 concurrency, deprecated onChange)
- Do not rename the project directory or scheme (the "leanring" typo is intentional/legacy)
- Do not run `xcodebuild` from the terminal — it invalidates TCC permissions

## Windows Port (`windows/`)

A C# / .NET 10 WPF port of the Mac app, published by `windows/publish.ps1` as a framework-dependent folder (`Clicky.exe` with its native DLLs beside it, a `runtimes\` folder for Whisper's native DLLs and a `voices\` folder for Kokoro's voices), plus a hashed rollback zip in `releases\`. It lives entirely in `windows/`; the Mac code and `worker/` are not touched by it. The porting plan, Swift → Windows mapping, coordinate model, and step list are in `windows/PORTING-PLAN.md`.

### Windows Architecture

- **App Type**: System-tray only (`ShutdownMode=OnExplicitShutdown`, no main window), single instance via a named mutex
- **Framework**: WPF for all UI. WinForms is referenced only for `NotifyIcon`, since WPF has no tray icon
- **DPI**: PerMonitorV2 (in `app.manifest`). Win32 coordinates are physical pixels in virtual-screen space, and each overlay window converts to its own DIPs
- **Monitor discovery**: `DisplayMonitorCatalog` snapshots physical bounds, work areas and per-axis DPI through Win32; a hidden top-level HWND coalesces display/settings notifications on the WPF dispatcher
- **Cursor overlay**: `CursorOverlayManager` owns one transparent, click-through, non-activating WPF window per monitor and rebuilds them on catalog changes. HWND bounds use physical pixels, capture exclusion uses `WDA_EXCLUDEFROMCAPTURE`, and a shared foreground hook restores topmost ordering for composited fullscreen apps
- **AI backends**: `claude -p` (Claude Code CLI, using the user's login), `codex exec -i` (Codex CLI, using the user's login), and an optional API endpoint the user configures (OpenAI or Anthropic format). No API keys ship in the app
- **Claude Code requests**: one ephemeral process per request, UTF-8 stream-JSON with labeled JPEG blocks and prior user/assistant turns (`shouldQuery: false` on historical users). Flags verified against Claude Code 2.1.318: safe mode preserves login while excluding customizations, built-in/MCP tools and slash commands are disabled, and session persistence is off. Timeout/cancellation kills the process tree. Router/UI wiring is still pending in E5.
- **Routing**: `clicky.config.json` maps each job (`answer`, `pointing`) to a backend, plus a `fallback` backend. It's read from next to `Clicky.exe`, else `%APPDATA%\Clicky\`, and is editable from the tray menu; hand edits are re-read when the file is saved (`FileSystemWatcher`, 250 ms debounce), a file that does not parse keeps the current settings and blocks tray saves until fixed
- **Timing and limit settings**: `history.hideSeconds`, `overlay.*` (bubble holds, drawing time), `voice.tapMaxMs`/`doubleTapGapMs`, `dictation.pauseBeforePolishSeconds`, `jobRouting.complexWordCount`, `ai.historyExchanges`, `claudeCodeCli.sessionIdleMinutes`, `screen.*` (screenshot size, JPEG quality, screen/page text cap) and `apiEndpoint.maxTokens`. Defaults are the old built-in values; each is clamped in its `Get…()` method in `ClickyConfiguration.cs` and read live, so a saved edit applies without a restart
- **Voice**: Whisper.net (local) for STT and Kokoro-82M (local) for TTS by default; AssemblyAI / ElevenLabs are not built yet (only if local feels slow after E8)
- **Speech-to-text** (E6 modules at 100% line + branch coverage; the real-Whisper tests need `ggml-base.en.bin` cached, which the app or the LiveWhisper test downloads): `PushToTalkDictation` records the default mic with NAudio WaveIn (16 kHz mono PCM16, Mac level formula drives the waveform) while the shortcut is held and transcribes on release; clips under 0.3 s or quieter than -40 dBFS are skipped, all-zero audio is reported as a blocked mic (privacy registry keys). Whisper.net runs in-process on the **Vulkan** runtime (Arc GPU: base.en 0.36 s for a 3 s clip vs ~4 s on CPU), falling back to CPU automatically; the GGML model (`voice.whisperModel`, default `base.en`) is downloaded with progress to `%LOCALAPPDATA%\Clicky\models`, loaded once, warmed up on silence (first Vulkan decode compiles shaders) and swapped when the setting changes. Whisper.net only finds its native DLLs in `runtimes\` beside the exe (not in the single-file extraction folder), so the csproj target `KeepWhisperNativeLibrariesBesideExe` publishes the win-x64 CPU + Vulkan builds there and drops other platforms. A non-empty transcript goes to the shared answer step (see Voice pipeline); an empty one returns to idle
- **Voice pipeline** (E8): `CompanionInteractionStateMachine` is the single owner of the voice state (pure trigger table: press -> Listening from anywhere, clip -> Processing, reply -> Responding, end -> Idle; `CursorOverlayManager.HoldListeningCue` keeps the overlay and panel showing Idle until the press's first microphone samples arrive, while the state itself is Listening from the press). Release -> transcribe -> `TypedScreenQuestionRunner.AnswerAsync` (shared with the tray's typed question): capture -> router (job Answer, history) -> bubble + PointAt -> speak the tag-stripped reply -> Idle and the transient hide (scheduled after speech). Errors go in the bubble plus a short spoken line. A press calls `InterruptCurrentAnswer` first: cancels the turn (CLI process tree killed), stops speech, hides the bubble. Console and Trace output is also written to `%LOCALAPPDATA%\Clicky\logs\clicky-yyyyMMdd.log` (a new file at midnight; files dated more than 7 days back are deleted at start-up and each new day, never the open one; conversation text only with the top-level `logText` on), or to `logs\` beside the exe when `clicky.config.json` sits there (the verify harness), so test runs stay out of the real log. "Start with Windows" = HKCU Run value `Clicky`; the config follows the registry on start.
- **Text-to-speech** (E7): `KokoroLocalSpeaker` (`ITextToSpeechSpeaker`) runs Kokoro-82M in-process through KokoroSharp on ONNX Runtime **CPU** (DirectML crashes on the Arc GPU in `ConvTranspose`). The model (`kokoro-v1.0.onnx`, ~320 MB) is downloaded by our own `ModelFileDownload` into `%LOCALAPPDATA%\Clicky\models` (KokoroSharp's downloader writes to the current directory), loaded once at start-up and warmed up with one silent synthesis; a failed load is retried after 30 s, 2 min, then every 10 min (a config save retries at once). `voice.kokoroVoice` (default `af_heart`) names a `.npy` in `voices\` beside the exe; the csproj copies the package's top-level v1.0 voices there via `$(PkgKokoroSharp)` and keeps them out of the bundle. KokoroSharp's own `KokoroTTS`/`SpeakFast` player is deliberately not used: it runs inference on its own thread with no exception handling (an ONNX error would end Clicky) and signals the end of speech only by callback (a mid-reply failure would hang). Instead the speaker calls `KokoroModel.Infer` (behind the `KokoroInference` seam) chunk by chunk in its own task, one run at a time under a lock, and plays through an NAudio `BufferedWaveProvider` + `WaveOutEvent`, with the first chunk capped at 30 tokens (~0.8 s to first sound on the dev CPU vs ~2 s at KokoroSharp's default 200) and its punctuation pauses. `SpeakAsync` never throws and finishes when the audio has played or `StopSpeaking` runs (returns at once; an in-progress ONNX run finishes in the background); push-to-talk press stops it. Until Kokoro is ready, or if it fails before the first sound, `WindowsBuiltInSpeaker` (WinRT `SpeechSynthesizer` + NAudio WaveOut) says the reply; a failure mid-reply just stops. The config store migrates the pre-E7 default `"textToSpeech": "edge-tts"` to `kokoro-local` on load and saves the file. Tray "Speak test line" is the E7 checkpoint. `MisakiSharp.dll` (Kokoro's English dictionaries) adds ~66 MB to the exe.
- **Woof Juno (opt-in voice)**: `voice.voiceEngine` (`kokoro` default, `woof-juno`; a new key, so the old `textToSpeech` values in older configs stay ignored; Settings > Voice > "Voice engine"). Kokoro stays the default because Woof is under the Underdog Non-Commercial License 1.0 (any company or paid use needs the user's own licence, license@conway.tech); picking Woof shows that licence (`ClickyAppParts.AskWoofLicenseSoon`), yes saves `voice.woofLicenseAccepted`, no puts the setting back to Kokoro. `WoofSpeaker` wraps `KokoroLocalSpeaker` (the default and the fallback): only once Woof is picked and accepted does `WoofSetup` download the pinned files (`LoyalAI/Underdog-Woof` at `be70296`, SHA-256 checked, 41 MB) into `<models>\woof`, find a Python ≥3.10 from the PEP 514 registry entries and, **only if there is none**, install python.org's 3.14.10 (pinned SHA-256, per user, no PATH/launcher/associations), then make `<models>\woofenv` with numpy. Python is never looked for or installed unless Woof is picked. `WoofVoice` runs `Voice\woof_helper.py` (shipped beside the exe) with `-I` and one BLAS thread: JSON lines in, little-endian `(id, count)` + float32 frames out, one per Woof piece, so the first piece plays while the next is made. Woof reads the raw reply with its own normalizer (not `SpokenText`). Kokoro speaks until Woof is ready, if setup fails (a config save retries), and for the whole reply if Woof fails before any sound. Status shows "Voice by Underdog Woof", as Woof's NOTICE asks. Findings behind the choice (accuracy, speed, licence): `reports/Underdog Woof versus Kokoro.md`.
- **Meeting notes** (`Meeting/`): tray "Start meeting notes" captures the microphone ("Me") and the sound output plus the Teams call device ("Them") with NAudio WASAPI, cuts speech with Silero VAD, transcribes, names voices with CAM++ (memory only), suggests answers to the other side's questions through a warm Claude session, and writes `<meetings>\yyyy-MM-dd HHmm meeting.md` with Opus notes. Stop & save stops the meeting once (`MeetingStop`); a failed save keeps the meeting, and the next press writes the same notes again (to the folder Settings names then). Quitting Clicky mid-meeting stops and saves it too (`ClickyAppParts.Shutdown` calls `MeetingController.StopForExit`: 2 s for last words, the notes pass cut at 5 s so the transcript is saved alone, given up at 10 s). No audio is stored. `meeting.transcription.provider` picks what hears the call: `local` (default; `meeting.transcription.localModel` picks `whisper-base` (whisper.cpp base.en, default), `whisper-small` or `parakeet`), `elevenlabs` (listed first of the paid services: best at overlapping speech in the 3 Dec tests) / `assemblyai` / `deepgram` (one WebSocket per source in `MeetingLiveStream`, reconnecting; `MeetingCloudCoverage` lets the local model fill only what the service missed; a service speaker from a source's first stream's first connection is taken as the service says via `SpeakerClusterer.Enroll` and never merged with another, while speakers after a reconnect or a switch are matched by voice (`MeetingStreamOrigin` numbers each stream, so no two streams share a speaker key)) or `openai-compatible` / `gemini-compatible` (each Silero piece uploaded instead of decoded). Each service keeps its own `baseUrl`, `model` and DPAPI `apiKey`; every key in the file is listed once by `ClickyConfiguration.ApiKeySlots()`, and `ApiKeyCheck` tests a key with one cheap authenticated read. Cloud lines keep their audio for the voice and echo checks; a turned-down key, a failed service or a per-piece service's unusable address or model (`MeetingTranscriberChoices.StartingPlan`) falls back to local and the panel says so. The panel's source line is a button: its list (`MeetingTranscriberChoices`: local plus every service with a saved key, or "Add a service key…" opening Settings at Meetings) saves the pick to `meeting.transcription.provider` and switches the running meeting through `MeetingTranscriberRoute` (one per meeting: the session's decode, where each Silero piece goes, the streams opened on a source's first audio; a switch stops the old streams' audio, gives them 8 s for their last words while pieces begun before the switch wait in the old coverage, then decodes what they never covered); the consent note follows the new service and the status asks for it again. Clicking another speaker's label in the panel's transcript corrects it: **Same person as…** (the other speakers heard so far, most recent first) merges that speaker into the chosen one everywhere (`SpeakerClusterer.Merge` joins the centroids and retires the number, a service speaker labelled it is remapped, names read from the meeting window follow, the kept speaker's name first), and **Someone else** moves that line alone to a new speaker founded on its voice print (`SpeakerClusterer.Separate`; only the last 6 "Them" lines' prints are kept, in memory, dropped at the tidy-up). The end's `Regroup` starts from the user's merges and never merges a split-off speaker back, and corrected lines aren't guessed again. `meeting.microphoneDevice` / `meeting.outputDevice` (Windows endpoint ids; null = the Windows default, followed when it changes) pick what is heard, from the panel's Devices menu or Settings > Meetings > Devices; a pick mid-meeting reopens just that channel (the controller follows `ConfigurationChanged`), a chosen device that is missing or disabled falls back to the default with a panel status line until Windows reports it back, and the meeting app's call device is looked for beside the chosen output. `MeetingAudioDevices.Classify` tells headphones from speakers (form factor, then Bluetooth hands-free bus, then a worn-sounding name; a Bluetooth "Speakers" stays unknown); `MeetingAudioCapture.CallHeardOn` / `CallHeardOnChanged` say where the call is heard (the call device when it is looped back on its own, else the output), shown beside Devices and meant for the echo canceller's switch (`OnHeadphones`). `MeetingEchoCanceller` takes the PC's sound out of the mic before the cutter, the local model or a service hears it (32 ms later; `Enabled`, default on, read per buffer, follows `CallHeardOnChanged`: off when the call is on headphones): this laptop's Intel SST DSP already cancels echo on every capture mode including RAW, so the Voice Capture DSP and Communications-mode AEC add nothing, and the managed canceller works on top of it (GCC-PHAT delay, 256 ms PBFDAF two-path filter, coherence residual suppressor, mic turned down for at most 2 s of output until the delay is found); `MeetingEchoGate` and the text dedupe stay as the backstop
- **Tray panel**: left-click the tray icon toggles a borderless, non-activating companion panel placed next to the taskbar on whichever edge/monitor it's on; right-click opens a menu with the same backend pickers. Panel UI avoids ComboBox/Popup because popups misbehave in a window that never activates
- **Multi-agent hand-off**: `windows/HANDOFF.md` is a stub that keeps `RELAY-STATUS: complete` (the porting hand-off and plan are archived in `windows/archive/`); write the current ticket there to restart a hand-off; `windows/agent-relay/relay.ps1` alternates Claude Code and Codex CLI headlessly when one hits its usage limit
- **Push-to-talk**: `GlobalPushToTalkKeyboardHook` installs a listen-only `WH_KEYBOARD_LL` hook on its own message-loop thread (never swallows keys; reinstalled every 10 s because Windows silently drops slow hooks; a foreground change mid-press releases). `pushToTalkShortcut` in the config (default `ctrl+alt`, e.g. `ctrl+shift+space`) is parsed by `PushToTalkShortcut`; invalid values fall back to ctrl+alt. Ctrl+Alt is AltGr on many layouts; Windows sends AltGr as Left Ctrl + Right Alt downs with the same hook `time`, and `PushToTalkShortcutStateMachine` ignores that pair, so typing AltGr characters doesn't start push-to-talk (a real Ctrl then Right Alt still does). The panel's AltGr note stays until that is confirmed on a real AltGr layout
- **Screen capture**: `CompanionScreenCaptureUtility` captures every monitor in parallel with Windows Graphics Capture (one frame per monitor via `IGraphicsCaptureItemInterop.CreateForMonitor`, system cursor off, yellow capture border turned off on Windows 11 via `GraphicsCaptureAccess.RequestAccessAsync(Borderless)`, which unpackaged apps get without a prompt; Windows 10 keeps it), falling back per monitor to GDI `CopyFromScreen`. Both paths encode through one WinRT `BitmapEncoder` (Mac sizing: long side 1280, other side truncated; JPEG 0.8). Clicky's overlays and panel set `WDA_EXCLUDEFROMCAPTURE`, which both paths honour. The project targets `net8.0-windows10.0.22000.0` for the WinRT APIs
- **First-run guide** (`Guide/`): on first launch (no `guide.json` offer recorded and no conversation history) a card offers "Show me around"; tray "Show me around…" reopens it at the first unfinished chapter. Chapters are plain step lists in `Guide/Chapters/` (title, body, keys, target, `IsDone` / `StuckHint` / `DivertTo` on a `GuideSignal`; optional `Choices` (`GuideChoice(Id, Label)`, full-width card buttons `Guide.Choice.<id>`) with `ChoiceState(choiceId, GuideContext)` -> `GuideChoiceState(Detail, IsEnabled)` and `Choose(choiceId, configuration)`, and `ShowWhen(GuideContext)`; `GuideContext` = live configuration, the hub's latest CLI report and the choices clicked since the start); `GuideRunner` is the pure state machine (Next on every step, Back crosses chapters, Skip chapter, ×, never auto-advances; skips steps whose `ShowWhen` fails, read live so a choice re-plans the steps after it); a choice click is saved through the config store by `ClickyGuide.MakeChoice`, then published as `GuideSignal.ChoiceMade(StepId, ChoiceId)`; the presenter re-reads choice states after every signal; `GuideSignalHub` turns the turn event log, push-to-talk gestures, tray clicks, config saves, other apps coming forward, dictation results and meeting start/stop into signals; the meeting panel's controls are found from outside by their visible text (`GuideMeetingPanel`). `GuideStepWatcher` runs what a step waits on, only while it shows (cancelled when it changes or closes, nothing for a step reached with Back): the 20 s "Keys not working?" hint on 1.1, a silent CLI pre-flight the first time Talk 1.2 shows after a start (the configured main AI can't answer: a CLI not installed or signed out, an API with no address or model -> Choose your AI, then back), the CLI report on 5.1 and 5 s polls of one CLI on each install / sign-in step (`SignInChapter.CliWaits`); a step's card action runs a handler App registers by id: "Open Notepad" for Dictate, and `GuideSetupActions` registers the Talk / Keys / Choose your AI card buttons (open Settings at a page, scroll to and ring the row once laid out, copy the Claude Code install command, `LaunchSignIn`, open the Codex docs). Choose your AI (`GuideChapterId.SignIn`): 5.1 pick the main AI (Claude Code / Codex / API key, each with its probed state; writes `jobRouting.answer`), then only what it lacks (install, sign in to that CLI; or the API preset (OpenAI / Anthropic / OpenRouter / Local / Custom: format and base URL only) and "Add your key and model", done by a passing answering-API Test), 5.8 an optional backup (the main greyed, ready ones marked; writes `jobRouting.fallback`, No backup -> null) set up the same way only if picked there; a pick keeps `jobRouting.complex` only if it is the main or the backup, else null. Next and Skip chapter change no routing. The app also publishes the speech model's status (1.1's download percentage) and every Settings key check (works or not, the row's message, never the key). The card is non-activating and excluded from capture, never speaks, and follows reduced motion, high contrast and transparency off. Progress lives in `guide.json` next to the config, not in `clicky.config.json`; `CLICKY_GUIDE_EVENTS=1` alone writes a local `%LOCALAPPDATA%\Clicky\guide\events.jsonl` (step ids and timings, never transcripts, keys or window titles)
- **Shared with Mac verbatim**: both system prompts and the `[POINT:x,y:label:screenN]` regex. If you change one, change both

### Windows Key Files

| File | Lines | Purpose |
|------|-------|---------|
| `windows/Clicky.Windows/App.xaml.cs` | ~80 | Tray-only entry point. Single-instance guard, loads config, wires tray icon + context menu + companion panel, owns monitor catalog and overlay lifetime (Show Clicky setting -> `SetCursorAlwaysVisible`, overlay status -> panel), disposes the tray icon first on exit |
| `windows/Clicky.Windows/Tray/TrayIconManager.cs` | ~115 | `NotifyIcon` with a code-drawn blue cursor icon. Left-click raises `TrayIconLeftClicked(point)`; right-click shows the context menu |
| `windows/Clicky.Windows/Tray/TrayContextMenu.cs` | ~75 | Right-click menu: Answer / Pointing / Fallback backend submenus (checked from config), Meeting transcription (a service with no key opens `ApiKeyDialog`; Keys and models… opens Settings at Meetings), Open config file, Settings…, Ask about my screen… (`TypedQuestionWindow`), Test pointing, Save debug screenshots, config error line, Quit |
| `windows/Clicky.Windows/Tray/CompanionPanelWindow.xaml(.cs)` | ~520 | Floating dark panel. `WS_EX_NOACTIVATE` (never steals focus), so outside clicks are caught with a `WH_MOUSE_LL` hook and Escape with `RegisterHotKey`, both only while visible. Status, push-to-talk hint, Show Clicky switch, backend segmented pickers, config error banner, Quit |
| `windows/Clicky.Windows/Tray/CompanionPanelPlacement.cs` | ~90 | Pure placement math: detects the taskbar edge from the monitor work area and positions the panel next to the tray click on any edge / monitor (physical pixels) |
| `windows/Clicky.Windows/Input/GlobalPushToTalkKeyboardHook.cs` | ~330 | Low-level keyboard hook thread (GetMessage loop, foreground WinEvent, periodic reinstall, `ChangeShortcut` posted to the thread); raises `ShortcutTransitioned` on the hook thread |
| `windows/Clicky.Windows/Input/PushToTalkShortcut.cs` / `PushToTalkShortcutStateMachine.cs` | ~100 / ~120 | Shortcut string parser and the pure press/release state machine (port of Mac `BuddyPushToTalkShortcut.shortcutTransition`) |
| `windows/Clicky.Windows/Tray/CompanionPanelText.cs` | ~90 | Status text / dot color mapping (port of `statusText` in `CompanionPanelView.swift`) and shortcut display formatting |
| `windows/Clicky.Windows/Tray/BackendRoutingPickerRows.cs` | ~85 | The Answer / Fallback / model / API format / Dictation model picker definitions shared by the panel, tray menu and (Dictation model) the dictation notepad; opens the config file |
| `windows/Clicky.Windows/Settings/SettingsCatalog.cs` | ~330 | Every setting declared once (page, section, label, help, kind, get/set, range from the config's named clamp constants, AutomationId `Setting.<json path>`); meeting price lines; shortcut validators |
| `windows/Clicky.Windows/Settings/SettingsWindow.cs` | ~490 | Single-instance Settings window (`Open(store, tester, page)`): page list, search by label, one control per kind; toggles/choices save at once, typed values on Enter or focus loss, keys only through Save (DPAPI first); `ApiKeyTester` seam |
| `windows/Clicky.Windows/Settings/ApiKeyDialog.cs` | ~180 | "Add your <service> key" dialog from the tray: masked key + Paste, Get a key link, model (and address for compatible servers); Test and save switches the meeting service only after the key is saved |
| `windows/Clicky.Windows/Tray/ClickyDesignSystem.xaml` | ~135 | Colors and corner radii from `DesignSystem.swift`, plus shared button / switch / segment styles (hand cursor + hover) |
| `windows/Clicky.Windows/app.manifest` | ~25 | PerMonitorV2 DPI awareness |
| `windows/Clicky.Windows/Display/DisplayMonitorCatalog.cs` | ~150 | Win32 monitor enumeration and dispatcher notifications when display geometry or DPI changes |
| `windows/Clicky.Windows/Display/DisplayMonitor.cs` | ~35 | Immutable monitor identity, physical bounds, work area, DPI scales and half-open containment |
| `windows/Clicky.Windows/Display/PixelRect.cs` | ~10 | Physical pixel rectangle shared by monitor discovery and tray panel placement |
| `windows/Clicky.Windows/Overlay/CursorOverlayWindow.cs` | ~160 | Transparent WPF host with native click-through/no-activate styles, capture exclusion, physical monitor bounds and DPI refresh notifications |
| `windows/Clicky.Windows/Overlay/CursorOverlayManager.cs` | ~340 | Per-monitor overlay creation/rebuild/disposal, shared foreground hook to restore topmost ordering, per-frame mouse tracking via `CompositionTarget.Rendering` (only while visible); Show Clicky / transient mode with Mac fades; broadcasts voice state, response text and `PointAt`; `CompanionStatusChanged` feeds the tray panel |
| `windows/Clicky.Windows/Overlay/BlueCursorView.xaml(.cs)` | ~450 | Port of Mac `BlueCursorView`: blue triangle with glow, trails the mouse at +(35, 25) DIPs, drawn only on the mouse's monitor; pointing sequence (fly, streamed bubble, hold, fade, fly back) driven per frame; voice-state waveform / spinner / triangle cross-fades; response text bubble (port of `CompanionResponseOverlay`) |
| `windows/Clicky.Windows/Overlay/TypedQuestionWindow.cs` | ~250 | Tray "Ask about my screen…" box (the runner's default `AskTypedQuestion`): floating DS card, multi-line; Shift+Enter or Send sends the trimmed text, Enter is a new line, Esc/Cancel asks nothing; key caps hint, placeholder, Send disabled while blank; materialize in/out (opacity only without Animation effects), solid without Transparency effects, system colours in high contrast. Only `Ask()` (reads the settings, `ShowDialog`) is excluded from coverage |
| `windows/Clicky.Windows/Overlay/PointingTestTour.cs` | ~80 | Tray "Test pointing": top-left / centre / bottom-right of every monitor via the screenshot-pixel mapping, one stop at a time |
| `windows/Clicky.Windows/Overlay/PointingFlightArc.cs` | ~60 | Mac bezier flight math (duration, arc, tangent rotation, scale pulse) + landing spot beside target |
| `windows/Clicky.Windows/Overlay/CursorFollowSpring.cs` | ~65 | SwiftUI `.spring(response, dampingFraction)` integrated per frame (cursor follow, bubble pop) |
| `windows/Clicky.Windows/Overlay/OverlayCoordinateMapper.cs` | ~35 | Screenshot px → global physical px (clamped onto the captured monitor) → one overlay's DIPs |
| `windows/Clicky.Windows/ScreenCapture/CompanionScreenCaptureUtility.cs` | ~180 | Port of `CompanionScreenCaptureUtility.swift`: cursor screen first, parallel WGC per monitor with GDI fallback, shared downscale + JPEG encoder |
| `windows/Clicky.Windows/ScreenCapture/WindowsGraphicsMonitorCapture.cs` | ~120 | WGC: D3D11 device (hardware, else WARP), capture item per HMONITOR, one frame copied to a `SoftwareBitmap` |
| `windows/Clicky.Windows/ScreenCapture/CompanionScreenCaptureLayout.cs` | ~50 | Pure Mac screenshot sizing, cursor-first ordering and verbatim screen labels (also used by `PointingTestTour`) |
| `windows/Clicky.Windows/ScreenCapture/CompanionScreenCapture.cs` | ~30 | Capture record: JPEG, label, captured monitor bounds, screenshot size, method and duration |
| `windows/Clicky.Windows/ScreenCapture/DebugScreenshotWriter.cs` | ~45 | Tray "Save debug screenshots": JPEGs + `capture-log.txt` in `%TEMP%\Clicky\debug-screenshots\<time>`, opened in Explorer |
| `windows/Clicky.Windows/ScreenCapture/ScreenTextReader.cs` | ~75 | SN-1: built-in Windows OCR on each monitor's full-resolution pixels, started at capture → one `[screen text]` context line (per screen, reading order, 4,000-character cap, 1.5 s budget, empty when OCR is missing), fenced by `[screen text start]`/`[screen text end]` like the `[page]` line's `[page data start]`/`[page data end]` (`CompanionTurnContext.Fence` strips copies of the markers so read text cannot close the fence); config `readScreenText` |
| `windows/Clicky.Windows/Companion/CompanionVoiceState.cs` | ~20 | Idle / Listening / Processing / Responding |
| `windows/Clicky.Windows/Companion/CompanionSystemPrompts.cs` | ~75 | System prompts copied verbatim from `CompanionManager.swift` |
| `windows/Clicky.Windows/Companion/PointTagParser.cs` | ~80 | Port of `parsePointingCoordinates`, with the same regex |
| `windows/Clicky.Windows/Configuration/ClickyConfiguration.cs` | ~170 | `clicky.config.json` model: job routing, backend settings, voice settings, shortcut |
| `windows/Clicky.Windows/Configuration/ClickyConfigurationStore.cs` | ~130 | Load/create/save config. Atomic writes; never overwrites a file it failed to parse |
| `windows/Clicky.Windows/AI/ICompanionChatBackend.cs` | ~45 | Backend interface and request records (labeled screenshots, history, prompts) |
| `windows/Clicky.Windows/AI/ClaudeCodeCliChatBackend.cs` | ~35 | Claude Code backend using the configured executable, model and timeout; actionable installation/login errors |
| `windows/Clicky.Windows/AI/ClaudeCodeCliProtocol.cs` | ~140 | Stream-JSON arguments, prior turns and labeled image serialization, final-result/error parsing; no CLI or network calls |
| `windows/Clicky.Windows/AI/CodexCliChatBackend.cs` | ~65 | Codex backend: per-request temp folder (screenshots as JPEG files + `-o` last-message file), deleted afterwards; install/login errors |
| `windows/Clicky.Windows/AI/CodexCliProtocol.cs` | ~95 | `codex exec` arguments (read-only, ephemeral, one `--image` per screenshot, prompt on stdin; `--search` only when `codexCli.webSearch` is on and the request is not the router's fallback), system prompt/history/labels folded into one prompt, result/error parsing |
| `windows/Clicky.Windows/AI/CliChatProcess.cs` | ~95 | Hidden child-process execution with concurrent pipe draining, timeout/cancellation, and process-tree cleanup; resolves bare names on PATH as .exe/.cmd/.bat (npm shims) |
| `windows/Clicky.Windows/AI/CliSignInProbe.cs` | ~175 | For the onboarding guide: is Claude Code / Codex installed (`--version`) and signed in (`claude auth status --text`, `codex login status`; unrecognised output is Unknown), 10 s per command through `CliChatProcess`; whether `ANTHROPIC_API_KEY` / `OPENAI_API_KEY` is set (never the value); `WaitForAsync` polls every 5 s for up to 15 min; `LaunchSignIn` opens `claude auth login` / `codex login` in a PowerShell `-NoExit` console (path single-quoted, quotes doubled), so a failed login's error stays readable |
| `windows/Clicky.Windows/AI/ApiEndpointChatBackend.cs` / `OpenAiChatProtocol.cs` / `AnthropicMessagesProtocol.cs` | ~140 / ~110 / ~110 | `POST {baseUrl}/chat/completions` (OpenAI format) or `{baseUrl}/messages` (Anthropic format), SSE parsing, `max_completion_tokens` retry, setup / HTTP / unreachable / timeout errors; one shared HttpClient |
| `windows/Clicky.Windows/AI/ChatBackendRouter.cs` | ~60 | Per-job backend from live config routing, one fallback attempt, both errors reported if both fail |
| `windows/Clicky.Windows/Companion/CompanionConversationHistory.cs` | ~30 | Last 10 exchanges, replies stored with the [POINT] tag stripped |
| `windows/Clicky.Windows/Companion/CompanionScreenQuestion.cs` | ~40 | Builds the request from captures (labels + image dimensions) and maps a reply's [POINT] to a physical pixel (`:screenN` or cursor screen) |
| `windows/Clicky.Windows/Companion/TypedScreenQuestionRunner.cs` | ~165 | The answer step for voice and the tray's typed question: capture -> router -> bubble -> PointAt -> speech; interrupt/cancel; builds the router |
| `windows/Clicky.Windows/Companion/CompanionInteractionStateMachine.cs` | ~55 | Single owner of `CompanionVoiceState`; pure trigger -> state table |
| `windows/Clicky.Windows/Logging/ClickyLogFile.cs` | ~80 | Tees console + Trace into the daily log file, moves to a new file at midnight, deletes files dated more than 7 days back |
| `windows/Clicky.Windows/Logging/MachineLoad.cs` | ~65 | Whole-PC free memory (`GlobalMemoryStatusEx`) and CPU busy % over a window (`GetSystemTimes`) for log lines; the Kokoro first-sound lines append `availMB=` / `cpu=`; `memory: private= gcHeap= availMB= commit=%` is logged at launch and every 15 min, beside `tray ready +ms`, `Correction model ready (+ms)`, `shutdown: tray / panel / session-ending` and the exit code |
| `windows/Clicky.Windows/Logging/UnhandledExceptionHandlers.cs` | ~45 | Logs every uncaught exception (UI thread, background thread, unobserved task). A UI-thread one is marked handled during Quit or when out of memory (then Clicky quits cleanly); any other still crashes |
| `windows/Clicky.Windows/Configuration/WindowsStartupRegistration.cs` | ~60 | "Start with Windows" HKCU Run value for the running exe |
| `windows/Clicky.Windows/Voice/MicrophoneRecorder.cs` | ~115 | NAudio WaveIn per recording (16 kHz mono PCM16), float samples + smoothed level event; mic-missing / blocked errors |
| `windows/Clicky.Windows/Voice/SpeechClip.cs` | ~105 | Pure: too-short / silent / all-zero checks, padding past whisper.cpp's 1 s minimum, transcript marker cleanup, Mac audio level |
| `windows/Clicky.Windows/Voice/WhisperModelFile.cs` | ~50 | Validated model name -> ggml file in %LOCALAPPDATA%\Clicky\models, downloaded through `ModelFileDownload` |
| `windows/Clicky.Windows/Voice/ModelFileDownload.cs` | ~60 | Shared models folder + HTTP download with percent progress via a .part file (Whisper and Kokoro) |
| `windows/Clicky.Windows/Voice/KokoroLocalSpeaker.cs` | ~330 | `ITextToSpeechSpeaker`, factory (Kokoro only), `KokoroInference` seam, Kokoro download/load/warm-up, voice lookup, own chunked synthesis + NAudio playback with stop, Windows-voice fallback |
| `windows/Clicky.Windows/Voice/SpokenText.cs` | ~390 | Spells numbers, money, dates, times, codes, file names, abbreviations and symbols as English words before Kokoro reads a line (English voices only, via `PrepareForSpeech`); ordered regex rules, PC date order for slashed dates |
| `windows/Clicky.Windows/Voice/WoofSpeaker.cs` | ~270 | Opt-in Woof Juno speaker around Kokoro: licence check, background setup, filler prerender, piece-by-piece playback with line starts, Kokoro fallback |
| `windows/Clicky.Windows/Voice/WoofSetup.cs` | ~155 | Pinned Woof download + SHA-256 check, PEP 514 Python lookup, Python install only when missing, private venv + numpy |
| `windows/Clicky.Windows/Voice/WoofVoice.cs` / `woof_helper.py` | ~150 / ~50 | Stream protocol to the Python helper (ready signal, per-line channels, stopped lines' leftovers dropped) and the helper itself |
| `windows/Clicky.Windows/Voice/WindowsBuiltInSpeaker.cs` | ~75 | Fallback voice: WinRT SpeechSynthesizer to WAV, played and stopped with NAudio WaveOutEvent |
| `windows/Clicky.Windows/Voice/WhisperLocalTranscriber.cs` | ~140 | `ISpeechToTextTranscriber`, factory (Whisper only; AssemblyAI not built), in-process Whisper.net: load once, warm up, swap on setting change, status events |
| `windows/Clicky.Windows/Voice/MicrophonePrivacy.cs` | ~45 | Reads the microphone ConsentStore keys (device, user, desktop apps) and the fix-it text |
| `windows/Clicky.Windows/Voice/PushToTalkDictation.cs` | ~240 | Shortcut press -> record + Listening (the visible cue waits for the first samples); release -> Processing -> transcript in log + panel note -> answer step (or Idle if empty); a held press with too short a clip says the mic was still starting; stale-press guard |
| `windows/Clicky.Windows/Voice/ParakeetTdtModel.cs` | ~170 | Parakeet TDT 0.6B v3 as plain ONNX on the shipped ONNX Runtime (CPU, 4 threads): mel features -> int8 encoder -> greedy TDT decode with token frames; vocab, word grouping |
| `windows/Clicky.Windows/Voice/ParakeetTranscriber.cs` | ~300 | `dictation.speechModel: "parakeet"` (T14.2f): pinned + SHA-256-checked download/load; live dictation cut at pauses and decoded per piece with 2 s of context |
| `windows/Clicky.Windows/Voice/DictationSpeechToText.cs` | ~170 | The notepad's speech model from `dictation.speechModel` (nemotron / parakeet / api, T14.2g): each note keeps the model it started with (a dropped Parakeet is disposed when its note ends); Parakeet loading or the API failing means Nemotron hears the note |
| `windows/Clicky.Windows/Voice/DictationNotepadSession.cs` | ~310 | One notepad dictation (E12): live words, phrase polish after a pause, the stop types the note into the window in front; `Finished(TextInsertionResult)` fires on the UI thread once the note was handed to that window (Inserted, or why not), not on cancel, silence or the 10-minute stop |
| `windows/Clicky.Windows/Voice/ApiDictationTranscriber.cs` | ~135 | `dictation.speechModel: "api"` (T14.2h): the whole note as a 16-bit WAV to an OpenAI-compatible `POST {baseUrl}/audio/transcriptions` (https or loopback, no redirects, DPAPI key), errors that name the setting to check |
| `windows/Clicky.Windows/Configuration/MeetingTranscriptionSettings.cs` | ~95 | `meeting.transcription`: provider string, language, one `MeetingServiceSettings` (baseUrl, model, apiKey) per paid service with current default models |
| `windows/Clicky.Windows/Configuration/ApiKeyCheck.cs` | ~125 | "Test key": one cheap authenticated GET per key slot (projects, models, account), plain-words result, key never echoed; the answering API's key (optional: a local server is tested without one) is then followed by one tiny real request in its format (built by `ApiEndpointChatBackend.BuildRequest`: the configured model or none, 1 token, an 8x8 JPEG) that says whether the model answered, can't read images, isn't there for the key, or what the server said |
| `windows/Clicky.Windows/Meeting/MeetingLiveStream.cs` | ~340 | Socket seam, stream-to-meeting clock (gaps re-anchor), 100 ms PCM frames, keep-alive, retry 1/2/5/10/30 s, turned-down key stops it |
| `windows/Clicky.Windows/Meeting/MeetingStreamProtocols.cs` | ~200 | Deepgram (`mip_opt_out`), AssemblyAI v3 and ElevenLabs Scribe realtime: address, key header, audio framing, final-message parsing into speaker runs |
| `windows/Clicky.Windows/Meeting/MeetingTranscriberRoute.cs` / `MeetingTranscriberChoices.cs` | ~165 / ~50 | What hears the running meeting and the switch mid-meeting (streams per source, old streams drained, uncovered pieces decoded once); the panel's list, source line and switch status |
| `windows/Clicky.Windows/Meeting/MeetingEchoCanceller.cs` | ~550 | Acoustic echo canceller for "Me": loopback buffers as the reference (summed, gaps on the meeting clock), GCC-PHAT delay search and tracking, PBFDAF NLMS (16 x 16 ms) foreground/background, coherence suppressor; `CLICKY_ECHO_RECORD` / `CLICKY_ECHO_REPLAY` benches in `MeetingEchoCancellerBench` |
| `windows/Clicky.Windows/Meeting/MeetingCloudCoverage.cs` / `MeetingAudioHistory.cs` | ~75 / ~65 | Which locally cut pieces a service missed (held until covered, handed back on a drop or when no line reached them in 30 s); last 60 s of a source in memory for a cloud line's voice and echo checks |
| `windows/Clicky.Windows/Meeting/GeminiPieceTranscriber.cs` | ~125 | Gemini `generateContent` per piece, and `MeetingPieceTranscriber` (cloud per piece, local on failure, local for the rest after a turned-down key) |
| `windows/Clicky.Windows/Meeting/MeetingAttendeeWatch.cs` | ~130 | When to screenshot the meeting window (with `MeetingAttendeeSchedule`), who was talking then, names per speaker for the panel and notes; display names cleaned (NFKC, no invisible or markdown characters, none posing as "Me"/"Speaker N") |
| `windows/Clicky.Windows/Meeting/MeetingSession.cs` / `SpeakerClusterer.cs` / `MeetingPanelWindow.cs` (speaker corrections) | ~490 / ~320 / ~440 | Lines carry an `Id`; `OtherSpeakers` / `SameSpeakerAs` / `SomeoneElse` under the lock lines are added with, `LinesChanged` relabels the panel; clusterer `Merge` (retired numbers, null centroids) and `Separate` (kept-apart pairs `Regroup` honours); panel speaker labels are `Hyperlink`s opening a `ContextMenu` (`MeetingSpeakerCorrections`) |
| `windows/Clicky.Windows/Meeting/MeetingAudioDevices.cs` / `MeetingAudioCapture.cs` | ~150 / ~400 | Device picker options (default, active devices, a chosen one shown as not connected), headphones/speakers/unknown from endpoint properties, real enumeration in excluded members; the capture opens chosen devices with fallback and notes, reopens on default, device-state and call-device changes, and raises `CallHeardOnChanged` |
| `windows/Clicky.Windows/Meeting/MeetingWindowFinder.cs` / `MeetingWindowCapture.cs` / `MeetingAttendeeReader.cs` / `MeetingSpeakerNames.cs` | ~150 / ~60 / ~170 / ~110 | Only a visible window clearly in a call (Teams, Zoom, Webex, Slack huddle, a Meet/Teams/Zoom/Webex call tab) is captured with WGC and read by Claude as JSON (names, count, highlighted speaker, self); a name is voted to a voice when one tile is highlighted while one voice talks |
| `windows/Clicky.Windows/Configuration/UserSecret.cs` | ~50 | DPAPI for the current Windows user: conversation history lines and `dpapi:` API keys (a plain `dictation.api.apiKey` or `apiEndpoint.apiKey` is encrypted when the config loads; the API endpoint backend decrypts its key per request) |
| `windows/Clicky.Windows.Tests/SpeechClipTests.cs` / `LiveWhisperTranscriptionTests.cs` | ~70 / ~75 | Clip checks, cleanup, level, model-name validation; opt-in (`CLICKY_LIVE_WHISPER=1`, `Category=LiveWhisper`) real download + JFK sample timing for base.en / small.en |
| `windows/Clicky.Windows.Tests/MicrophoneRecorderTests.cs` / `MicrophonePrivacyTests.cs` / `WhisperModelFileTests.cs` | ~125 / ~75 / ~125 | Fake `IWaveIn` (no device, open failure, PCM→float, levels, stop timeout); scratch HKCU keys standing in for both registry roots; fake HTTP handler + temp folder for download, progress, cache, 404, bad names |
| `windows/Clicky.Windows.Tests/WhisperLocalTranscriberTests.cs` / `PushToTalkDictationTests.cs` | ~230 / ~230 | Real Whisper on the cached base.en model served through the download seam (statuses, swap, stale download, failure + retry, dispose, cancel); press/release flow on an STA dispatcher with the real overlay, fake mic and fake transcriber (all notes, stale presses) |
| `windows/Clicky.Windows.Tests/KokoroLocalSpeakerTests.cs` / `LiveTextToSpeechTests.cs` | ~190 / ~120 | Fake download, fake model (slow / failing runs), fake sound output and recording fallback voice: full reply, error before sound -> Windows voice, error mid-reply -> stops, prompt stop, reply replaces reply, load failure + retry, progress, voice lookup, blank text, model download URL/cache, release on dispose, factory; opt-in and audible (`CLICKY_LIVE_TTS=1`, `Category=LiveTts`) real model timing and interrupt for Kokoro and the Windows voice |
| `windows/Clicky.Windows.Tests/VoiceTestFakes.cs` | ~140 | `FakeWaveIn`, fake transcriber, STA dispatcher helpers, offline speech via Windows System.Speech (PowerShell 5.1), cached-model path |
| `windows/Clicky.Windows.Tests/` | — | xUnit tests for parsing, config, panel placement, panel text, picker rows and display geometry |
| `windows/Clicky.Windows.Tests/ClaudeCodeCliProtocolTests.cs` / `ClaudeCodeCliChatBackendTests.cs` | ~145 / ~40 | Claude request/result protocol, tool restrictions, authentication errors, missing executable and invalid timeout tests |
| `windows/Clicky.Windows.Tests/CodexCliProtocolTests.cs` / `CodexCliChatBackendTests.cs` | ~105 / ~40 | Codex argument/prompt/result tests, login errors, missing executable + temp folder cleanup |
| `windows/Clicky.Windows.Tests/CliChatProcessTests.cs` | ~125 | Local PowerShell fixtures for UTF-8 pipes, early exit, cancellation and timeout killing parent/child; no AI CLI/network calls |
| `windows/Clicky.Windows.Tests/CliSignInProbeTests.cs` | ~265 | Probe with a fake runner and the real CLI outputs: signed in, signed out, API-key sign-in, not found, timeout, garbage, each env-var case, 5 s poll / 15 min stop / cancel, sign-in start info |
| `windows/Clicky.Windows.Tests/CursorOverlayWindowTests.cs` | ~200 | STA native-window tests for physical bounds, input/activation styles, capture affinity and overlay disposal |
| `windows/Clicky.Windows/Guide/GuideStep.cs` / `GuideSignal.cs` | ~80 / ~45 | Step and target records (`GuideTarget.TrayIcon` / `Element(id)` / `Named(name)`), a step's optional card action (`GuideAction(Label, Id)`, ids in `GuideActionIds`, handlers registered with `ClickyGuide.RegisterAction`), choices (`GuideChoice`, `GuideChoiceState`), `GuideContext`, chapter ids, and the open `partial record GuideSignal` the steps react to |
| `windows/Clicky.Windows/Guide/GuideRunner.cs` | ~240 | Pure guide state machine: current chapter/step, Next / Back / Skip chapter / Close, done-by-action, stuck hints, diverts to another chapter and back, `ShowWhen` against a live `GuideContext` (choices remembered until the next start), events for progress and the event log |
| `windows/Clicky.Windows/Guide/GuideChapters.cs` / `Chapters/*.cs` | ~35 / ~10-60 each | Chapter names and step lists: Welcome (launcher + "You're all set"), Talk 1.1-1.4 (1.4 typing, done when a typed turn starts), Dictate 2.1-2.3 (pick a box with "Open Notepad", dictate until `Inserted`, the notepad's model picker while it is open; empty while the dictation shortcut is off), Meetings 3.1-3.7 (practice run: start from the tray, see your words, consent note, devices, speakers (hidden on headphones), transcriber, stop & save), Keys 4.1-4.3 (ElevenLabs or the picked meeting service's row; Deepgram's show-once line), Choose your AI 5.1-5.14 (main AI choice with the environment-key warning; install / sign in / API preset / key and model for the main 5.2-5.7 and the picked backup 5.9-5.14, shown only when missing; backup choice 5.8; at most six show) |
| `windows/Clicky.Windows/Guide/GuideStepWatcher.cs` / `GuideSetupActions.cs` / `GuideSignal.Setup.cs` | ~140 / ~60 / ~30 | Per-step waiting (keys hint timer, main-AI pre-flight, the CLI report and per-CLI polls); the Talk / Keys / Choose your AI card buttons; their signals (typed turn, no talk key, model progress, key checked, Settings opened, CLI report / status) |
| `windows/Clicky.Windows/Guide/GuideProgress.cs` / `GuideEventLog.cs` | ~80 / ~60 | `guide.json` (offered, chapters done) next to the config; opt-in `CLICKY_GUIDE_EVENTS=1` JSONL of shown / viewed / completed / closed / first success |
| `windows/Clicky.Windows/Guide/GuideSignalHub.cs` | ~70 | Publishes guide signals: turn event log -> transcript / pointer / reply / failure / end, config saves -> changed Settings path; keeps the latest CLI report (each poll folded in) for `GuideContext` |
| `windows/Clicky.Windows/Guide/GuideSignal.Dictate.cs` / `GuideMeetingPanel.cs` | ~15 / ~80 | Dictation signals (`OtherAppFocused` from `CursorOverlayManager.OtherAppCameForward`, the existing foreground hook that skips Clicky's own windows; `DictationFinished` from `DictationNotepadSession.Finished`); the meeting panel seen from outside: `Follow` publishes `MeetingRunning` once the panel exists, finds its controls by visible text / name, gives them `Guide.Meeting.*` AutomationIds (never read aloud) and reports the consent note's click |
| `windows/Clicky.Windows/Guide/GuideCardWindow.xaml(.cs)` | ~175 / ~315 | The guide card: non-activating, capture-excluded, DS tokens, key caps that light while held, progress dots, a step's action button (own line above the row, `Guide.Action`), a step's choices (full-width rows, label over a state line, greyed when disabled, Narrator name "label, state"), Back / Skip / Next / ×, live regions, spring enter / glide / exit, high contrast and reduced motion |
| `windows/Clicky.Windows/Guide/GuideCardPlacement.cs` / `CriticalSpringEase.cs` | ~60 / ~35 | Pure card placement beside a target (preferred side, opposite, others, else a far corner) and the critically damped spring easing |
| `windows/Clicky.Windows/Guide/GuideTargetResolver.cs` / `GuidePresenter.cs` / `ClickyGuide.cs` | ~110 / ~130 / ~45 | Where a target is (tray icon from the last click or the taskbar corner, Clicky's own elements by AutomationId/Name; `BringIntoView` scrolls a row into view after an action opened its window); shows each step (buddy flies there, ring redrawn every 20 s, card placed); app-level wiring and first-run offer |
| `windows/Clicky.Windows/Overlay/KeyCapVisual.cs` | ~40 | Shared key-cap look (history peek and guide card), lit in the accent while held |
| `windows/Clicky.Windows.Tests/GuideRunnerTests.cs` / `GuideScriptTests.cs` / `GuideProgressAndEventsTests.cs` | ~300 / ~105 / ~210 | Runner navigation and diverts, script lint (titles <= 5 words, bodies <= 26, at most 7 steps showing at once) and chapter predicates, progress file, event log, signal hub |
| `windows/Clicky.Windows.Tests/GuideDictateAndMeetingsTests.cs` | ~190 | Chapters 2 and 3: done signals and hints, and every target found in a real notepad and meeting panel on STA (a wording change there fails here) |
| `windows/Clicky.Windows.Tests/GuideSetupChaptersTests.cs` | ~520 | Talk extras, Keys and Choose your AI steps (choice states, routing writes, which setup steps show, presets), every key row found in the real Settings window (the answering API row scrolled into view), the watcher against fake CLIs (pre-flight once per start, a ready main skips setup, per-CLI polls for the main and a picked backup, give-up hint, late results dropped), the hub's CLI report, the card buttons |
| `windows/Clicky.Windows.Tests/GuideCardPlacementTests.cs` / `GuideCardWindowTests.cs` / `GuidePresenterTests.cs` | ~115 / ~210 / ~305 | Placement and spring math; the real card on STA (buttons, looks, motion, live regions); target finding, presenter and app guide on monitors far off any real screen |

### Windows Build & Run

```bash
cd windows
dotnet build                                   # debug build
dotnet test                                    # unit tests
dotnet test Clicky.Windows.Tests -p:CollectCoverage=true -- xUnit.ParallelizeTestCollections=false   # coverage gate: fails below 100% line + branch
dotnet run --project Clicky.Windows            # run (tray icon appears)
pwsh -File publish.ps1 -Smoke                 # → publish/<sha>/ (framework-dependent, the daily app) + releases/Clicky-Windows-<sha>.zip + .sha256; -Smoke launches a copy and checks models load and natives come from the folder
pwsh -File publish.ps1 -Giveaway              # self-contained folder + zip for a PC without .NET
pwsh -File publish.ps1 -Installer             # also releases/Clicky-Setup-<sha>.exe (+ .sha256), a per-user installer
```

`pwsh -File windows/publish.ps1 -Installer` also builds a per-user Windows installer, `releases\Clicky-Setup-<sha>.exe` (+ `.sha256`), from `windows/installer/Clicky.iss` (Inno Setup 6; ISCC is found on PATH or in the per-user/Program Files Inno Setup 6 folders; install it with `winget install -e --id JRSoftware.InnoSetup --scope user`). It installs the framework-dependent publish folder into `%LOCALAPPDATA%\Programs\Clicky` without admin rights, with a Start Menu shortcut, an optional desktop icon and an Apps & features entry (fixed AppId, version = commit sha), and warns, offering the official download page, when the .NET 10 Desktop Runtime (x64) is missing. It installs no Python or voice engine (Kokoro downloads itself at first run; Woof Juno is set up from inside the app). Restart Manager asks a running Clicky to close (never forced), and uninstall removes only installed files, leaving `%APPDATA%\Clicky` and `%LOCALAPPDATA%\Clicky` alone. `Clicky.ico` is drawn from the tray icon by `windows/installer/make-icon.ps1`. Inno Setup 6.5+ asks commercial users to buy a licence.

`windows/nuget.config` pins restore to nuget.org, so builds don't depend on the user-level NuGet config.

**Coverage requirement: 100% line and branch on the `Clicky` assembly.** The gate (coverlet.msbuild, set in `Clicky.Windows.Tests.csproj`) fails the coverage run below 100% and writes `Clicky.Windows.Tests/TestResults/coverage.cobertura.xml`; generated code under `obj/` isn't counted. New and changed code ships with tests that cover every line and branch. The coverage run is serial because the timing-based tests (walkthrough settle, history peek, CLI timeouts) flake under parallel, instrumented load, and coverlet reports nothing when a test fails. Baseline when the gate started (2026-11-24): 72.2% line, 69.1% branch, 814 tests; reached 100% the same day (1,478 tests). Code that only calls the real system (global hooks, clipboard, native model runtimes, the WPF composition root) carries `[ExcludeFromCodeCoverage(Justification = ...)]` on the smallest member, with its logic behind a tested seam; a lambda inside such a member needs the attribute too, or coverlet still counts its branches. Security issues and bugs found while writing the tests: `reports/Security issues found during the coverage pass.md`.

### C# Conventions

The naming and clarity rules above apply unchanged: long descriptive names, no single-character variables, and arguments named the same as the variables passed in.
- Use WPF for UI. Drop to Win32 (P/Invoke) only for things WPF can't do (click-through overlays, low-level keyboard hooks, `WS_EX_NOACTIVATE`), and comment why
- UI state changes happen on the WPF dispatcher thread; use async/await for I/O and child processes
- Fully qualify `System.Windows.Forms` / `System.Drawing` types (their implicit usings are removed) to avoid clashes with WPF types
- Keep logic that doesn't need a window (parsing, coordinate mapping, config, routing) in plain classes with tests in `Clicky.Windows.Tests`

## Git Workflow

- Branch naming: `feature/description` or `fix/description`
- Commit messages: imperative mood, concise, explain the "why" not the "what"
- Do not force-push to main

## Self-Update Instructions

<!-- AI agents: follow these instructions to keep this file accurate. -->

When you make changes to this project that affect the information in this file, update this file to reflect those changes. Specifically:

1. **New files**: Add new source files to the "Key Files" table with their purpose and approximate line count
2. **Deleted files**: Remove entries for files that no longer exist
3. **Architecture changes**: Update the architecture section if you introduce new patterns, frameworks, or significant structural changes
4. **Build changes**: Update build commands if the build process changes
5. **New conventions**: If the user establishes a new coding convention during a session, add it to the appropriate conventions section
6. **Line count drift**: If a file's line count changes significantly (>50 lines), update the approximate count in the Key Files table

Do NOT update this file for minor edits, bug fixes, or changes that don't affect the documented architecture or conventions.
