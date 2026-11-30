[CmdletBinding()]
param(
    [ValidateSet('Full-Copilot','Full-Universal','Lite-Copilot','Lite-Universal')]
    [string]$Variant
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$release = 'https://github.com/Shouryyawork/Mercury/releases/download/v3.1.0.13'
$assetHashes = [ordered]@{
    'Full-Copilot' = '4BB40D2DA53A33F9B12BA528AFD5A60E994F57659FD60CC3548C0949B7CE49A5'
    'Full-Universal' = '978A872DC466A5821687756C8841A9F5CEF51232C43576544BC2A558521CF756'
    'Lite-Copilot' = 'A505561B9A9952D3BE6E17CD5462565A2430F6FF8559BEF5DAD6B2C6DC840134'
    'Lite-Universal' = '66BA8BF85186CE9048E2731C3B343E1ED410F4D945E9BF101FEB8BD1F8D28261'
}
$signerSha256 = 'DEEB64A6730E2F53AE162D12D3258DB10FCCFC6C58FDCF94A3B57EE774A343EB'
$packageName = 'Foldwell.LocalDraft'
$publisher = 'CN=Foldwell Local Draft'
$frameworkName = 'Microsoft.VCLibs.140.00.UWPDesktop'
$frameworkPublisher = 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
$frameworkUrl = 'https://aka.ms/Microsoft.VCLibs.x64.14.00.Desktop.appx'
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess -or
    $env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or [Environment]::OSVersion.Version.Build -lt 22000) {
    throw 'Run Mercury Setup in 64-bit Windows PowerShell on Windows 11 x64 (build 22000 or newer).'
}

# A launcher started from PowerShell 7 can inherit that edition's module path.
foreach ($module in 'Microsoft.PowerShell.Utility', 'Microsoft.PowerShell.Management', 'Microsoft.PowerShell.Security', 'Appx') {
    Import-Module (Join-Path $PSHOME "Modules\$module\$module.psd1")
}

if (!$Variant) {
    $variants = @($assetHashes.Keys)
    Write-Host 'Mercury Setup for Windows 11 x64'
    Write-Host '1. Full Copilot   - local AI, Copilot key'
    Write-Host '2. Full Universal - local AI, Ctrl+Alt+Space'
    Write-Host '3. Lite Copilot   - no AI, Copilot key'
    Write-Host '4. Lite Universal - no AI, Ctrl+Alt+Space'
    $choice = Read-Host 'Choose 1-4 (Enter selects Lite Universal)'
    if ($choice -eq '') { $choice = '4' }
    if ($choice -notmatch '^[1-4]$') { throw 'Choose a Mercury variant between 1 and 4.' }
    $Variant = $variants[[int]$choice - 1]
}

function Get-PackageManifest([string]$Path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
        try { [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
}

function Add-ReleasePublisherTrust([Security.Cryptography.X509Certificates.X509Certificate2]$Certificate) {
    $storePath = 'Cert:\LocalMachine\TrustedPeople\' + $Certificate.Thumbprint
    if (Test-Path -LiteralPath $storePath) { return }

    Write-Host "Mercury uses the self-signed publisher $($Certificate.Subject)."
    Write-Host "Certificate SHA-256: $signerSha256"
    Write-Host 'Setup can add this public certificate to Local Computer > Trusted People. Windows will ask for administrator approval.'
    if ((Read-Host 'Trust the Mercury publisher on this PC? [y/N]') -ne 'y') { throw 'Publisher trust was declined.' }

    # Pass only the bytes of the pinned public certificate to the elevated helper.
    $publicBytes = [Convert]::ToBase64String($Certificate.RawData)
    $trustCommand = @"
`$ErrorActionPreference = 'Stop'
`$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new([Convert]::FromBase64String('$publicBytes'))
`$store = [Security.Cryptography.X509Certificates.X509Store]::new('TrustedPeople', 'LocalMachine')
try {
    `$store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    `$store.Add(`$certificate)
} finally { `$store.Dispose(); `$certificate.Dispose() }
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($trustCommand))
    $helper = Start-Process -FilePath $windowsPowerShell -ArgumentList '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded `
        -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    if ($helper.ExitCode -ne 0 -or !(Test-Path -LiteralPath $storePath)) {
        throw 'Windows did not add the Mercury publisher certificate.'
    }
}

function Get-RunningMercury([string]$InstallLocation) {
    if (!$InstallLocation) { return }
    $sessionId = (Get-Process -Id $PID).SessionId
    $applicationPaths = 'Titanium.exe', 'Titanium.Search.exe', 'Titanium.Launcher.exe' |
        ForEach-Object { Join-Path $InstallLocation $_ }
    Get-Process -Name Titanium, Titanium.Search, Titanium.Launcher -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $sessionId -and $_.Path -in $applicationPaths }
}

function Close-RunningMercury([string]$InstallLocation) {
    $running = @(Get-RunningMercury $InstallLocation)
    if (!$running.Count) { return }

    Write-Host 'Save your notes and any Search replies, then finish recordings and other Mercury tasks.'
    if ((Read-Host 'Close Mercury Desktop and stop Mercury Search to continue? [y/N]') -ne 'y') {
        throw 'Upgrade cancelled. Mercury was left running.'
    }
    foreach ($desktop in $running | Where-Object ProcessName -eq 'Titanium') {
        if (!$desktop.HasExited -and !$desktop.CloseMainWindow()) {
            throw 'Close Mercury Desktop from the app, then run setup again.'
        }
        if (!$desktop.WaitForExit(30000)) {
            throw 'Mercury Desktop is still open. Finish saving or dismiss its dialog, close it, then run setup again.'
        }
    }
    $running = @(Get-RunningMercury $InstallLocation)
    if ($running | Where-Object ProcessName -eq 'Titanium') {
        throw 'Mercury Desktop reopened. Close it and run setup again.'
    }
    foreach ($search in $running) {
        if (!$search.HasExited) {
            Stop-Process -InputObject $search
            if (!$search.WaitForExit(10000)) { throw 'Mercury Search is still running. Exit Search and run setup again.' }
        }
    }
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('MercurySetup-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $asset = "Mercury-$Variant-Setup.msix"
    $msix = Join-Path $scratch $asset
    Write-Host "Downloading $asset..."
    Invoke-WebRequest -UseBasicParsing -Uri "$release/$asset" -OutFile $msix
    if ((Get-FileHash -LiteralPath $msix -Algorithm SHA256).Hash -ne $assetHashes[$Variant]) {
        throw 'The downloaded Mercury package failed its SHA-256 check.'
    }
    $manifest = Get-PackageManifest $msix
    $identity = $manifest.Package.Identity
    if ($identity.Name -cne $packageName -or $identity.Publisher -cne $publisher -or $identity.ProcessorArchitecture -cne 'x64') {
        throw 'The downloaded MSIX has an unexpected package identity.'
    }
    $version = [version]$identity.Version
    $current = Get-AppxPackage -Name $packageName
    if ($current.Version -gt [version]'3.1.0.16') {
        throw 'A newer Mercury release is installed. Use the setup link for the latest release.'
    }

    $cerPath = Join-Path $scratch 'Mercury-Local-Signing.cer'
    Invoke-WebRequest -UseBasicParsing -Uri "$release/Mercury-Local-Signing.cer" -OutFile $cerPath
    if ((Get-FileHash -LiteralPath $cerPath -Algorithm SHA256).Hash -ne $signerSha256) {
        throw 'The Mercury public certificate failed its SHA-256 check.'
    }
    $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
    try {
        if ($cert.Subject -cne $publisher -or $cert.NotBefore -gt (Get-Date) -or $cert.NotAfter -le (Get-Date)) {
            throw 'The Mercury publisher certificate is invalid or expired.'
        }
        Add-ReleasePublisherTrust $cert
        $signature = Get-AuthenticodeSignature -LiteralPath $msix
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
            throw "Windows could not verify the Mercury package signature ($($signature.Status))."
        }
    } finally { $cert.Dispose() }

    $options = @{ Path = $msix }
    if ($current.Version -gt $version) { $options.ForceUpdateFromAnyVersion = $true }
    $framework = $manifest.Package.Dependencies.PackageDependency
    if ($framework.Name -cne $frameworkName -or $framework.Publisher -cne $frameworkPublisher) {
        throw 'The Mercury package declares an unexpected framework dependency.'
    }
    $minimum = [version]$framework.MinVersion
    if (!(Get-AppxPackage -Name $frameworkName | Where-Object { $_.Architecture -eq 'X64' -and $_.Version -ge $minimum })) {
        Write-Host 'Downloading the Microsoft Visual C++ Desktop framework...'
        $dependency = Join-Path $scratch 'Microsoft.VCLibs.x64.14.00.Desktop.appx'
        Invoke-WebRequest -UseBasicParsing -Uri $frameworkUrl -OutFile $dependency
        $depSignature = Get-AuthenticodeSignature -LiteralPath $dependency
        $depIdentity = (Get-PackageManifest $dependency).Package.Identity
        if ($depSignature.Status -ne 'Valid' -or $depSignature.SignerCertificate.Subject -cne $frameworkPublisher -or
            $depIdentity.Publisher -cne $frameworkPublisher -or $depIdentity.Name -cne $frameworkName -or
            $depIdentity.ProcessorArchitecture -cne 'x64' -or [version]$depIdentity.Version -lt $minimum) {
            throw 'The Microsoft Visual C++ download failed validation.'
        }
        $options.DependencyPath = @($dependency)
    }

    if ($current.Version -eq $version) {
        Write-Host "Mercury $Variant ($version) is already installed."
        return
    }
    Close-RunningMercury $current.InstallLocation
    Write-Host "Installing Mercury $Variant ($version)..."
    Add-AppxPackage @options
    if ((Get-AppxPackage -Name $packageName).Version -ne $version) {
        throw 'Windows did not register the selected Mercury version for this account.'
    }
    Write-Host "Mercury $Variant ($version) is installed. Open Mercury Desktop or Mercury Search from Start."
} finally {
    foreach ($file in @($msix, $cerPath, $dependency) | Where-Object { $_ }) {
        Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
    }
    if (!(Get-ChildItem -LiteralPath $scratch -Force)) { Remove-Item -LiteralPath $scratch }
}
