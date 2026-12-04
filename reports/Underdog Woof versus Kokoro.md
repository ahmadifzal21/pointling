# Underdog Woof versus Kokoro for Clicky's voice

*3 December 2026. Tested on the dev laptop (Windows 11, CPU only, on battery), against Clicky's current voice: Kokoro v1.1-zh, voice af_sol, the "phrase" first chunk, Clicky's own pauses.*

## The answer

**Keep Kokoro, and teach Clicky to spell numbers and symbols out before Kokoro speaks.** Woof's headline 1.42% error rate is real, but most of its lead comes from its text clean-up step, not from the voice itself. When Kokoro was given the same cleaned-up text, it made *fewer* mistakes than Woof on the 500 hard sentences (0.82% against Juno's 1.01% and Mira's 1.80%) and on Clicky-style lines (0.24% against 0.96%).

Woof also loses on the things Clicky cares about most:

- **It starts talking later.** On Clicky-style lines Kokoro's first sound came in 720 ms (median); Woof Juno took 1,198 ms and Mira 1,583 ms, with Mira's slowest tenth at 8.4 s.
- **It retries itself.** Woof checks each take and re-renders when the speech comes out too slow or stalls. Juno redid 11 of 40 Clicky lines, Mira 22 of 40. That is what makes its first sound unpredictable.
- **Its licence forbids commercial use** without a paid licence, and the licence covers its code (including the text clean-up), not just the weights.
- **It is Python and numpy**, with two voices. Clicky is .NET with ONNX Runtime and has many Kokoro voices.

Where Woof is better:
- **Juno sounds more natural.** A listener-rating model scored it 4.41 out of 5 against Kokoro's 4.03 on Clicky lines, and Juno had no weak line.
- **Expressive lines suit Juno.** Writing lines more expressively ("Oh, found it!") helps Juno slightly and makes Kokoro slightly worse. Neither model takes emotion tags.
- **It loads in a third of a second.** Kokoro takes 2-3 s once, at start-up.
- **It uses about a quarter of the memory:** 240-330 MB against roughly 900 MB.

If Underdog ever offers a commercial licence and a way to start speaking sooner, Juno is worth another look for its sound alone.

The next step for Clicky is a speech normalizer of its own in `KokoroLocalSpeaker.PrepareForSpeech`, written from scratch, covering the categories in the table below. Today that method only drops the commas from dollar amounts.

## Decision, 4 December 2026

**Clicky offers Woof Juno as an opt-in voice, with Woof's own text normalizer, and Kokoro stays the default.** After the listening comparison (Kokoro today, Kokoro with spelling-out, Juno raw and Juno with Clicky's spelling-out, on the same lines), the owner chose to make Juno available to anyone who prefers its sound:

- **Settings > Voice > Voice engine:** Kokoro (default) or Woof Juno.
- **Licence is the user's responsibility.** Picking Juno shows the Underdog Non-Commercial License terms. Accepting records it; declining puts the setting back to Kokoro. Company or paid use needs the user's own licence from Underdog (license@conway.tech). The app shows "Voice by Underdog Woof", as Woof's NOTICE asks.
- **Nothing is installed until Juno is picked.** Only after the licence is accepted does Clicky download Woof (41 MB, pinned revision, SHA-256 checked), look for a Python ≥3.10 on the PC, install Python 3.14 for the user **only if none is found**, and make a private environment with numpy. The Clicky installer itself never checks for or installs Python.
- **Juno reads the raw reply through its own normalizer**, not Clicky's spelling-out, because its own did better on the hard lines (below).
- **Kokoro covers the gaps:** it speaks while Juno is being set up, if setup fails, and for the whole reply if Juno fails before any sound.
- **Clicky's own spelling-out still ships for Kokoro**, so the default voice gets most of Woof's accuracy without the licence.

Word error rates, scored automatically by both speech recognisers on the same 540 lines (these run higher than the judged figures elsewhere in this report, because the recognisers write numbers in their own formats):

| | Clicky-style lines | Hard lines |
|---|---|---|
| Kokoro before spelling-out | 4.10% | 15.53% |
| Kokoro with Clicky's spelling-out | 2.65% | 7.12% |
| Woof Juno with its own normalizer | 2.41% | 3.71% |

The trade-offs above still hold when Juno is picked: about 1.2 s to first sound against Kokoro's 0.7 s, and occasional slower lines when Woof re-renders a take.

## What was tested

| | Kokoro (Clicky today) | Kokoro + spelled-out text | Woof Juno | Woof Mira |
|---|---|---|---|---|
| Model | v1.1-zh fp32 ONNX, af_sol | same | woof_int8.npz, default settings | same |
| Text clean-up | Clicky's `PrepareForSpeech` | Woof's rule-based normalizer, run first (experiment only) | its own normalizer | its own normalizer |
| Runtime | KokoroSharp / ONNX Runtime, as in the app | same | numpy, one thread (10x faster than multi-thread here) | same |

Two sentence sets:

- **Clicky lines**: 40 lines written the way Clicky talks (waiting phrases, pointing, shortcuts, tech words, numbers, long answers, chat), timed over 5 rounds.
- **Hard cases**: all 500 English sentences of Gradium's *TTS Hard Cases* (Oct 2026), the set Woof's 1.42% comes from: 25 each of phone numbers, prices, ranges, dates, versions, file names and so on.

**How mistakes were counted.** Every clip was transcribed by both of Clicky's local recognizers (Parakeet TDT 0.6B and Whisper small.en). Blind judges (the system names hidden behind shuffled letters) then decided what each voice actually said, under fixed rules: formatting is never an error ("415" and "four fifteen" are the same), a slip counts only if both recognizers agree on it, and any reading a person would accept is right. A clip is "wrong" if the listener would get wrong or missing information, and "unnatural" if the information is right but read oddly (a date read with "slash", a phone number as one big number).

## Accuracy

**Word error rate** (wrong words per 100 words, lower is better):

| | Kokoro | Kokoro + spelled-out | Woof Juno | Woof Mira |
|---|---|---|---|---|
| Hard cases (500 sentences) | 5.56% | **0.82%** | 1.01% | 1.80% |
| sentences wrong | 167 | **30** | 35 | 43 |
| sentences read oddly | 71 | 9 | 6 | 8 |
| Clicky lines (40) | 0.72% | **0.24%** | 0.96% | 3.86% |
| lines wrong | 2 | 1 | 3 | 6 |
| Woof's README says (hard cases) | 5.17% | | 1.53% | 1.42% |

The automatic scores (no judge, just the transcripts against the text) tell the same story: on the hard cases Kokoro scored 22.1% / 19.9% (Parakeet / Whisper), spelled-out Kokoro 8.1% / 7.0%, Juno 7.9% / 6.2%, Mira 8.8% / 7.2%. These are much higher than the judged numbers because recognizers write "nine to five" and "9-5" differently.

**Where plain Kokoro goes wrong**, sentences wrong out of 25 per category:

| Category | Kokoro | Kokoro + spelled-out | Juno | Mira |
|---|---|---|---|---|
| Ranges ("9-5", "3-17 November") | 24 | 1 | 1 | 2 |
| Phone numbers | 17 | 1 | 3 | 5 |
| Order numbers | 16 | 2 | 3 | 5 |
| Prices ("$1,249.99", "€1,234.56") | 14 | 0 | 2 | 1 |
| Abbreviations ("Dr.", "Mt.") | 12 | 2 | 2 | 1 |
| Mixed fields | 12 | 0 | 1 | 3 |
| Maths symbols ("<", "×", "1:25,000") | 11 | 4 | 3 | 3 |
| "#" numbers | 10 | 2 | 0 | 0 |
| Short replies | 8 | 1 | 3 | 3 |
| Slashed dates | 8 | 2 | 0 | 0 |
| Temperatures (the minus is dropped) | 8 | 0 | 0 | 0 |
| Units | 7 | 1 | 1 | 2 |
| Letter-number codes | 7 | 4 | 1 | 3 |
| Versions ("535.129.03") | 5 | 5 | 5 | 6 |
| File names and web addresses | 2 | 1 | 7 | 7 |
| Percentages, ordinals, times, dates, quantities | 6 | 4 | 3 | 2 |

Almost every Kokoro failure is a number or symbol it reads literally or skips: "-12°C" loses its minus, "9-5" is read without its "to", "020 7946 0018" loses digits, "€1,234.56" comes out as "1 euro, 234.56". With the text spelled out first, those categories drop to zero or one. What is left for spelled-out Kokoro is small and mixed: a dropped letter in a code ("RMA-5581-C"), a past tense said as present ("fixed" as "fix"), version numbers.

Woof has its own weak spot: **file names and web addresses** (7 of 25 wrong for both voices, against Kokoro's 2), and on Clicky lines it said "npm" as "in", mangled "C:\Users\…" and read "24H2" as "24.2". Mira also skipped the first sentence of "Hmm, I don't see that on your screen…" and cut "Ctrl+R in the browser" short.

Plain Kokoro's two misses on Clicky lines: "$1,249.99" read as "twelve forty-nine" and "Word" dropped from "Word thinks it's a typo". The first is a bug in today's `PrepareForSpeech` (it removes the comma, and Kokoro then misreads the long number); spelled-out text fixes it.

## Speed and size

Clicky lines, median of 5 rounds:

| | Kokoro | Woof Juno | Woof Mira |
|---|---|---|---|
| First sound (median) | **720 ms** | 1,198 ms | 1,583 ms |
| First sound (slowest tenth) | **813 ms** | 1,854 ms | 8,420 ms |
| Whole line made | 1,498 ms | **1,290 ms** | 1,821 ms |
| Speed against real time | 2.4x | **2.6x** | 1.3x |
| Lines re-rendered by its own check | none | 11 of 40 | 22 of 40 |
| Load time (once) | 3.4 s | **0.35 s** | **0.32 s** |
| Peak memory | ~900-980 MB (test host, rough) | **240 MB** | 332 MB |

First sound by kind of line, Kokoro / Juno: waiting phrases 522 / 1,785 ms, chat 571 / 1,108 ms, pointing 679 / 972 ms. Kokoro's lead is biggest on the short lines Clicky says most.

Kokoro is fast to the first sound because Clicky renders only the first short phrase before playing it. Woof has no streaming: it renders a whole sentence piece, checks it, and sometimes renders it again. Woof's README quotes 13.8x real time on one thread of an Apple M5 Max; this laptop on battery managed 2.6x.

**Spelling the text out costs Kokoro little.** Timed back to back under the same load, the spelled-out text made the first sound about 10% later and the whole line about 4% slower, mostly because "minus twelve degrees Celsius" is simply longer to say than "-12°C" (3% more speech overall). The spelling-out step itself is a few string replacements, well under a millisecond.

## How real they sound

**This is where Woof Juno wins.** Each clip was scored by UTMOS22 (the "strong" model that won the VoiceMOS 2022 challenge), which predicts the 1-5 rating listeners would give a clip for naturalness. On the 40 Clicky lines:

| | Kokoro af_sol | Kokoro + spelled-out | Woof Juno | Woof Mira |
|---|---|---|---|---|
| Predicted naturalness (mean, 1-5) | 4.03 | 4.06 | **4.41** | 3.87 |
| Lines scoring 4 or more | 25 of 40 | 29 of 40 | **39 of 40** | 22 of 40 |
| Worst line | 3.21 | 3.21 | **4.00** | 1.86 |

Juno is predicted to sound more natural than Kokoro on almost every line, and it never has a bad one. Mira is uneven: some lines are as good as Juno, others fall apart (it turned "Done!" into something both recognizers heard as "Die!").

**Neither model takes expression tags.** There is no `[laughs]`, `<excited>` or emotion setting in either. The only levers are the words and punctuation themselves (`!`, `?`, `...`, fillers like "Oh," or "Oops,"), plus speed and voice for Kokoro and a sampling temperature for Woof (how much randomness goes into each take).

**Does writing the lines more expressively help?** Twelve Clicky lines were written two ways, plain ("I found it. The setting is under Display.") and expressive ("Oh, found it! The setting's right there, under Display."), and rendered by every voice:

| | Kokoro | Woof Juno | Woof Juno, temperature 0.8 | Woof Mira |
|---|---|---|---|---|
| Naturalness, plain lines | 3.95 | 4.33 | 4.35 | 3.63 |
| Naturalness, expressive lines | **3.79** (down) | **4.40** (up) | 4.36 | **3.02** (down) |
| Pitch movement, plain / expressive (semitones) | 3.5 / 3.7 | 3.2 / 3.2 | 3.1 / 3.2 | 3.7 / 3.9 |
| "!" heard by the recognizers in expressive lines | 2 | 5 | 3 | 17 |

- **Kokoro gets worse with expressive text.** Its pitch moves a little more, but the result scores lower: the fillers and exclamations come out flat and slightly odd. It also reads questions and exclamations flat: "Want me to open the settings for you?" and "Hey there!" were both transcribed with a full stop, where Juno's were heard as a question and an exclamation.
- **Juno takes expressive text well**, a small gain, and it already sounds the most natural on plain text. A higher temperature added nothing.
- **Mira overacts and breaks.** Expressive text made it louder and more varied (17 exclamation marks heard) but much less natural.
- **Which fillers survive:** "Oh", "Oops", "Haha", "Wait, wait" and "Yes!" were said by all voices. "Ugh" became "Uh" for Kokoro and Juno. **"Hmm..." was swallowed by all three**: no recognizer heard it, and Kokoro's came out as a mumble Whisper took for "Them".

**What this means for Clicky:**

- Natural sound is Woof Juno's one real advantage, and it is a noticeable one (about 0.4 on a 5-point scale).
- Expressive wording won't close the gap for Kokoro, and it makes Kokoro slightly worse. Clicky's replies should stay plainly worded, and avoid "Hmm" and "Ugh" in text that Kokoro will speak. Clicky's pre-recorded filler phrases are a better way to sound alive.
- Kokoro has other voices. These tests used af_sol, the one you chose by ear. A short UTMOS run across Kokoro's voices could find one that scores closer to Juno, at no cost in speed or licence.

UTMOS is a model trained on read English speech, scored here on 12-40 short lines, so treat a gap under about 0.2 as noise. The clips are in the HTML report: your ear decides.

## What this test cannot tell you

- **Transcripts can't hear everything.** Some misreadings sound the same either way ("2.15 pm"), and a wrong stress or flat delivery is invisible to word counting. The naturalness scores above are a model's prediction of listener ratings, not real listeners; the clips in the HTML report are there for your ear.
- **It ran on battery** with other work on the PC (coverage gates from the meeting builders). The hard-case timings slowed down over the run (Kokoro measured 1.0x real time there against 2.4x on the Clicky lines), so speed conclusions use the Clicky lines, run back to back. Mira's timings for hard cases h462-h499 overlapped with Clicky being started and are not used.
- **The spelled-out Kokoro run used Woof's normalizer** as a stand-in. Its code is under the same non-commercial licence, so Clicky must write its own; a home-made one will start out weaker on rare cases than one tuned on a dev set.
- **Clicky's filler phrases are pre-rendered**, so for "One moment" and friends first-sound time doesn't matter at all.

## Files

- Clips, transcripts, verdicts and timings: the session scratchpad (`run/`, `expr/`, `samples/`).
- Kokoro bench: `windows/Clicky.Windows.Tests/TtsShootoutBench.cs` (opt-in; does nothing unless its environment variables are set).
- Interactive version with the listening clips: `reports/Underdog Woof versus Kokoro.html`.
