[CmdletBinding()]
param([string]$DotNet = 'dotnet', [switch]$MsixLayout, [switch]$SearchOnly, [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\Foldwell\Foldwell.csproj'
$artifacts = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $root 'artifacts' }
$projectProperties = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup
$version = $projectProperties.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Could not read the Mercury release version.' }
$layout = if ($MsixLayout) { 'msix-layout' } else { 'win-x64' }
$publish = Join-Path $artifacts "Mercury-$version-$layout"
$archive = Join-Path $artifacts "Mercury-$version-win-x64.zip"
$extractNative = if ($MsixLayout) { 'false' } else { 'true' }

if (!$SearchOnly -and (Test-Path -LiteralPath $publish)) {
    throw "Choose a new output directory for a full release. Existing output: $publish"
}
$buildEvents = [System.Collections.Generic.List[string]]::new()
$stageTimer = [Diagnostics.Stopwatch]::StartNew()
if (!$SearchOnly) {
    & rtk $DotNet publish $project --configuration Release --runtime win-x64 --self-contained true --output $publish -p:DebugType=None -p:DebugSymbols=false -p:RestoreLockedMode=true
    if ($LASTEXITCODE -ne 0) { throw "Mercury Desktop publish failed with exit code $LASTEXITCODE." }
    $buildEvents.Add("$([DateTimeOffset]::UtcNow.ToString('u')) · Information · Mercury Desktop publish completed in $([math]::Round($stageTimer.Elapsed.TotalSeconds, 2)) s")
} elseif (!(Test-Path -LiteralPath (Join-Path $publish 'Titanium.exe') -PathType Leaf)) {
    throw 'Publish the full release once before updating Search in its layout.'
}

$stageTimer.Restart()
$searchProject = Join-Path $root 'src\Titanium.Search\Titanium.Search.csproj'
& rtk $DotNet publish $searchProject --configuration Release --runtime win-x64 --self-contained true --output $publish -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "Mercury Search publish failed with exit code $LASTEXITCODE." }
$buildEvents.Add("$([DateTimeOffset]::UtcNow.ToString('u')) · Information · Mercury Search publish completed in $([math]::Round($stageTimer.Elapsed.TotalSeconds, 2)) s")

$workers = if (!$SearchOnly) { @('Foldwell.Concepts', 'Foldwell.Speech') }
foreach ($worker in $workers) {
    $workerProject = Join-Path $root "src\$worker\$worker.csproj"
    $workerLock = Join-Path $root "src\$worker\packages.win-x64.lock.json"
    $workerOutput = Join-Path $publish "Workers\$worker"
    $stageTimer.Restart()
    & rtk $DotNet publish $workerProject --configuration Release --runtime win-x64 --self-contained true --output $workerOutput `
        -p:PublishSingleFile=true "-p:IncludeNativeLibrariesForSelfExtract=$extractNative" -p:EnableCompressionInSingleFile=true `
        -p:RuntimeFrameworkVersion=10.0.15 -p:DebugType=None -p:DebugSymbols=false -p:RestoreLockedMode=true "-p:NuGetLockFilePath=$workerLock"
    if ($LASTEXITCODE -ne 0) { throw "$worker publish failed with exit code $LASTEXITCODE." }
    $buildEvents.Add("$([DateTimeOffset]::UtcNow.ToString('u')) · Information · $worker publish completed in $([math]::Round($stageTimer.Elapsed.TotalSeconds, 2)) s")
}

foreach ($file in @('README.md', 'MERCURY-CORE.md', 'THIRD_PARTY_NOTICES.md', 'TEST_RESULTS.md', 'MERCURY-SEARCH.md')) {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $publish -Force
}
Copy-Item -LiteralPath (Join-Path $root 'licenses') -Destination $publish -Recurse -Force
$sdkVersion = & rtk $DotNet --version
@("Mercury $($projectProperties.InformationalVersion) · Release win-x64 · SDK $sdkVersion") + $buildEvents.ToArray() | Set-Content -LiteralPath (Join-Path $publish 'mercury-build.txt') -Encoding utf8
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-DesktopShortcut.ps1') -Destination $publish -Force
if ($MsixLayout) { return }
$bundle = (Get-ChildItem -LiteralPath $publish).FullName
Compress-Archive -LiteralPath $bundle -DestinationPath $archive -CompressionLevel Optimal -Force
Get-FileHash -LiteralPath $archive -Algorithm SHA256
