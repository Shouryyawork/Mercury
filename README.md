# Mercury

**Your second brain, one keystroke away.**

[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

Mercury combines intelligent Windows search with a local-first second brain. Find apps, files and settings with Mercury Search, then use the same workspace to organize notes and projects, transcribe recordings, and ask Qwen about your knowledge.

## Mercury Search

Use **F1** to search applications and Windows settings or **F2** to find files. Open **Ask Mercury** from Search to switch between Qwen Fast and Qwen Thinking and ask about your workspace. See the [Mercury Search guide](MERCURY-SEARCH.md).

## Mercury Desktop

![Mercury Desktop showing field guide notes in a synthetic workspace](docs/screenshots/mercury-desktop-release.jpg)

![Mercury knowledge graph linking synthetic field guide notes and projects](docs/screenshots/mercury-graph.png)

The screenshots use synthetic workspace data.

## What you can do

| Feature | What you can do |
| --- | --- |
| **Mercury Search** | Launch applications and find files and Windows settings. Ranking adapts to successful selections on your device. Clipboard history is opt-in. |
| **Ask Mercury** | Use Qwen Fast for quick answers or Qwen Thinking for questions that benefit from more reasoning. Both modes run locally through Ollama. |
| **Mercury Memory** | Retrieve relevant notes, projects and transcripts in Ask Mercury. Continue saved conversations alongside your workspace. |
| **Offline transcription** | Record ideas and transcribe saved English speech locally with Parakeet after the initial model download. |
| **Notes and projects** | Organize Markdown notes, projects and recordings. Wider windows show the library and editor side by side. |
| **Mercury Canvas** | Arrange note content spatially on a canvas. |
| **Knowledge graph** | Explore links between notes, projects and recordings. |
| **Mercury Glass** | See a live backdrop through the glass surfaces in Mercury Search. |

## Architecture

Mercury Search and Mercury Desktop launch separately. Search handles everyday Windows queries independently of AI. Both apps connect to Mercury Core on demand through a current-user Windows named pipe. Core sends local inference requests to Ollama over loopback. Mercury stores notes as Markdown and keeps workspace data, search ranking signals and conversation history on the device. A separate local worker handles offline transcription.

Use **F1** for Applications, **F2** for Files and **F3** for Clipboard within Mercury Search. On compatible Windows devices, the Copilot key can open Search after you select Mercury Search as the provider in Windows Settings. [Mercury Search guide](MERCURY-SEARCH.md) · [Mercury Core guide](MERCURY-CORE.md)

## Installation

The [v3.1.0.12 release](https://github.com/Shouryyawork/Mercury/releases/tag/v3.1.0.12) provides a sideloadable installer for **Windows 11 x64** and its matching public signing certificate. The release notes include the SHA-256 checksum, signer fingerprint, certificate trust steps and Microsoft Visual C++ framework dependency.

## Local AI and offline transcription

- **Ask Mercury** requires [Ollama for Windows](https://docs.ollama.com/windows) in local-only mode and the `qwen3.5:4b` model. The optional `qwen3-embedding:0.6b` model adds semantic retrieval.
- **Offline transcription** uses Parakeet Unified English 0.6B. In Mercury Core, install the model once, then choose **Transcribe offline** on a recording.
- **Structured document extraction** is optional and uses Docling.rs with its own local models.

Initial model downloads require internet access. [Setup and model requirements](MERCURY-CORE.md)

## Build from source

Install Windows x64, the .NET 10 SDK compatible with `global.json`, and stable Rust with the MSVC build tools. Install the Windows SDK with FXC for the Search shader and with MakeAppx and SignTool for MSIX packaging. Use PowerShell from the source root.

```powershell
$sdkBin = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\fxc.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
    Select-Object -First 1 -ExpandProperty DirectoryName
& (Join-Path $sdkBin 'fxc.exe') /nologo /T ps_3_0 /E main /Fo src/Titanium.Search/Search/GlassLens.ps src/Titanium.Search/Search/GlassLens.hlsl
if ($LASTEXITCODE -ne 0) { throw 'Search shader compilation failed.' }
dotnet build src/Foldwell/Foldwell.csproj -c Release
dotnet run --project tests/Foldwell.Checks/Foldwell.Checks.csproj -c Release
```

For a local MSIX draft, install [RTK](https://github.com/rtk-ai/rtk) and pass the SDK tools' full paths. Use a fresh output directory for each build.

```powershell
$makeAppx = Join-Path $sdkBin 'makeappx.exe'
$signTool = Join-Path $sdkBin 'signtool.exe'
.\scripts\Build-StoreMsix.ps1 -MakeAppx $makeAppx -Draft -PackageRevision 12 -OutputDirectory .\artifacts\release
.\scripts\Sign-LocalCopilotPackage.ps1 -SignTool $signTool -DraftPackage .\artifacts\release\Mercury-3.1.0.12-private-store-draft.msix
```

The packaging script uses a local code-signing certificate. Review the certificate requirements before installing a locally signed build.

## Licensing

Mercury's original source code is available under the [MIT License](LICENSE). Third-party code, dependencies, model weights, fonts and artwork have separate terms or are outside this grant. The existing Windows installer includes Microsoft components with their own redistribution terms. The adapted Mercury Glass shader retains its upstream MIT notice. [Third-party notices](THIRD_PARTY_NOTICES.md)
