[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackageFolder, [switch]$StageOnly)

$ErrorActionPreference = 'Stop'

function Copy-TitaniumFile([string]$From, [string]$To) {
    $hash = (Get-FileHash -LiteralPath $From -Algorithm SHA256).Hash
    if (-not (Test-Path -LiteralPath $To -PathType Leaf) -or (Get-FileHash -LiteralPath $To -Algorithm SHA256).Hash -ne $hash) {
        Copy-Item -LiteralPath $From -Destination $To -Force
    }
    if ((Get-FileHash -LiteralPath $To -Algorithm SHA256).Hash -ne $hash) {
        throw "The copied $(Split-Path $To -Leaf) differs from the package."
    }
}

function Test-TitaniumLaunch([string]$Executable, [string]$Arguments, [switch]$ExpectWindow) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, $Arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = Split-Path $Executable -Parent
    $process = $null
    try {
        try { $process = [Diagnostics.Process]::Start($start) }
        catch {
            $reason = $_.Exception.GetBaseException()
            if ($reason -is [ComponentModel.Win32Exception] -and $reason.NativeErrorCode -in 577,1260,4551) {
                throw "Windows Application Control blocked $(Split-Path $Executable -Leaf) (error $($reason.NativeErrorCode)). The desktop shortcut was kept."
            }
            throw
        }
        if ($ExpectWindow) {
            $deadline = [DateTime]::UtcNow.AddSeconds(20)
            while (-not $process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
                $process.Refresh()
                if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -eq 'Mercury Desktop') { return }
                Start-Sleep -Milliseconds 100
            }
            throw 'Titanium did not open its workspace window. The desktop shortcut was kept.'
        }
        if (-not $process.WaitForExit(20000) -or $process.ExitCode -ne 0) {
            throw "$(Split-Path $Executable -Leaf) did not pass its launch check. The desktop shortcut was kept."
        }
    }
    finally {
        if ($process) {
            if (-not $process.HasExited) {
                if ($ExpectWindow -and $process.CloseMainWindow()) { $null = $process.WaitForExit(4000) }
                if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
            }
            $process.Dispose()
        }
    }
}

$package = (Resolve-Path -LiteralPath $PackageFolder).ProviderPath
$source = Join-Path $package 'Titanium.exe'
$metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo($source)
$version = ($metadata.ProductVersion -split '\+', 2)[0]
if ($metadata.ProductName -ne 'Mercury' -or $version -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw 'Select a published Mercury package folder.'
}

$workers = @('Foldwell.Concepts', 'Foldwell.Speech')
foreach ($worker in $workers) {
    $file = Join-Path $package "Workers\$worker\$worker.exe"
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "The package is missing $worker.exe." }
}

$desktop = [Environment]::GetFolderPath('DesktopDirectory')
if (-not $desktop -or -not (Test-Path -LiteralPath $desktop -PathType Container)) {
    throw 'Windows did not return an accessible desktop folder.'
}
$shell = New-Object -ComObject WScript.Shell
$programs = [Environment]::GetFolderPath('Programs')
$installRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Titanium'
$legacyRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Foldwell'
$places = @($desktop, $programs)
foreach ($place in $places) {
    $linkPath = Join-Path $place 'Mercury Desktop.lnk'
    if (-not (Test-Path -LiteralPath $linkPath)) { continue }
    $prior = $shell.CreateShortcut($linkPath)
    if (-not $prior.TargetPath.StartsWith("$installRoot\", [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($prior.TargetPath) -ine 'Titanium.exe' -or $prior.Arguments) {
        throw "A different shortcut is already using $linkPath."
    }
}

$install = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "Programs\Titanium\$version"
$null = New-Item -ItemType Directory -Path $install -Force
$target = Join-Path $install 'Titanium.exe'
$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
Copy-TitaniumFile $source $target
Copy-TitaniumFile (Join-Path $package "Titanium.Launcher.exe") (Join-Path $install "Titanium.Launcher.exe")
if ([version]$version -ge [version]'3.1.0') {
    foreach ($name in @('Titanium.Search.exe','Titanium.Search.dll','Titanium.Core.dll','hostfxr.dll','foldwell_layout.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $package $name) -PathType Leaf)) { throw "The package is missing $name." }
    }
    foreach ($file in (Get-ChildItem -LiteralPath $package -File | Where-Object { $_.Extension -in '.dll','.exe','.json' })) {
        Copy-TitaniumFile $file.FullName (Join-Path $install $file.Name)
    }
} elseif ([version]$version -ge [version]'2.2.0') {
    Copy-TitaniumFile (Join-Path $package 'foldwell_layout.dll') (Join-Path $install 'foldwell_layout.dll')
}
foreach ($worker in $workers) {
    $relative = "Workers\$worker\$worker.exe"
    $workerTarget = Join-Path $install $relative
    $null = New-Item -ItemType Directory -Path (Split-Path $workerTarget -Parent) -Force
    Copy-TitaniumFile (Join-Path $package $relative) $workerTarget
}
foreach ($name in @('README.md', 'mercury-build.txt', 'MERCURY-CORE.md', 'MERCURY-SEARCH.md', 'THIRD_PARTY_NOTICES.md', 'TEST_RESULTS.md', 'licenses')) {
    $item = Join-Path $package $name
    if (Test-Path -LiteralPath $item) { Copy-Item -LiteralPath $item -Destination $install -Recurse -Force }
}

if ($StageOnly) {
    [pscustomobject]@{ StagedFolder = $install; Version = $version; SHA256 = $sourceHash }
    return
}

$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\')
$probeRoot = Join-Path $tempRoot ('Titanium-install-' + [guid]::NewGuid().ToString('N'))
$probeWorkspace = Join-Path $probeRoot 'workspace'
$null = New-Item -ItemType Directory -Path $probeWorkspace
try {
    Test-TitaniumLaunch $target ('--workspace "' + $probeWorkspace + '"') -ExpectWindow
    foreach ($worker in $workers) {
        Test-TitaniumLaunch (Join-Path $install "Workers\$worker\$worker.exe") '--check-runtime'
    }
}
finally {
    $probeRoot = (Resolve-Path -LiteralPath $probeRoot).ProviderPath
    if ([IO.Path]::GetDirectoryName($probeRoot) -ieq $tempRoot -and [IO.Path]::GetFileName($probeRoot) -match '^Titanium-install-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $probeRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

foreach ($place in $places) {
    $linkPath = Join-Path $place 'Mercury Desktop.lnk'
    $shortcut = $shell.CreateShortcut($linkPath)
    $shortcut.TargetPath = $target
    $shortcut.WorkingDirectory = $install
    $shortcut.Arguments = ''
    $shortcut.IconLocation = "$target,0"
    $shortcut.Description = 'Mercury Desktop - notes, recordings and Ask Mercury'
    $shortcut.Save()
    $saved = $shell.CreateShortcut($linkPath)
    if ($saved.TargetPath -ne $target -or $saved.WorkingDirectory -ne $install -or $saved.Arguments) {
        throw "Could not verify $linkPath."
    }
}
foreach ($place in $places) {
    foreach ($item in @(@{ Name = 'Foldwell'; Root = $legacyRoot }, @{ Name = 'Titanium'; Root = $installRoot })) {
        $old = Join-Path $place "$($item.Name).lnk"
        if (-not (Test-Path -LiteralPath $old -PathType Leaf)) { continue }
        $legacy = $shell.CreateShortcut($old)
        if ($legacy.Arguments -or [IO.Path]::GetFileName($legacy.TargetPath) -ine "$($item.Name).exe" -or
            -not $legacy.TargetPath.StartsWith("$($item.Root)\", [StringComparison]::OrdinalIgnoreCase)) { continue }
        $backup = Join-Path $install 'Previous shortcuts'
        $null = New-Item -ItemType Directory -Path $backup -Force
        $name = if ($place -eq $desktop) { 'Desktop' } else { 'Start menu' }
        $destination = Join-Path $backup "$name - $($item.Name).lnk"
        if (Test-Path -LiteralPath $destination) { $destination = Join-Path $backup "$name - $($item.Name) $([guid]::NewGuid()).lnk" }
        Move-Item -LiteralPath $old -Destination $destination
    }
}
[pscustomobject]@{ Desktop = (Join-Path $desktop 'Mercury Desktop.lnk'); StartMenu = (Join-Path $programs 'Mercury Desktop.lnk'); Target = $target; Version = $version; SHA256 = $sourceHash }
