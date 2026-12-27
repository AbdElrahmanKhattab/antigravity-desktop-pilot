# Third-Party Runtime Binaries (`vendor/`)

Large or third-party binaries are excluded from Git and fetched locally with strict SHA-256 verification via `.\scripts\setup.ps1`.

| Artifact | Local Path | Upstream Source | Pinned SHA-256 |
| :--- | :--- | :--- | :--- |
| **NexusWindows v3.20.14 Archive** | *(temp download)* | `https://github.com/pironjulien/NexusWindows/releases/download/v3.20.14/NexusWindows-win-x64.zip` | `5421504148241cce791ec0c7bbc5ab7607dfd39d94ac7f23ede1642b87950aaf` |
| **NexusWindows Executable** | `vendor/nexus-windows/NexusWindows.exe` | Extracted from above (`v3.20.14`) | `9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715` |
| **Whisper Small Q5_1 Model** *(optional voice)* | `vendor/whisper-models/ggml-small-q5_1.bin` | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin` | `AE85E4A935D7A567BD102FE55AFC16BB595BDB618E11B2FC7591BC08120411BB` |

## Setup

Run from the repository root:

```powershell
# Full setup (NexusWindows + local Whisper voice model + build + test)
.\scripts\setup.ps1

# Without local voice (~181 MB download skipped)
.\scripts\setup.ps1 -SkipVoice
```

`NexusEngineHost` also re-verifies `vendor/nexus-windows/NexusWindows.exe` against the pinned SHA-256 at every application startup and refuses to launch on mismatch.
