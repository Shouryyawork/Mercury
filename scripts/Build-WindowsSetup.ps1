[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][ValidatePattern('^v[0-9]+(\.[0-9]+){2,3}(-[a-z0-9.]+)?$')][string]$PayloadTag,
    [Parameter(Mandatory)][ValidatePattern('^v[0-9]+(\.[0-9]+){2,3}(-[a-z0-9.]+)?$')][string]$SetupTag,
    [Parameter(Mandatory)][string]$WindowsMetadata,
    [Parameter(Mandatory)][string]$SignTool,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$output = New-Item -ItemType Directory -Path $OutputDirectory
$packages = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$winmd = (Resolve-Path -LiteralPath $WindowsMetadata).ProviderPath
$signerTool = (Resolve-Path -LiteralPath $SignTool).ProviderPath
$toolSignature = Get-AuthenticodeSignature -LiteralPath $signerTool
if ($toolSignature.Status -ne 'Valid' -or $toolSignature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Microsoft Corporation') {
    throw 'Select SignTool.exe from the Microsoft Windows SDK.'
}
$publicFile = Join-Path $packages 'Mercury-Local-Signing.cer'
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($publicFile)
if ($certificate.HasPrivateKey -or $certificate.Subject -cne 'CN=Foldwell Local Draft') { throw 'Expected the public Mercury release certificate.' }
$privateSigner = Get-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)"
if (!$privateSigner.HasPrivateKey) { throw 'The matching signer must be available in the current user signing store.' }
$sha = (Get-FileHash -LiteralPath $publicFile -Algorithm SHA256).Hash
$payloadTagUrl = "https://github.com/Shouryyawork/Mercury/releases/download/$PayloadTag"

Add-Type -AssemblyName System.IO.Compression.FileSystem
$variants = foreach ($name in 'Full-Copilot', 'Full-Universal', 'Lite-Copilot', 'Lite-Universal') {
    $file = Join-Path $packages "Mercury-$name-Setup.msix"
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw "Windows did not verify the expected signer for $name. Use the trusted release signing machine."
    }
    $parts = $name.Split('-')
    $check = & "$PSScriptRoot/Test-MercuryPackage.ps1" -Package $file -Edition $parts[0] -Keyboard $parts[1]
    [pscustomobject]@{ Name = $name; Version = [version]$check.Version; Sha256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash }
}
if (@($variants.Version | Select-Object -Unique).Count -ne 4) { throw 'Each variant must have a distinct package revision.' }
$highest = ($variants.Version | Sort-Object -Descending | Select-Object -First 1).ToString()
$base64 = [Convert]::ToBase64String($certificate.RawData)
$entries = ($variants | ForEach-Object { "        new ReleaseVariant(`"$($_.Name)`", `"$($_.Version)`", `"$($_.Sha256)`")," }) -join "`n"
$framework = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
$launcher = Join-Path $output.FullName 'Mercury-Setup.exe'
$generated = Join-Path $output.FullName 'ReleasePayload.cs'
try {
    @"
using System;
[assembly: System.Reflection.AssemblyFileVersion("$highest")]
internal static class ReleasePayload
{
    internal const string Certificate = "$base64";
    internal const string CertificateSha256 = "$sha";
    internal const string PackageBaseUrl = "$payloadTagUrl";
    internal static readonly Version HighestVersion = new Version("$highest");
    internal static readonly ReleaseVariant[] Variants = {
$entries
    };
}
"@ | Set-Content -LiteralPath $generated -Encoding UTF8

    rtk proxy (Join-Path $framework 'csc.exe') /nologo /warnaserror /optimize+ /platform:x64 /target:exe "/out:$launcher" `
        /reference:System.Security.dll /reference:System.Xml.Linq.dll /reference:System.IO.Compression.dll `
        /reference:System.IO.Compression.FileSystem.dll "/reference:$framework\System.Runtime.WindowsRuntime.dll" `
        "/reference:$framework\System.Runtime.dll" "/reference:$framework\System.Runtime.InteropServices.WindowsRuntime.dll" "/reference:$winmd" `
        (Join-Path $PSScriptRoot 'WindowsSetup\Program.cs') (Join-Path $PSScriptRoot 'WindowsSetup\PackageVerification.cs') $generated
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $launcher)) { throw 'Mercury Setup failed to compile.' }
} finally { Remove-Item -LiteralPath $generated -ErrorAction SilentlyContinue }

rtk proxy $signerTool sign /fd SHA256 /sha1 $certificate.Thumbprint /s My /tr http://timestamp.digicert.com /td SHA256 $launcher
if ($LASTEXITCODE -ne 0) { throw 'SignTool failed to sign and timestamp Mercury Setup.' }
$launcherSignature = Get-AuthenticodeSignature -LiteralPath $launcher
if ($launcherSignature.Status -ne 'Valid' -or $launcherSignature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint -or
    !$launcherSignature.TimeStamperCertificate) {
    throw 'Mercury Setup was not signed and timestamped with the expected certificate.'
}

foreach ($variant in $variants) {
    Copy-Item -LiteralPath (Join-Path $packages "Mercury-$($variant.Name)-Setup.msix") -Destination $output.FullName
}
Copy-Item -LiteralPath $publicFile -Destination $output.FullName
Copy-Item -LiteralPath "$PSScriptRoot/WindowsSetup/Read-me.txt" -Destination $output.FullName
Compress-Archive -LiteralPath $launcher, (Join-Path $output.FullName 'Read-me.txt') -DestinationPath (Join-Path $output.FullName 'Mercury-Setup.zip')
Remove-Item -LiteralPath (Join-Path $output.FullName 'Read-me.txt')
$launcherHash = (Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash
$template = Get-Content -LiteralPath "$PSScriptRoot/WindowsSetup/Invoke-VerifiedSetup.ps1.in" -Raw
$template.Replace('@SETUP_TAG@', $SetupTag).Replace('@SETUP_SHA256@', $launcherHash) |
    Set-Content -LiteralPath (Join-Path $output.FullName 'Install-MercuryRelease.ps1') -Encoding Ascii
Get-ChildItem -LiteralPath $output.FullName -File | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash, $_.Name
} | Set-Content -LiteralPath (Join-Path $output.FullName 'SHA256SUMS.txt') -Encoding Ascii
