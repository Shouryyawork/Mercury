# Mercury

### Your second brain, one keystroke away.

Mercury brings intelligent search and personal knowledge together in a native Windows experience.

Find applications, files and settings instantly. Organize your thoughts, record ideas, build knowledge relationships and ask local AI questions about your own information.

Your knowledge stays on your device, with local AI and offline transcription.

## Screenshots

![Mercury Desktop showing a synthetic field guide note beside the workspace library](docs/screenshots/mercury-desktop.png)

![Mercury knowledge graph connecting synthetic field guide notes and projects](docs/screenshots/mercury-graph.png)

Screenshots use a synthetic workspace.

## Core capabilities

| Capability | What you can do |
| --- | --- |
| **Mercury Search** | Launch applications and find files and Windows settings. Search learns from successful selections on your device. Clipboard history is opt-in. |
| **Ask Mercury** | Ask Qwen about your notes and projects, with streaming Fast and Thinking modes. |
| **Mercury Memory** | Index notes, projects and transcripts for retrieval in Ask Mercury. Continue saved conversations alongside your workspace. |
| **Mercury Desktop** | Organize Markdown notes, projects and recordings in an integrated workspace with a split library and editor on wide windows. |
| **Offline transcription** | Record ideas and transcribe saved speech locally with Parakeet after downloading the model. |
| **Knowledge graph** | Browse relationships between linked notes, projects and recordings. |
| **Freeform canvas** | Arrange content spatially on a note canvas. |
| **Screen intelligence** | Include screen context in an Ask Mercury reply on demand. |
| **Liquid Glass** | Use a native Windows interface with glass surfaces in Mercury Search. |
| **Local-first architecture** | Keep workspaces on your device and run core features without a cloud subscription. |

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

Mercury’s project files are published without a project-wide open-source license. Third-party code and dependencies retain their respective terms. [Third-party notices](THIRD_PARTY_NOTICES.md)
