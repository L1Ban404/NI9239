[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts'))
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$version = [IO.File]::ReadAllText((Join-Path $projectRoot 'VERSION')).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'VERSION must contain a stable semantic version such as 1.0.0.' }
$assemblySource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'src\AssemblyInfo.cs'))
if ($assemblySource -notmatch ('AssemblyInformationalVersion\("' + [regex]::Escape($version) + '"\)')) { throw 'VERSION and AssemblyInformationalVersion differ.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$buildDirectory = Join-Path $output ('build-' + $version)
& (Join-Path $PSScriptRoot 'build.ps1') -OutputDirectory $buildDirectory

$runtimeNames = @('NI9239.exe', 'NI9239.Cli.exe', 'NI9239.Core.dll')
$runtimeFiles = @($runtimeNames | ForEach-Object {
    $file = Get-Item -LiteralPath (Join-Path $buildDirectory $_)
    [ordered]@{ file = ('program/' + $_); bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
$sourceCommit = 'uncommitted'
$sourceDirty = $true
if (Get-Command git -ErrorAction SilentlyContinue) {
    try {
        $candidateCommit = & git -C $projectRoot rev-parse --verify HEAD 2>$null
        if ($LASTEXITCODE -eq 0) { $sourceCommit = $candidateCommit; $sourceDirty = @(& git -C $projectRoot status --porcelain --untracked-files=normal).Count -gt 0 }
    } catch { $sourceCommit = 'uncommitted' }
}
$manifest = [ordered]@{ schemaVersion=1; version=$version; builtUtc=[DateTime]::UtcNow.ToString('o'); sourceCommit=$sourceCommit; sourceDirty=$sourceDirty; platform='Windows x64'; runtime='.NET Framework 4.8+'; hardware='NI 9239 with NI-DAQmx'; files=$runtimeFiles }
$manifestPath = Join-Path $output 'release-manifest.json'
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))

# Explicit payload: never walk driver caches, experiment data or the whole repository.
$payload = @('README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'VERSION', 'CHANGELOG.md', 'program/README.md', 'program/CLI.md', 'driver/README.md', 'driver/最小安装教程.md', 'driver/Prepare-Driver.ps1', 'driver/Install-Driver.ps1', 'driver/Verify-Driver.ps1')
$payload += @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'configs') -Filter '*.json' -File | ForEach-Object { 'program/configs/' + $_.Name })
$payload += @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'docs') -Recurse -Filter '*.md' -File | ForEach-Object { $_.FullName.Substring($projectRoot.Length + 1).Replace('\','/') })
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipPath = Join-Path $output ('NI9239-v' + $version + '-win-x64.zip')
$stream = [IO.File]::Open($zipPath, [IO.FileMode]::Create, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($relative in ($payload | Sort-Object -Unique)) {
            $path = Join-Path $projectRoot $relative
            if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw ('Required release file missing: ' + $relative) }
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $path, $relative, [IO.Compression.CompressionLevel]::Optimal)
        }
        foreach ($name in $runtimeNames) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $buildDirectory $name), ('program/' + $name), [IO.Compression.CompressionLevel]::Optimal) }
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $manifestPath, 'release-manifest.json', [IO.Compression.CompressionLevel]::Optimal)
    } finally { $archive.Dispose() }
} finally { $stream.Dispose() }

# Verify packaged executable hashes against the manifest before producing checksums.
$archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    foreach ($item in $runtimeFiles) {
        $entry = $archive.GetEntry($item.file)
        if ($null -eq $entry) { throw ('Missing runtime payload: ' + $item.file) }
        $entryStream = $entry.Open(); $hasher = [Security.Cryptography.SHA256]::Create()
        try { $hash = [BitConverter]::ToString($hasher.ComputeHash($entryStream)).Replace('-','').ToLowerInvariant() } finally { $entryStream.Dispose(); $hasher.Dispose() }
        if ($hash -ne $item.sha256) { throw ('Packaged SHA256 mismatch: ' + $item.file) }
    }
    if (@($archive.Entries | Where-Object { $_.FullName -match '(^|/)(data|logs|installers|packages|src)(/|$)|本机安装状态|Packages\.official' }).Count -gt 0) { throw 'Unexpected local-only file in release package.' }
} finally { $archive.Dispose() }
$checksums = @($zipPath, $manifestPath) | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_) }
$checksumsPath = Join-Path $output 'SHA256SUMS.txt'
[IO.File]::WriteAllText($checksumsPath, (($checksums -join [Environment]::NewLine) + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
[ordered]@{version=$version; zip=$zipPath; manifest=$manifestPath; checksums=$checksumsPath} | ConvertTo-Json
