[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidateSet('Full','Lite')][string]$Edition,
    [Parameter(Mandatory)][ValidateSet('Copilot','Universal')][string]$Keyboard
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Package).Path)
try {
    $files = @($archive.Entries.FullName -replace '\\', '/')
    $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
    try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    $search = $manifest.Package.Applications.Application | Where-Object Id -CEQ 'Foldwell'
    $provider = $search.Extensions.Extension | Where-Object Category -CEQ 'windows.appExtension'
    if ($manifest.Package.Identity.Name -cne 'Foldwell.LocalDraft' -or
        $manifest.Package.Identity.Publisher -cne 'CN=Foldwell Local Draft' -or
        $search.Executable -cne 'Titanium.Search.exe' -or
        [bool]$provider -ne ($Keyboard -eq 'Copilot') -or
        ($provider -and $provider.AppExtension.Name -cne 'com.microsoft.windows.copilotkeyprovider')) {
        throw 'Missing legacy package identity or incorrect keyboard registration.'
    }
    foreach ($entry in 'Titanium.exe', 'Titanium.Search.exe', 'Titanium.Launcher.exe', 'foldwell_layout.dll', 'coreclr.dll') {
        if ($files -notcontains $entry) { throw "Package is missing $entry." }
    }
    if ($Edition -eq 'Lite') {
        if ($files -match '(^Workers/|Titanium\.Intelligence|onnx|sherpa|ollama|cuda|docling|tokenizers)') {
            throw 'Mercury Lite contains a Full-only payload.'
        }
        foreach ($name in 'Titanium.deps.json','Titanium.Search.deps.json') {
            $reader = [IO.StreamReader]::new($archive.GetEntry($name).Open())
            try {
                if ($reader.ReadToEnd() -match 'Titanium\.Intelligence|onnx|ollama|sherpa|docling') {
                    throw "Mercury Lite has an AI dependency in $name."
                }
            } finally { $reader.Dispose() }
        }
    } else {
        foreach ($entry in 'Titanium.Intelligence.dll', 'Workers/Foldwell.Speech/Foldwell.Speech.exe', 'Workers/Foldwell.Concepts/Foldwell.Concepts.exe') {
            if ($files -notcontains $entry) { throw "Mercury Full is missing $entry." }
        }
    }
    [pscustomobject]@{
        Edition = $Edition; Keyboard = $Keyboard; Version = $manifest.Package.Identity.Version
        PayloadMiB = [math]::Round(($archive.Entries | Measure-Object Length -Sum).Sum / 1MB, 2)
        InstallerMiB = [math]::Round((Get-Item -LiteralPath $Package).Length / 1MB, 2)
    }
} finally { $archive.Dispose() }
