# Clicky for Windows

An AI companion that lives next to your cursor. Hold a key, ask about what's on your screen, and Clicky answers out loud,
flies its cursor to the right button, draws on your screen, and walks you through a task one click at a time.

> **Credit.** Clicky was created by **Farza** ([@farzaa](https://github.com/farzaa)), who open-sourced the original
> macOS app under the MIT license: **[github.com/farzaa/clicky](https://github.com/farzaa/clicky)**. This repository
> started from his code. The Windows app in `windows/` is a port and extension of it; the Mac app in `leanring-buddy/` and
> the Cloudflare Worker in `worker/` are his original work. Thank you, Farza.
>
> This is an independent community project. It is not affiliated with or endorsed by Farza or his team, and it is not
> **[HeyClicky](https://www.heyclicky.com/)**, their official app for Mac and Windows.

## What's in this repo

| Folder | What it is | Status |
|---|---|---|
| [`windows/`](windows/) | **Clicky for Windows**: a WPF / .NET 10 tray app | Actively developed here |
| [`leanring-buddy/`](leanring-buddy/) | **Clicky for Mac**: Farza's original Swift menu-bar app (the folder name's typo is his, and it stays) | As Farza published it |
| [`worker/`](worker/) | A Cloudflare Worker that holds API keys for the Mac app | From Farza's repo |

The `main` branch carries both apps. The `mac` branch is Farza's repository exactly as it was when this project started.

## What Clicky for Windows does

- **Talk about your screen.** Hold `Ctrl + Alt`, ask a question, let go. Clicky looks at every monitor, answers in a
  natural voice, and points at what it's talking about.
- **Draw while it explains.** Rings, boxes, underlines, highlighter marks, arrows, freehand traces, labels, info cards
  and even small 3D figures, drawn in time with the words being spoken.
- **Guided walkthroughs.** Ask "how do I export this as a PDF?" and Clicky gives you one step at a time. It rings the
  exact button to click, notices when you click it (or scroll, or a page opens), looks at the new screen, and gives you the
  next step, until the task is done.
- **Point at things while you ask.** Move the mouse over something while you talk ("what's this?") and Clicky knows
  exactly what you meant.
- **Knows where you are.** The app in front, its window title and the page you're reading in Chrome or Edge go with each
  question.
- **Remembers you.** Ask it to remember something and it keeps that in a plain text file you can read and edit.
- **Does small jobs.** Copies text for you, shows results on a card you can keep, opens Windows Settings pages, searches
  the web, and can run a longer task as a background job in its own folder, always after you say yes.
- **Runs your speech locally.** Speech-to-text and text-to-speech run on your PC. The thinking is done by Claude Code or
  Codex, using your existing login (no API keys in Clicky).

**[Read the full Windows guide](docs/windows-guide.md)**: setup, every feature, settings, privacy, troubleshooting and how
it works inside.

## Quick start (Windows)

You need Windows 10 (version 2004 or later) or Windows 11 on x64, a microphone, the
[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build, and one AI backend: the
[Claude Code](https://docs.anthropic.com/en/docs/claude-code) CLI (recommended) or the Codex CLI, installed and logged in.

```powershell
git clone https://github.com/ahmadifzal21/clicky-windows.git
cd clicky-windows\windows
dotnet build Clicky.Windows.sln -c Release
.\Clicky.Windows\bin\Release\net10.0-windows10.0.22000.0\Clicky.exe
```

Clicky appears in the system tray. The first start downloads the speech models (about 0.5 to 1 GB, progress shows in the
panel). Then hold **Ctrl + Alt**, ask "what am I looking at?", and let go.

To make a portable build you can copy to another PC:

```powershell
pwsh -File windows\publish.ps1 -Giveaway
# -> windows\publish\<commit>-selfcontained\ (copy the whole folder) and releases\Clicky-Windows-<commit>-selfcontained.zip
```

### Voice settings

Clicky's settings live in `%APPDATA%\Clicky\clicky.config.json`.

`modelsFolder` (top level) is where the voice and routing models live (about 6 GB). Empty means
`%LOCALAPPDATA%\Clicky\models`. To keep them on another drive, quit Clicky, move the folder's contents, set for example
`"modelsFolder": "D:\\ClickyData\\models"`, and start Clicky again. If the models aren't in the new folder, Clicky downloads
them again.

Under `voice`:

- `kokoroVoice`: the voice. `af_heart` and the other voices bundled with Clicky use Kokoro v1.0. `af_sol`, `af_maple`
  and `bf_vale` use Kokoro v1.1-zh, which downloads once (339 MB) into `%LOCALAPPDATA%\Clicky\models\kokoro-v1.1-zh`.
  Switching between a v1.0 and a v1.1 voice takes effect after restarting Clicky.
- `kokoroFirstChunk`: `line` (the default) speaks a reply's first line in one piece, so no word is said like the end of
  a sentence. To go back, add `"kokoroFirstChunk": "words"` under `voice` in `clicky.config.json`.
- `kokoroSpeed`: speaking rate, 0.8 to 1.2 (default 1.0).
- `waitingPhraseDelaySeconds`: seconds after you let go of the key before a slow answer gets "One moment." (default 2;
  0 turns it off).

### Dictation notepad

Press **ctrl+alt+space** (or ask Clicky to "take a note") and a notepad opens and listens. Your words appear as you speak,
"um"s and stutters are removed at once, and a small local model corrects each phrase after you pause. Press the shortcut
again and the note is typed into the app in front. Esc (or the notepad's X) cancels. Everything runs on your PC, and the note
stays out of Windows clipboard history.

Under `dictation` in `clicky.config.json`:

- `shortcut`: default `ctrl+alt+space`. It needs a key besides the modifiers; `""` turns it off.
- `polish`: `true` (the default) corrects phrases with the local model; `false` keeps the rule cleanup only.
- `polishModel`: the model for corrections, downloaded the first time Clicky starts with it. To compare models on your
  PC, run the bench (`$env:CLICKY_DICTATION_BENCH=1; dotnet test --filter DictationPolishBench` in `windows`).
  - `qwen2.5-1.5b-gguf` (the default): 1.1 GB, through LLamaSharp and Vulkan, about 1.3 s a phrase. It was the most
    accurate in Clicky's bench (20 of 24 phrases right).
  - `qwen2.5-0.5b`: about 820 MB, through Foundry Local on the CPU, about 0.3 s a phrase. It's less accurate
    (17 of 24), so choose it for a slow PC.
  - Other GGUF names: `qwen2.5-0.5b-gguf`, `gemma-3-1b`, `gemma-3-4b`, `gemma-3-12b`, `gemma-3n-e2b`, `gemma-3n-e4b` and `quill-0.8b`.
  - Any Foundry Local chat model's alias also works.
- To see dictated text in Clicky's log (each phrase before and after correction), set the top-level `logText` to `true`;
  `dictation.logText` is no longer read.

Two limits: Windows doesn't let Clicky type into apps running as administrator, so the note is left on the clipboard
instead. When Clicky restores your clipboard after typing, it only puts back text; an image you had copied is not
restored.

## Clicky for Mac

The Mac app is Farza's original and is unchanged here. Setup (Xcode, the Cloudflare Worker and its API keys) is in
**[docs/mac.md](docs/mac.md)**. For the latest Mac version, see [Farza's repository](https://github.com/farzaa/clicky) or
the official [HeyClicky for Mac](https://www.heyclicky.com/for-mac).

## Documentation

- [docs/windows-guide.md](docs/windows-guide.md): the complete guide to Clicky for Windows.
- [docs/mac.md](docs/mac.md): building and running the original Mac app.
- [windows/archive/PORTING-PLAN.md](windows/archive/PORTING-PLAN.md): how each Mac part maps to its Windows counterpart.
- [AGENTS.md](AGENTS.md): architecture notes for coding agents (Claude Code, Codex) working on this repo.

## Credits

Clicky's voices come from [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) by hexgrad (Apache-2.0), including
`af_sol` from [Kokoro-82M-v1.1-zh](https://huggingface.co/hexgrad/Kokoro-82M-v1.1-zh) via
[onnx-community](https://huggingface.co/onnx-community/Kokoro-82M-v1.1-zh-ONNX). [CREDITS.md](CREDITS.md) lists every
model, voice, dataset and library Clicky uses, with its license.

## License

MIT, the same as the original. See [LICENSE](LICENSE): the copyright notice for Farza's original work stays with the code
it came with.

Issues and pull requests are welcome.
