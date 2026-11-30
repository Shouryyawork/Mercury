[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MakeAppx,
    [string]$SignTool,
    [string]$DotNet = 'dotnet',
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('Full','Lite')][string]$Edition,
    [ValidateSet('Copilot','Universal')][string]$Keyboard
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
$properties = ([xml](Get-Content -LiteralPath (Join-Path $root 'src/Foldwell/Foldwell.csproj') -Raw)).Project.PropertyGroup
$version = [version]$properties.FileVersion
$variants = @(
    @{ Edition = 'Full'; Keyboard = 'Copilot' },
    @{ Edition = 'Full'; Keyboard = 'Universal' },
    @{ Edition = 'Lite'; Keyboard = 'Copilot' },
    @{ Edition = 'Lite'; Keyboard = 'Universal' }
)
for ($i = 0; $i -lt $variants.Count; $i++) {
    $variant = $variants[$i]
    if (($Edition -and $variant.Edition -ne $Edition) -or ($Keyboard -and $variant.Keyboard -ne $Keyboard)) { continue }
    $revision = $version.Revision + $i
    & "$PSScriptRoot/Build-StoreMsix.ps1" -MakeAppx $MakeAppx -DotNet $DotNet -Draft -PackageRevision $revision -OutputDirectory $output @variant
    $draft = Join-Path $output "Mercury-$($properties.Version).$revision-$($variant.Edition)-$($variant.Keyboard)-private-store-draft.msix"
    & "$PSScriptRoot/Test-MercuryPackage.ps1" -Package $draft @variant
    if ($SignTool) {
        $signed = & "$PSScriptRoot/Sign-LocalCopilotPackage.ps1" -DraftPackage $draft -SignTool $SignTool @variant
        $signed | Where-Object { $_.PSObject.Properties['Package'] } | ForEach-Object { Get-FileHash -LiteralPath $_.Package -Algorithm SHA256 }
    }
}
