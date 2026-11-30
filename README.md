# Mercury

**Your second brain, one keystroke away.**

[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

Mercury is a local Windows workspace for Markdown notes, projects and recordings. Mercury Search finds apps, files, Windows settings and items from Windows Clipboard History. Search and Desktop launch separately, and Search stays resident for keyboard activation.

## Download Mercury for Windows 11 x64

| Signed MSIX | Edition | Default Search shortcut |
| --- | --- | --- |
| [Full Copilot](https://github.com/Shouryyawork/Mercury/releases/latest/download/Mercury-Full-Copilot-Setup.msix) | Full with local AI | Copilot key or Ctrl+Alt+Space |
| [Full Universal](https://github.com/Shouryyawork/Mercury/releases/latest/download/Mercury-Full-Universal-Setup.msix) | Full with local AI | Ctrl+Alt+Space |
| [Lite Copilot](https://github.com/Shouryyawork/Mercury/releases/latest/download/Mercury-Lite-Copilot-Setup.msix) | Lite | Copilot key or Ctrl+Alt+Space |
| [Lite Universal](https://github.com/Shouryyawork/Mercury/releases/latest/download/Mercury-Lite-Universal-Setup.msix) | Lite | Ctrl+Alt+Space |

**Lite Universal** works with integrated graphics and needs no dedicated GPU, Copilot key, CUDA, Ollama or AI models. Both editions include Search, notes, projects, the link graph, recording, WAV playback and editing saved transcripts. Full adds Ask Mercury, offline transcription and other local AI tools. Full's AI features have separate GPU, Ollama and model requirements. [Full AI setup](MERCURY-CORE.md) · [Search guide](MERCURY-SEARCH.md)

### Double-click setup

Download [Mercury Setup ZIP](https://github.com/Shouryyawork/Mercury/releases/latest/download/Mercury-Setup.zip), extract all files, then double-click **Install-Mercury.cmd** and choose a variant. Setup downloads the selected MSIX and fetches Microsoft's signed x64 Visual C++ Desktop framework when needed. The MSIX already includes the .NET Desktop Runtime. Downloads are public and require no GitHub account.

### PowerShell setup

Run one line in PowerShell. All four commands use the latest release.

```powershell
powershell.exe -NoProfile -Command "& ([scriptblock]::Create((Invoke-RestMethod 'https://github.com/Shouryyawork/Mercury/releases/latest/download/Install-MercuryRelease.ps1'))) -Variant Full-Copilot"
powershell.exe -NoProfile -Command "& ([scriptblock]::Create((Invoke-RestMethod 'https://github.com/Shouryyawork/Mercury/releases/latest/download/Install-MercuryRelease.ps1'))) -Variant Full-Universal"
powershell.exe -NoProfile -Command "& ([scriptblock]::Create((Invoke-RestMethod 'https://github.com/Shouryyawork/Mercury/releases/latest/download/Install-MercuryRelease.ps1'))) -Variant Lite-Copilot"
powershell.exe -NoProfile -Command "& ([scriptblock]::Create((Invoke-RestMethod 'https://github.com/Shouryyawork/Mercury/releases/latest/download/Install-MercuryRelease.ps1'))) -Variant Lite-Universal"
```

### Publisher trust and upgrades

Mercury 3.1.0.13 uses a self-signed publisher certificate. Setup checks the SHA-256 of the MSIX and certificate. On first install, it asks whether to add the public certificate to **Local Computer → Trusted People**. Windows then prompts for administrator approval. The MSIX is verified and installed for the signed-in user. [Public certificate](https://github.com/Shouryyawork/Mercury/releases/latest/download/Mercury-Local-Signing.cer) · [Checksums](https://github.com/Shouryyawork/Mercury/releases/latest/download/SHA256SUMS.txt)

Save your notes and Search replies and finish any recording before continuing an upgrade. After you confirm, Setup asks Mercury Desktop to close through its normal save flow and stops resident Search after Desktop exits. If Desktop stays open, Setup cancels the upgrade. Variants share a Windows package identity, so installing or switching variants keeps the existing workspace and settings. Use Setup for variant switches, including switches to a lower MSIX revision.

You can also double-click an MSIX directly when the publisher certificate is already trusted and the Visual C++ framework is installed. Close Mercury before a direct MSIX upgrade. [Microsoft Visual C++ Desktop framework](https://aka.ms/Microsoft.VCLibs.x64.14.00.Desktop.appx)

Launch **Mercury Search** or **Mercury Desktop** from Start. In a Copilot build, select Mercury Search as the key provider in Windows Settings on compatible hardware. In both presets, open **Mercury Search settings** to change the global shortcut. Use **Esc** to dismiss Search and **F1**, **F2** or **F3** to select Applications, Files or Clipboard.

## Screenshots

![Mercury Desktop showing a synthetic field guide note beside the workspace library](docs/screenshots/mercury-desktop-release.jpg)

![Mercury knowledge graph connecting synthetic field guide notes and projects](docs/screenshots/mercury-graph.png)

Screenshots use a synthetic workspace.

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

Use a fresh output directory. The GitHub Actions matrix builds and inspects unsigned packages. For a release, validate the signed local MSIX files and update the tagged download URL, package hashes, and highest MSIX version in `scripts/Install-MercuryRelease.ps1`. Update the pinned certificate SHA-256 when rotating the signer. Bundle that script with `scripts/Install-Mercury.cmd` as `Mercury-Setup.zip` and regenerate `SHA256SUMS.txt`. Keep the published asset names stable, set the new release as Latest and use a base package revision above the previous release's highest revision. Publish only the public `.cer` for signing trust. The certificate used for 3.1.0.13 expires on November 24, 2028.

## Licensing

Mercury's original source code is available under the [MIT License](LICENSE). Third-party code, dependencies, model weights, fonts and artwork have separate terms or are outside this grant. The existing Windows installer includes Microsoft components with their own redistribution terms. The adapted Mercury Glass shader retains its upstream MIT notice. [Third-party notices](THIRD_PARTY_NOTICES.md)
