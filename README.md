# Pointling

An AI companion that lives next to your cursor. Hold a key, ask about what's on your screen, and Pointling answers out loud,
flies its cursor to the right button, draws on your screen, and walks you through a task one click at a time.

Pointling is an unofficial Windows port of [Clicky](https://github.com/farzaa/clicky), the open-source macOS app created by
Farza. It is not made by, affiliated with or endorsed by Farza, Humansongs, Inc. or HeyClicky.

[![Download Pointling for Windows](docs/download-for-windows.svg)](https://github.com/ahmadifzal21/pointling-releases/releases/latest/download/PointlingApp-win-Setup.exe)
&nbsp; [All versions and what's new](https://github.com/ahmadifzal21/pointling/releases)

## Install in three steps

1. Download the installer with the button above.
2. Run it. Windows may show "Windows protected your PC" because the installer isn't signed yet: click **More info**,
   then **Run anyway**. No admin rights, .NET or WSL needed.
3. Pointling appears in the tray (the **^** by the clock), and a short tour sets it up.

You need:

- Windows 10 (version 2004 or later) or Windows 11, 64-bit
- a microphone
- about 1.2 GB downloaded at first start (the speech models)
- an existing Claude or ChatGPT plan, or an API key

> **Credit.** Clicky was created by **Farza** ([@farzaa](https://github.com/farzaa)), who open-sourced the macOS app under
> the MIT license: **[github.com/farzaa/clicky](https://github.com/farzaa/clicky)**. This project started from his code
> and ports it to Windows (in [`windows/`](windows/), a WPF / .NET 10 tray app). Thank you, Farza.
>
> Earlier builds of this port were published under the name "Clicky". The data folders on your PC keep that name
> (`%APPDATA%\Clicky`, `%LOCALAPPDATA%\Clicky`), so settings, history and models carry over.

## What Pointling does

- **Talk about your screen.** Hold `Ctrl + Alt`, ask a question, let go. Pointling looks at every monitor, answers in a
  natural voice, and points at what it's talking about.
- **Draw while it explains.** Rings, boxes, underlines, highlighter marks, arrows, freehand traces, labels, info cards
  and even small 3D figures, drawn in time with the words being spoken.
- **Guided walkthroughs.** Ask "how do I export this as a PDF?" and Pointling gives you one step at a time. It rings the
  exact button to click, notices when you click it (or scroll, or a page opens), looks at the new screen, and gives you the
  next step, until the task is done.
- **Point at things while you ask.** Move the mouse over something while you talk ("what's this?") and Pointling knows
  exactly what you meant.
- **Knows where you are.** The app in front, its window title and the page you're reading in Chrome or Edge go with each
  question.
- **Remembers you.** Ask it to remember something and it keeps that in a plain text file you can read and edit.
- **Does small jobs.** Copies text for you, shows results on a card you can keep, opens Windows Settings pages, searches
  the web, and can run a longer task as a background job in its own folder, always after you say yes.
- **Runs on your PC.** Hearing you, its voice, dictation and meeting transcripts all run on your PC. The thinking is done
  by the AI you choose: Claude Code or Codex with your existing login, an API key, or a model on your own PC.


## Runs on your PC, with paid services only if you want them

Out of the box, every part of Pointling except the AI that answers runs **on your PC**: free, with no account, and with
no internet needed after the first download. That covers hearing you, Pointling's voice, dictation and its clean-up, and
meeting transcripts. Each part that has a cloud alternative lets you switch to it in Settings, with your own key, if
you prefer it.

| Part | On your PC (default, free) | Optional paid service (your own key) |
|---|---|---|
| Hearing your questions | Nemotron (backup: Whisper base.en) | none |
| Pointling's voice | Woof Juno or Kokoro (last resort: the Windows voice) | none |
| Dictation: hearing you | Nemotron | a transcription API (Settings > Dictation) |
| Dictation: clean-up | Qwen 2.5 1.5B ("Lighter": Qwen 2.5 0.5B) | none |
| Meeting transcripts | Whisper base.en, with Silero VAD and CAM++ | ElevenLabs, AssemblyAI, Deepgram, or an OpenAI- or Gemini-compatible service |
| Answering your questions | a model served on your own PC through an OpenAI-compatible address (the tour's "Local" preset; it must be able to read images) | Claude Code, Codex, or an API key (OpenAI, Anthropic, OpenRouter) |

To run Pointling with **nothing leaving your PC**, pick the Local preset for the answering AI and keep every other part
on its default.

### How much memory it uses

Measured on the author's laptop with a test build of 1.2.0:

| What Pointling is doing | Memory |
|---|---|
| Waiting, with the Kokoro voice | about 1.3 GB |
| Waiting, with the Woof Juno voice (Kokoro is freed) | about 1.05 GB, plus about 0.26 GB for Woof's own helper process |
| Dictating | about 1.1 GB more while the clean-up model is loaded; freed 2 minutes after your last dictation |
| In a meeting | the meeting models load at the start and are freed when it ends (not yet measured on their own) |

A paid service doesn't replace Pointling's own models: in a meeting the local model still loads, so nothing is lost if
the service drops. Before 1.2.0, Pointling held about 2.6 GB all the time, because the clean-up model stayed loaded.

**[Read the full Windows guide](docs/windows-guide.md)**: setup, every feature, settings, privacy, troubleshooting and how
it works inside.

## Voice settings

Pointling's settings live in `%APPDATA%\Clicky\clicky.config.json`.

`modelsFolder` (top level) is where the voice and routing models live (about 6 GB). Empty means
`%LOCALAPPDATA%\Clicky\models`. To keep them on another drive, quit Pointling, move the folder's contents, set for example
`"modelsFolder": "D:\\ClickyData\\models"`, and start Pointling again. If the models aren't in the new folder, Pointling downloads
them again.

Under `voice`:

- `voiceEngine`: `kokoro` or `woof-juno`, picked in the first-run tour or Settings > Voice. Woof Juno is the most
  natural voice but free for personal, non-commercial use only, so picking it accepts Underdog's licence
  (`woofLicenseAccepted`); Kokoro is for any use, including work, and speaks until you choose. Only the voice in use is
  loaded: with Woof Juno, Kokoro stays on disk as the backup and loads only if Woof isn't ready or fails.
- `kokoroVoice`: Kokoro's voice. `af_heart` and the other voices bundled with Pointling use Kokoro v1.0. `af_sol`, `af_maple`
  and `bf_vale` use Kokoro v1.1-zh, which downloads once (339 MB) into `%LOCALAPPDATA%\Clicky\models\kokoro-v1.1-zh`.
  Switching between a v1.0 and a v1.1 voice takes effect after restarting Pointling.
- `kokoroFirstChunk`: `line` (the default) speaks a reply's first line in one piece, so no word is said like the end of
  a sentence. To go back, add `"kokoroFirstChunk": "words"` under `voice` in `clicky.config.json`.
- `kokoroSpeed`: speaking rate, 0.8 to 1.2 (default 1.0).
- `waitingPhraseDelaySeconds`: seconds after you let go of the key before a slow answer gets "One moment." (default 2;
  0 turns it off).

## Dictation notepad

Press **ctrl+alt+space** (or ask Pointling to "take a note") and a notepad opens and listens. Your words appear as you speak,
"um"s and stutters are removed at once, and a small local model corrects each phrase after you pause. Press the shortcut
again and the note is typed into the app in front. Esc (or the notepad's X) cancels. Everything runs on your PC, and the note
stays out of Windows clipboard history.

Under `dictation` in `clicky.config.json`:

- `shortcut`: default `ctrl+alt+space`. It needs a key besides the modifiers; `""` turns it off.
- `polish`: `true` (the default) corrects phrases with the local model; `false` keeps the rule cleanup only.
- `polishModel`: the model for corrections (Settings > Dictation > **Polish model**). It downloads at your first dictation,
  loads when the notepad opens, and is unloaded after 2 minutes without dictation; until it is ready, phrases get the rule
  cleanup only. To compare models on your PC, run the bench (`$env:CLICKY_DICTATION_BENCH=1; dotnet test --filter DictationPolishBench` in `windows`).
  - `qwen2.5-1.5b-gguf`, **Best quality**, the default: 1.1 GB, through LLamaSharp and Vulkan on the graphics card,
    about 0.9 s a phrase (20 of 24 phrases right, 17 exactly, in Pointling's bench).
  - `qwen2.5-0.5b`, **Lighter**, for a PC without a usable graphics card: about 820 MB, through Foundry Local on the CPU,
    about 1.1 s a phrase (17 of 24, 6 exactly; it often answers the phrase instead of correcting it, and those answers
    are thrown away).
  - Any Foundry Local chat model's alias also works. The Gemma, Quill and `qwen2.5-0.5b-gguf` models are gone; a settings
    file that names one gets the default.
- `speechModel`: `nemotron` (the default, on your PC) or `api`. Have an API key? Dictation can use your API's transcription
  instead (Settings > Dictation): the note's audio goes to that service and your words appear when you stop.
- To see dictated text in Pointling's log (each phrase before and after correction), set the top-level `logText` to `true`;
  `dictation.logText` is no longer read.

Two limits: Windows doesn't let Pointling type into apps running as administrator, so the note is left on the clipboard
instead. When Pointling restores your clipboard after typing, it only puts back text; an image you had copied is not
restored.

## On a Mac

This repository holds only the Windows port. For the Mac app, see Farza's
[Clicky repository](https://github.com/farzaa/clicky).

## The models Pointling uses

Pointling's answers come from the AI you choose (Claude, Codex, an API key, or a model on your own PC). Everything
below runs **on your PC**: your voice becoming text, Pointling's voice, dictation clean-up, and meeting notes. Each job
has one main model and, where it matters, one backup. Every number was measured on this project's own tests.

### Speech to text (push-to-talk questions)

| | Model | Measured | Downloads | In memory |
|---|---|---|---|---|
| Main | **Nemotron Speech Streaming 0.6B** (NVIDIA, via Foundry Local) | 8.8% word errors on the owner's voice, 284 ms; text ready ~150 ms after you let go, because it transcribes while you talk | first start (~700 MB) | from start-up until you quit |
| Backup | **Whisper base.en** (OpenAI) | 0.36 s for a 3 s clip | first start (~140 MB) | only while Nemotron is downloading or after Nemotron fails; unloaded once Nemotron is ready |

Whisper small.en was also tested: 11% word errors and 722 ms, slower and less accurate than Nemotron, so it isn't
offered here.

### Pointling's voice (text to speech)

Backup order: **Woof Juno → Kokoro → Windows built-in voice.** Only the voice you selected is loaded; the backup is on
disk, ready to load if needed.

| | Voice | Measured (word errors: normal / hard lines) | First sound | Downloads |
|---|---|---|---|---|
| Main, if you accept its licence in the tour | **Woof Juno** (Underdog) | 2.4% / 3.7% | 1.2 s | after you choose it (41 MB, plus Python if your PC has none) |
| Main otherwise, and Woof's backup | **Kokoro** (hexgrad) v1.0, or v1.1 for the voices af_sol, af_maple, bf_vale | 2.7% / 7.1% (v1.1) | 0.72 s | first start (~320 MB); v1.1 when you pick one of its voices (339 MB) |
| Last resort | **Windows built-in voice** | not measured; robotic | instant | built into Windows |

Woof Juno is free for **personal, non-commercial use only** (Underdog Non-Commercial License 1.0). Choose Kokoro if you
use Pointling for work.

### Meetings

Backup order: **the cloud service you chose (optional) → the local model.** The local model is loaded for every meeting,
so if a service has no key, fails or drops, nothing is lost. Everything below is released when the meeting ends.

| Model | Job | Measured | Downloads |
|---|---|---|---|
| **Whisper base.en** | writes the transcript | 10.1% word errors on a panel with human captions, ~0.5 s per piece (better and faster than Whisper small.en at 10.7% and Parakeet at 16.0%, which were removed) | first start (~140 MB) |
| **Silero VAD v6** | hears where people stop talking | – | first meeting (2 MB) |
| **CAM++** (3D-Speaker) | tells speakers apart | – | first meeting (30 MB) |

Optional cloud services, with your own key; nothing is downloaded. Measured on people talking over each other:

| Service | Words caught | Words given to the right speaker |
|---|---|---|
| ElevenLabs | 73% | 91% |
| AssemblyAI | 64% | 88% (91% on a Teams call) |
| Deepgram | 71% | 61% |
| OpenAI-compatible, Gemini-compatible | not measured | not measured |

### Dictation (Ctrl + Alt + Space)

**Hearing you:** Nemotron, the same model as push-to-talk (0.0% word errors on the dictation test, ready 132–165 ms
after you stop). **Have an API key?** Dictation can use your API's transcription instead (Settings → Dictation). That
option hasn't been measured.

**Cleaning up the text:** after each pause, a small model fixes misheard words, punctuation and capitals. If it isn't
ready, the phrase still gets the simple clean-up ("um"s and stutters removed).

| Choice | Model | Measured (24 test phrases) | Time per phrase |
|---|---|---|---|
| **Best quality** (default; needs a graphics card) | Qwen 2.5 1.5B on the GPU (LLamaSharp, 1.1 GB) | 20/24 right, 17 exactly | 0.94 s |
| **Lighter** (PC without a graphics card) | Qwen 2.5 0.5B on the CPU (Foundry Local, ~820 MB) | 17/24 right, 6 exactly (often answers instead of correcting; those answers are thrown away) | 1.12 s |
| Simple clean-up only | no model | 16/24 right | instant |

The clean-up model downloads on your first dictation, loads when you open the dictation notepad, and unloads after 2
minutes without dictation (it takes about 4 s to load again).

Removed after testing: Gemma 3 (1B, 4B, 12B), Gemma 3n (E2B, E4B), Quill 0.8B and a second Qwen 0.5B build. None
beat the two kept models on quality or speed.

### Choosing between the two AIs

| Model | Job | Downloads |
|---|---|---|
| **all-MiniLM-L6-v2** (23 MB) | decides whether a question goes to your fast AI or your thorough AI | on your first question |

### What a new PC downloads

At first start: Nemotron (~700 MB), Kokoro v1.0 (~320 MB) and Whisper base.en (~140 MB), about **1.2 GB**. The rest
downloads only when you first use the feature that needs it, or, for Woof Juno, when you choose it in the tour.

## Build it yourself

You need Windows 10 (version 2004 or later) or Windows 11 on x64, a microphone, the
[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build, and one AI backend: the
[Claude Code](https://docs.anthropic.com/en/docs/claude-code) CLI (recommended) or the Codex CLI, installed and logged in.

```powershell
git clone https://github.com/ahmadifzal21/pointling.git
cd pointling\windows
dotnet build Clicky.Windows.sln -c Release
.\Clicky.Windows\bin\Release\net10.0-windows10.0.22000.0\Pointling.exe
```

Pointling appears in the system tray. The first start downloads the speech models (about 1.2 GB, progress shows in the
panel); the dictation clean-up model downloads at your first dictation. Then hold **Ctrl + Alt**, ask "what am I looking at?", and let go.

To make a portable build you can copy to another PC:

```powershell
pwsh -File windows\publish.ps1 -Giveaway
# -> windows\publish\<commit>-selfcontained\ (copy the whole folder) and releases\Pointling-Windows-<commit>-selfcontained.zip
```

This one also needs Visual Studio 2022 or later (or its Build Tools) with the "MSVC C++ x64/x86 build tools" and "C++
redistributable" components: the build copies Microsoft's C++ runtime from there.

## Documentation

- [docs/windows-guide.md](docs/windows-guide.md): the complete guide to Pointling.
- [windows/archive/PORTING-PLAN.md](windows/archive/PORTING-PLAN.md): how each part of Farza's Mac app maps to its Windows
  counterpart.
- [AGENTS.md](AGENTS.md): architecture notes for coding agents (Claude Code, Codex) working on this repo.

## Credits

Pointling's voices come from [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) by hexgrad (Apache-2.0), including
`af_sol` from [Kokoro-82M-v1.1-zh](https://huggingface.co/hexgrad/Kokoro-82M-v1.1-zh) via
[onnx-community](https://huggingface.co/onnx-community/Kokoro-82M-v1.1-zh-ONNX). [CREDITS.md](CREDITS.md) lists every
model, voice, dataset and library Pointling uses, with its license.

## License

Pointling's code is open source under the [MIT License](LICENSE); models it downloads have their own licenses listed
in [CREDITS.md](CREDITS.md), a few of which (Woof Juno) restrict how you may use them.

- [LICENSE](LICENSE) carries Farza's copyright notice too, for the parts that come from his Clicky.
- Libraries keep their own licenses as well ([CREDITS.md](CREDITS.md), [LICENSE-APACHE](LICENSE-APACHE)).
- Version 1.1.0 was released under PolyForm Noncommercial 1.0.0; from 1.1.1 Pointling is MIT.

[NOTICE](NOTICE) holds the credit. Every build carries these files next to `Pointling.exe`.

Issues and pull requests are welcome.
