[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MakeAppx,
    [string]$DotNet = 'dotnet',
    [string]$IdentityName,
    [string]$Publisher,
    [string]$PublisherDisplayName,
    [switch]$Draft,
    [string]$OutputDirectory,
    [ValidateRange(0,65535)][int]$PackageRevision = 0,
    [ValidateSet('Full','Lite')][string]$Edition = 'Full',
    [ValidateSet('Copilot','Universal')][string]$Keyboard = 'Copilot'
)

$ErrorActionPreference = 'Stop'
if (-not $Draft -and (-not $IdentityName -or -not $Publisher -or -not $PublisherDisplayName)) {
    throw 'Supply the exact Package identity name, Publisher, and publisher display name from Partner Center, or build a local draft.'
}
if (-not $Draft -and $PackageRevision -ne 0) { throw 'A nonzero package revision is only supported for local drafts.' }
$packer = (Resolve-Path -LiteralPath $MakeAppx).ProviderPath
$signature = Get-AuthenticodeSignature -LiteralPath $packer
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Microsoft Corporation') {
    throw 'Use a Microsoft-signed MakeAppx.exe from the Windows SDK.'
}

$root = Split-Path $PSScriptRoot -Parent
$artifacts = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $root 'artifacts' }
$null = New-Item -ItemType Directory -Path $artifacts -Force
$project = Join-Path $root 'src\Foldwell\Foldwell.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
& (Join-Path $PSScriptRoot 'Publish.ps1') -DotNet $DotNet -MsixLayout -OutputDirectory $artifacts -Edition $Edition -Keyboard $Keyboard
$layout = Join-Path $artifacts "Mercury-$version-$Edition-$Keyboard-msix-layout"
$manifest = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Store.AppxManifest.xml') -Raw)
$manifest.Package.Identity.Version = "$version.$PackageRevision"
if (-not $Draft) {
    $manifest.Package.Identity.Name = $IdentityName
    $manifest.Package.Identity.Publisher = $Publisher
    $manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
}
$search = $manifest.Package.Applications.Application | Where-Object Id -CEQ 'Foldwell'
if ($Keyboard -eq 'Copilot') {
    $public = New-Item -Path (Join-Path $layout 'Public') -ItemType Directory -Force
    'Mercury Search' | Set-Content -LiteralPath (Join-Path $public.FullName 'provider.txt')
} else {
    $provider = $search.Extensions.Extension | Where-Object Category -CEQ 'windows.appExtension'
    $null = $provider.ParentNode.RemoveChild($provider)
}
if ($Edition -eq 'Lite') {
    $workspace = $manifest.Package.Applications.Application | Where-Object Id -CEQ 'Workspace'
    $workspace.VisualElements.Description = 'Local Markdown notes, projects and recordings.'
}
$manifest.Save((Join-Path $layout 'AppxManifest.xml'))

Add-Type -AssemblyName System.Drawing
$assets = Join-Path $layout 'StoreAssets'
$null = New-Item -ItemType Directory -Path $assets -Force
$logo = [Drawing.Image]::FromFile((Join-Path $root 'src\Foldwell\Assets\Mercury.png'))
try {
    foreach ($asset in @(@{ Name = 'StoreLogo'; Size = 50 }, @{ Name = 'Square150'; Size = 150 }, @{ Name = 'Square44'; Size = 44 })) {
        $bitmap = [Drawing.Bitmap]::new($asset.Size, $asset.Size)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.DrawImage($logo, 0, 0, $asset.Size, $asset.Size)
            }
            finally { $graphics.Dispose() }
            $bitmap.Save((Join-Path $assets ($asset.Name + '.png')), [Drawing.Imaging.ImageFormat]::Png)
        }
        finally { $bitmap.Dispose() }
    }
}
finally { $logo.Dispose() }

$suffix = if ($Draft) { 'private-store-draft' } else { 'private-store' }
$release = if ($PackageRevision -eq 0) { $version } else { "$version.$PackageRevision" }
$destination = Join-Path $artifacts "Mercury-$release-$Edition-$Keyboard-$suffix.msix"
& $packer pack /d $layout /p $destination /o
if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed with exit code $LASTEXITCODE." }
Get-FileHash -LiteralPath $destination -Algorithm SHA256
