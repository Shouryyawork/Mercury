# Mercury

**Your second brain, one keystroke away.**

[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

Mercury is a local Windows workspace for Markdown notes, projects and recordings. Mercury Search finds apps, files, Windows settings and items from Windows Clipboard History. Search and Desktop launch separately, and Search stays resident for keyboard activation.

## Screenshots

![Mercury Desktop showing a synthetic field guide note beside the workspace library](docs/screenshots/mercury-desktop-release.jpg)

![Mercury knowledge graph connecting synthetic field guide notes and projects](docs/screenshots/mercury-graph.png)

Screenshots use a synthetic workspace.

## Editions and keyboard presets

| Download asset | Edition | Default activation |
| --- | --- | --- |
| `Mercury-Full-Copilot-Setup.msix` | Full · GPU AI | Copilot key, with Ctrl+Alt+Space available |
| `Mercury-Full-Universal-Setup.msix` | Full · GPU AI | Ctrl+Alt+Space |
| `Mercury-Lite-Copilot-Setup.msix` | Lite · No AI | Copilot key, with Ctrl+Alt+Space available |
| `Mercury-Lite-Universal-Setup.msix` | Lite · No AI | Ctrl+Alt+Space |

Check [Mercury Releases](https://github.com/Shouryyawork/Mercury/releases) for published downloads. The four filenames above identify the edition builds. The stable asset URLs use the GitHub path `Shouryyawork/Mercury/releases/latest/download/<filename>` once these assets are attached to a published latest release.

Both editions include Search, notes, projects, the existing link graph, recording, WAV playback and editing of saved transcripts. Lite omits Ask Mercury, model downloads, inference runtimes, transcription and semantic processing. Full includes those capabilities and the existing local knowledge, document and screen tools. See the [Search guide](MERCURY-SEARCH.md) and [Full edition AI guide](MERCURY-CORE.md).

## Requirements and installation

- Windows 11 x64, build 22000 or later. Lite uses standard Windows graphics and has no dedicated GPU, CUDA or model requirements.
- Full needs a supported GPU and a local-only Ollama instance with the Qwen model for Ask Mercury. Existing Parakeet and Granite workers run on demand. Optional models and document-processing runtimes have their own downloads.
- The MSIX includes the .NET Desktop Runtime. The Windows Visual C++ framework is required. The PowerShell installer fetches Microsoft's signed x64 framework when it is missing. Direct MSIX installation uses the framework already installed on the PC.
- For a local draft, use the public signing certificate supplied with the package and verify its fingerprint against the release notes. Follow your device's certificate trust policy. Windows verifies package trust during installation.

Save and close Mercury Desktop. Run **Exit Mercury Search** from Search before upgrading. Double-click a signed MSIX for a first install or upgrade on a PC with the required framework. In PowerShell, from the source directory, run the matching command with the signed packages beside the shell's current directory or supply their full paths.

```powershell
.\scripts\Install-Mercury.ps1 -Package .\Mercury-Full-Copilot-Setup.msix
.\scripts\Install-Mercury.ps1 -Package .\Mercury-Full-Universal-Setup.msix
.\scripts\Install-Mercury.ps1 -Package .\Mercury-Lite-Copilot-Setup.msix
.\scripts\Install-Mercury.ps1 -Package .\Mercury-Lite-Universal-Setup.msix
```

Run one command. The installer also accepts `-ExpectedSha256`. To switch to a variant with a lower MSIX revision, use the PowerShell installer. Release revisions 13–16 share the existing package family and app IDs and represent the four rows in order. Use a higher base revision for the next release. Workspace data, Full settings and downloaded models stay under their existing user-local paths. Use **Settings → Apps → Installed apps** for removal.

Launch **Mercury Search** or **Mercury Desktop** from Start. In a Copilot build, select Mercury Search as the key provider in Windows Settings on compatible hardware. In both presets, open **Mercury Search settings** to change the global shortcut. Use **Esc** to dismiss Search and **F1**, **F2** or **F3** to select Applications, Files or Clipboard.

## Performance

The local comparison uses the same Windows 11 laptop and synthetic workspace across the baseline and both editions. See the methodology, results and test limits in [TEST_RESULTS.md](TEST_RESULTS.md).

## Build and package

Install PowerShell 7, RTK, the .NET 10 SDK compatible with `global.json`, stable Rust with MSVC, and the Windows SDK with FXC, MakeAppx and SignTool. Run from the source root.

```powershell
$sdkBin = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\fxc.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
    Select-Object -First 1 -ExpandProperty DirectoryName
& (Join-Path $sdkBin 'fxc.exe') /nologo /T ps_3_0 /E main /Fo src/Titanium.Search/Search/GlassLens.ps src/Titanium.Search/Search/GlassLens.hlsl
if ($LASTEXITCODE) { throw 'Search shader compilation failed.' }
rtk dotnet build tests/Foldwell.Checks/Foldwell.Checks.csproj -c Release
rtk bypass dotnet tests/Foldwell.Checks/bin/Release/net10.0-windows10.0.19041.0/Foldwell.Checks.dll
.\scripts\Build-MercuryVariants.ps1 -MakeAppx (Join-Path $sdkBin 'makeappx.exe') -SignTool (Join-Path $sdkBin 'signtool.exe') -OutputDirectory .\artifacts\release
```

Use a fresh output directory. The GitHub Actions matrix builds and inspects all four unsigned packages. A maintainer can sign validated packages with the release signer and attach them to a tagged release. The local signing script signs drafts with the existing local certificate.

## Licensing

Mercury's original source code is available under the [MIT License](LICENSE). Third-party code, dependencies, model weights, fonts and artwork have separate terms or are outside this grant. The existing Windows installer includes Microsoft components with their own redistribution terms. The adapted Mercury Glass shader retains its upstream MIT notice. [Third-party notices](THIRD_PARTY_NOTICES.md)
