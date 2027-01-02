# Third-Party Runtime Binaries & Voice Models (`vendor/` & `%LOCALAPPDATA%\AntigravityDesktopPilot\models\`)

Large third-party binaries and ML voice models are excluded from Git and fetched on demand with strict SHA-256 verification via `.\scripts\setup.ps1`, the Setup Wizard, or `ModelDownloadService`.

Downloaded STT & TTS models are stored persistently under `%LOCALAPPDATA%\AntigravityDesktopPilot\models\` (`stt\` and `tts\`) so app updates and reinstalls never wipe them.

## Desktop Engine

| Artifact | Local Path | Upstream Source | Pinned SHA-256 |
| :--- | :--- | :--- | :--- |
| **NexusWindows v3.20.14 Archive** | *(temp download)* | `https://github.com/pironjulien/NexusWindows/releases/download/v3.20.14/NexusWindows-win-x64.zip` | `5421504148241cce791ec0c7bbc5ab7607dfd39d94ac7f23ede1642b87950aaf` |
| **NexusWindows Executable** | `vendor/nexus-windows/NexusWindows.exe` | Extracted from above (`v3.20.14`) | `9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715` |

## Whisper STT Models (MIT · `ggerganov/whisper.cpp`)

| Tier (`-VoiceTier`) | File (`models/stt/`) | Size | Upstream Source | Pinned SHA-256 |
| :--- | :--- | :--- | :--- | :--- |
| **`turbo` (Recommended Default)** | `ggml-large-v3-turbo-q5_0.bin` | ~547 MB | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin` | `394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2` |
| **`large` (Max Accuracy)** | `ggml-large-v3-q5_0.bin` | ~1.01 GB | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-q5_0.bin` | `d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1` |
| **`medium` (Balanced)** | `ggml-medium-q5_0.bin` | ~514 MB | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium-q5_0.bin` | `19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f` |
| **`lite` (Lightweight)** | `ggml-small-q5_1.bin` | ~181 MB | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin` | `ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb` |

## Piper Offline TTS Runtime & Voices (`rhasspy/piper` & `rhasspy/piper-voices`, MIT / CC-BY)

| Artifact / Voice ID | File (`models/tts/piper/...`) | Pinned SHA-256 |
| :--- | :--- | :--- |
| **Piper Windows x64 Runtime (`2023.11.14-2`)** | `runtime/piper_windows_amd64.zip` (~22.5 MB, on-demand) | `f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea` |
| `ar_JO-kareem-medium` | `voices/ar_JO-kareem-medium.onnx` | `4b8adef5312e5fce20abb2b10a2426f423b83a662e1dbb32aa12127a4af38bca` |
| `ar_JO-kareem-medium` | `voices/ar_JO-kareem-medium.onnx.json` | `09f4f2134f392f7bd006708252bead7e0b836c51d368df0133dbd0f8efce3f22` |
| `en_US-lessac-medium` | `voices/en_US-lessac-medium.onnx` | `5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f` |
| `en_US-lessac-medium` | `voices/en_US-lessac-medium.onnx.json` | `efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0` |
| `en_US-amy-medium` | `voices/en_US-amy-medium.onnx` | `cf9ccdec59f05adee47173f6fb4d89e8b0c5f30c178748d2572fe4efd1d2724c` |
| `en_US-amy-medium` | `voices/en_US-amy-medium.onnx.json` | `27490c2197e3e7b566b051fc0b1dae21200e72b44c209731419effdbbe0789e5` |
| `en_US-ryan-medium` | `voices/en_US-ryan-medium.onnx` | `33b53106e049f68a51f014e4fa10bf5a04e0f7d6668692dc05228cc4554c1d71` |
| `en_US-ryan-medium` | `voices/en_US-ryan-medium.onnx.json` | `d29061675e660113d51f81650e922134d94cab750271f9ce2bcb05121f925a60` |
| `en_GB-alan-medium` | `voices/en_GB-alan-medium.onnx` | `149984ff0aedb53d9d5a0051f5ce5d0532bca5237d7a8f16ec624d4d98904dd1` |
| `en_GB-alan-medium` | `voices/en_GB-alan-medium.onnx.json` | `7031e69a78c5341023de991664157704abc5c2e1e8068cdf0e91c7338fcfe685` |

## Pre-Download Voice Previews & Licenses

- **Piper Voice Previews:** Streamed directly into RAM from official `rhasspy/piper-voices` HuggingFace `samples/speaker_0.mp3` endpoints (MIT / CC-BY voice licenses).
- **Kokoro-82M (`hexgrad/Kokoro-82M`, Apache-2.0, English Only):** Runs offline via on-demand `sherpa-onnx` (`kokoro-int8-en-v0_19`, ~103 MB single download unlocking all English speakers); pre-download previews fall back to an optional SHA-256 verified `voice-previews-v1.zip` release asset extracted strictly in RAM.
- **Edge Neural & Windows Built-in:** Synthesize previews live in RAM (0 MB download; zero disk audio files).

## Setup

Run from the repository root:

```powershell
# Recommended default (NexusWindows + Whisper large-v3-turbo-q5_0 + build + test)
.\scripts\setup.ps1

# Choose a specific STT tier: lite (~181 MB), medium (~514 MB), turbo (~547 MB), large (~1.01 GB), or none
.\scripts\setup.ps1 -VoiceTier lite
.\scripts\setup.ps1 -VoiceTier large

# Skip local voice model download
.\scripts\setup.ps1 -SkipVoice
```

`NexusEngineHost` re-verifies `vendor/nexus-windows/NexusWindows.exe` against the pinned SHA-256 at every application startup and refuses to launch on mismatch. `ModelDownloadService` enforces SHA-256 verification on every downloaded model before moving it from `.download` into place.
