# Windows release guide

The four retail MSIX variants share the package identity `Foldwell.LocalDraft` and publisher `CN=Foldwell Local Draft`. Windows distinguishes them by version. Keep the edition-to-version mapping in release notes. A new app build must start at a revision above the highest released package revision. Setup permits a downgrade when switching variants within the same release and refuses to replace a newer release. The setup-only v3.1.0.17 release uses the existing byte-for-byte v3.1.0.13 downloads, with Windows package revisions 13–16.

## Build and verify setup

Run the packaging commands from the [README](../README.md) to produce all four signed x64 MSIX files and the matching public certificate. For a setup-only update, use the verified assets from the release that first published those exact MSIX bytes. Run this in PowerShell 7 on the maintainer's signing machine, using a fresh output directory and the SDK path from the README.

```powershell
$sdkVersion = Split-Path (Split-Path $sdkBin -Parent) -Leaf
$metadata = Join-Path "${env:ProgramFiles(x86)}\Windows Kits\10" "UnionMetadata\$sdkVersion\Windows.winmd"
.\scripts\Build-WindowsSetup.ps1 -PackageDirectory .\artifacts\release -PayloadTag v3.1.0.13 -SetupTag v3.1.0.17 -WindowsMetadata $metadata -SignTool (Join-Path $sdkBin 'signtool.exe') -OutputDirectory .\artifacts\release-setup
```

`PayloadTag` selects the GitHub release where the setup executable downloads the MSIX payloads. `SetupTag` selects the release where the compatibility PowerShell launcher downloads the executable. Keep a referenced payload release available. The build reads each package version, confirms the variant's contents and signer, and pins the four SHA-256 hashes and the public certificate in the executable. It signs and timestamps the setup executable using the matching certificate already available in the maintainer's signing store. Publish the `.cer` and generated artifacts. Keep the signing key in the signing store or a signing service.

Stage the assets as a draft and test the exact proposed installer on a fresh Windows 11 x64 PC or VM. Test absent and enrolled certificate states, rejected consent, UAC, dependency acquisition, upgrades and a lower-revision variant switch with synthetic workspace data. Use an Explorer extraction from a downloaded ZIP as well as the PowerShell command. Compare OS policy state before and after. Record the code and deployment activity ID if Windows blocks installation. Promote the draft only after successful installation and variant switching. Check the tagged and `latest/download` URLs without authentication, then run the public PowerShell command against the published binary.

## Publicly trusted distribution

| Option | Cost | Mercury requirements |
| --- | --- | --- |
| Microsoft Store MSIX | Free registration and Microsoft signing through the current onboarding flow | Register and verify a Partner Center account, reserve the product, and submit for certification. This is the preferred route for a first-time installer without certificate enrollment. [Registration](https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/partner-center-developer-account?pivots=store-installer-msix) · [Signing](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options) |
| SignPath Foundation | Free for accepted open-source projects | Apply with a reproducible, reviewable build and check redistribution eligibility of bundled components, especially Full. Approval and publisher identity are managed by the foundation. [Foundation terms](https://signpath.org/terms.html) |
| Certum Open Source Code Signing in the Cloud | Listed from €49 | Check eligibility, stock, term and identity requirements with Certum. The product page showed out of stock when checked. [Certum](https://shop.certum.eu/open-source-code-signing-on-simplysign.html?___store=certum_en) |
| Azure Artifact Signing Public Trust | US$9.99/month for up to 5,000 Basic signatures | Public Trust requires an eligible location. Individual enrollment is limited to the US and Canada. India is absent from the supported organization locations. [Pricing](https://azure.microsoft.com/en-in/products/artifact-signing) · [Eligibility](https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart) |

The Store package builder already takes the identity name, publisher and publisher display name assigned by Partner Center. Start with Lite Universal. A Store-assigned identity can change the Windows package family, so test migration of both package-scoped state and the existing workspace before calling the Store build a replacement. Confirm the Copilot extension registration with the Store for those presets and review redistribution terms before submitting Full. [Prepare a Microsoft Store developer account](https://learn.microsoft.com/en-us/windows/apps/publish/prepare-developer-account)
