[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256
)

$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Package).Path
if ($ExpectedSha256 -and (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $ExpectedSha256) {
    throw 'The Mercury MSIX does not match the provided SHA-256.'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($path)
try {
    $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
    try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    $identity = $manifest.Package.Identity
    if ($identity.Name -cne 'Foldwell.LocalDraft' -or $identity.Publisher -cne 'CN=Foldwell Local Draft') {
        throw 'Choose a Mercury MSIX that uses the existing Foldwell package identity.'
    }
} finally { $archive.Dispose() }

$current = Get-AppxPackage -Name $identity.Name
$switchParameters = @{}
if ($current -and $current.Version -gt [version]$identity.Version) { $switchParameters.ForceUpdateFromAnyVersion = $true }
$framework = $manifest.Package.Dependencies.PackageDependency | Where-Object Name -EQ 'Microsoft.VCLibs.140.00.UWPDesktop'
$scratch = $null
try {
    if ($framework -and !(Get-AppxPackage -Name $framework.Name | Where-Object {
        $_.Architecture -eq 'X64' -and $_.Version -ge [version]$framework.MinVersion
    })) {
        $scratch = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("MercuryInstall-" + [guid]::NewGuid().ToString('N')))
        $dependency = Join-Path $scratch.FullName 'Microsoft.VCLibs.x64.14.00.Desktop.appx'
        Invoke-WebRequest -UseBasicParsing -Uri 'https://aka.ms/Microsoft.VCLibs.x64.14.00.Desktop.appx' -OutFile $dependency
        $switchParameters.DependencyPath = @($dependency)
    }
    # AppX deployment verifies trust and installs over the same identity.
    # Save edits and close Desktop before switching editions or keyboard presets.
    Add-AppxPackage -Path $path @switchParameters
    Get-AppxPackage -Name $identity.Name | Where-Object Version -EQ ([version]$identity.Version) |
        Select-Object Name,Version,PackageFamilyName
} finally {
    if ($scratch) {
        if (Test-Path -LiteralPath $dependency) { Remove-Item -LiteralPath $dependency }
        Remove-Item -LiteralPath $scratch.FullName
    }
}
