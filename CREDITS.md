# Credits

Pointling runs these models and libraries on your PC. Thank you to everyone who made them and released them
under open licenses.

## Voices (text to speech)

| What | From | License | Used for |
|---|---|---|---|
| **Kokoro-82M v1.0** by [hexgrad](https://huggingface.co/hexgrad) | [hexgrad/Kokoro-82M](https://huggingface.co/hexgrad/Kokoro-82M) (ONNX file from [Lyrcaxis/KokoroSharpBinaries](https://github.com/Lyrcaxis/KokoroSharpBinaries), MIT) | Apache-2.0 | `af_heart` and the other bundled voices |
| **Kokoro-82M v1.1-zh** by [hexgrad](https://huggingface.co/hexgrad) | [hexgrad/Kokoro-82M-v1.1-zh](https://huggingface.co/hexgrad/Kokoro-82M-v1.1-zh) | Apache-2.0 | `af_sol`, `af_maple`, `bf_vale` |
| Kokoro v1.1-zh ONNX export and voice files, by [onnx-community](https://huggingface.co/onnx-community) | [onnx-community/Kokoro-82M-v1.1-zh-ONNX](https://huggingface.co/onnx-community/Kokoro-82M-v1.1-zh-ONNX) | Apache-2.0 | the v1.1 model Pointling downloads |

Kokoro is built on [StyleTTS 2](https://github.com/yl4579/StyleTTS2) by [@yl4579](https://huggingface.co/yl4579). The
v1.1-zh Chinese data was granted by [LongMaoData](https://www.longmaosoft.com/).

Kokoro's model card credits this Creative Commons audio in its v1.0 training data:

- [Koniwa](https://github.com/koniwa/koniwa) `tnc`, under [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/deed.ja)
- [SIWIS](https://datashare.ed.ac.uk/handle/10283/2353), under [CC BY 4.0](https://datashare.ed.ac.uk/bitstream/handle/10283/2353/license_text)

### Woof Juno (optional voice)

**Voice by Underdog Woof.** If you pick "Woof Juno" under Settings > Voice, Pointling downloads
[Underdog Woof](https://huggingface.co/LoyalAI/Underdog-Woof) (Copyright 2026 Conway) and runs it with its own text
normalizer. It is under the **Underdog Non-Commercial License 1.0**, not an open-source licence: free for personal and
non-commercial use with credit, while any use by or for a company, or that earns money, needs a commercial licence from
Underdog (license@conway.tech) that you arrange yourself. Pointling asks you to accept those terms before it sets Woof up,
and never downloads it otherwise. Woof's NOTICE credits:

- [Mimi](https://huggingface.co/kyutai/mimi) by Kyutai, CC BY 4.0 (Woof's audio decoder is adapted from it)
- [LibriTTS-R](https://www.openslr.org/141/) by Yuma Koizumi et al., CC BY 4.0 (training data)
- [Emilia-YODAS](https://huggingface.co/datasets/amphion/Emilia-Dataset) by the Amphion team, CC BY 4.0 (training data)

Woof needs Python and [numpy](https://numpy.org/) (BSD-3-Clause). Pointling makes a private Python environment for it and,
only if your PC has no Python, installs [Python](https://www.python.org/) 3.14 (PSF License) for your user.

## Speech recognition and routing

| What | From | License | Used for |
|---|---|---|---|
| Nemotron Speech Streaming 0.6B by NVIDIA, through Foundry Local | [nvidia/nemotron-speech-streaming-en-0.6b](https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b) | [NVIDIA Open Model License](https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-open-model-license/) | live transcription |
| Whisper (OpenAI), GGML files by [ggerganov](https://huggingface.co/ggerganov) | [ggerganov/whisper.cpp](https://huggingface.co/ggerganov/whisper.cpp) | MIT | transcription fallback |
| Parakeet TDT 0.6B v3 by NVIDIA, converted to ONNX and quantized to int8 by [istupakov](https://huggingface.co/istupakov) | [nvidia/parakeet-tdt-0.6b-v3](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3), ONNX from [istupakov/parakeet-tdt-0.6b-v3-onnx](https://huggingface.co/istupakov/parakeet-tdt-0.6b-v3-onnx) | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) | dictation (`"speechModel": "parakeet"`) |
| Qwen2.5-0.5B-Instruct by the [Qwen team](https://huggingface.co/Qwen), through Foundry Local | [Qwen/Qwen2.5-0.5B-Instruct](https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct) | Apache-2.0 | correcting dictated phrases (`"polishModel": "qwen2.5-0.5b"`) |
| Qwen2.5-1.5B-Instruct GGUF by the [Qwen team](https://huggingface.co/Qwen) | [Qwen/Qwen2.5-1.5B-Instruct-GGUF](https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF) | Apache-2.0 | correcting dictated phrases (default) |
| Gemma 3 and Gemma 3n by Google, GGUF by [Unsloth](https://huggingface.co/unsloth) | [unsloth](https://huggingface.co/unsloth) `gemma-3-*-it-GGUF`, `gemma-3n-*-it-GGUF` | [Gemma Terms of Use](https://ai.google.dev/gemma/terms) | correcting dictated phrases (`"polishModel": "gemma-3-4b"` and the like) |
| Quill 0.8B by [Quobi](https://huggingface.co/Quobi), a fine-tune of Qwen3.5-0.8B | [Quobi/Quill](https://huggingface.co/Quobi/Quill) | Apache-2.0 | correcting dictated phrases (`"polishModel": "quill-0.8b"`) |
| all-MiniLM-L6-v2 by [sentence-transformers](https://huggingface.co/sentence-transformers), ONNX by [Xenova](https://huggingface.co/Xenova) | [Xenova/all-MiniLM-L6-v2](https://huggingface.co/Xenova/all-MiniLM-L6-v2) | Apache-2.0 | choosing the fast or the thorough backend |
| Silero VAD v6 by the [Silero Team](https://github.com/snakers4) | [snakers4/silero-vad](https://github.com/snakers4/silero-vad) (`silero_vad.onnx` at tag v6.3) | MIT | hearing where people stop speaking in meeting mode |

Licensed by NVIDIA Corporation under the NVIDIA Open Model License.

## Libraries

| Library | License |
|---|---|
| [KokoroSharp](https://github.com/Lyrcaxis/KokoroSharp) | MIT |
| [MisakiSharp](https://www.nuget.org/packages/MisakiSharp), a port of [hexgrad/misaki](https://github.com/hexgrad/misaki) | Apache-2.0 |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | MIT |
| [Whisper.net](https://github.com/sandrohanea/whisper.net) | MIT |
| [NAudio](https://github.com/naudio/NAudio) | MIT |
| [LLamaSharp](https://github.com/SciSharp/LLamaSharp), with [llama.cpp](https://github.com/ggml-org/llama.cpp) | MIT |
| [Foundry Local](https://github.com/microsoft/Foundry-Local) SDK | MIT |
| [PdfPig](https://github.com/UglyToad/PdfPig) (reads meeting PDFs) | Apache-2.0 |
| [Open XML SDK](https://github.com/dotnet/Open-XML-SDK) (reads meeting DOCX and PPTX files) | MIT |

Pointling downloads the models above from their own repositories on first use; only Kokoro v1.0's voice files ship inside
Pointling's build (from the KokoroSharp package). The Apache License 2.0 that covers them is in [LICENSE-APACHE](LICENSE-APACHE),
and every build carries this file, LICENSE-APACHE and Pointling's own LICENSE next to Pointling.exe.
