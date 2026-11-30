# Sign a copy of Titanium's local draft. Trust and installation are separate steps.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DraftPackage,
    [Parameter(Mandatory)][string]$SignTool,
    [ValidateSet('Full','Lite')][string]$Edition = 'Full',
    [ValidateSet('Copilot','Universal')][string]$Keyboard = 'Copilot'
)

$ErrorActionPreference = 'Stop'
$draft = Get-Item -LiteralPath $DraftPackage
$tool = (Resolve-Path -LiteralPath $SignTool).ProviderPath
$toolSignature = Get-AuthenticodeSignature -LiteralPath $tool
if ($toolSignature.Status -ne 'Valid' -or
    $toolSignature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Microsoft Corporation') {
    throw 'Select SignTool.exe from the Microsoft Windows SDK.'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($draft.FullName)
try {
    $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
    try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
} finally { $archive.Dispose() }
$identity = $manifest.Package.Identity
$search = $manifest.Package.Applications.Application | Where-Object Executable -CEQ 'Titanium.Search.exe'
$provider = $search.Extensions.Extension | Where-Object Category -CEQ 'windows.appExtension'
$workspace = $manifest.Package.Applications.Application | Where-Object { $_.Executable -ceq 'Titanium.exe' }
if ($identity.Name -cne 'Foldwell.LocalDraft' -or $identity.Publisher -cne 'CN=Foldwell Local Draft' -or
    !$search -or !$workspace -or [bool]$provider -ne ($Keyboard -eq 'Copilot') -or
    ($provider -and $provider.AppExtension.Name -cne 'com.microsoft.windows.copilotkeyprovider')) {
    throw 'The draft identity or activation manifest does not match the selected Mercury preset.'
}
$name = 'Titanium local Copilot package signing'
$cert = Get-ChildItem Cert:\CurrentUser\My |
    Where-Object { $_.Subject -eq $identity.Publisher -and $_.FriendlyName -eq $name -and
        $_.HasPrivateKey -and $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date) -and
        $_.EnhancedKeyUsageList.ObjectId -contains '1.3.6.1.5.5.7.3.3' } |
    Sort-Object NotAfter -Descending | Select-Object -First 1
if (!$cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject $identity.Publisher -FriendlyName $name `
        -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
        -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(2) `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3','2.5.29.19={critical}{text}ca=0')
}
$base = Join-Path $draft.DirectoryName "Mercury-$Edition-$Keyboard-Setup"
$package = "$base.msix"
if ($draft.FullName -ieq $package) { throw 'Select the unsigned draft as the input.' }
$stage = "$base-$([Guid]::NewGuid().ToString('N')).msix"
try {
    Copy-Item -LiteralPath $draft.FullName -Destination $stage
    & $tool sign /fd SHA256 /sha1 $cert.Thumbprint /s My $stage
    if ($LASTEXITCODE -ne 0) { throw "SignTool exited with $LASTEXITCODE." }
    $signature = Get-AuthenticodeSignature -LiteralPath $stage
    if ($signature.SignerCertificate.Thumbprint -ne $cert.Thumbprint) { throw 'Unexpected package signer.' }
    Move-Item -LiteralPath $stage -Destination $package -Force
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage }
}
$publicCertificate = Join-Path $draft.DirectoryName 'Mercury-Local-Signing.cer'
$null = Export-Certificate -Cert $cert -FilePath $publicCertificate -Type CERT -Force
[pscustomobject]@{ Package=$package; PublicCertificate=$publicCertificate; Thumbprint=$cert.Thumbprint; Version=$identity.Version }
