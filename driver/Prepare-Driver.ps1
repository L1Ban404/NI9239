[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = $PSScriptRoot
$packagesDir = Join-Path $root 'packages'
$installerDir = Join-Path $root 'installers'
$logDir = Join-Path $root 'logs'
foreach ($directory in @($packagesDir, $installerDir, $logDir)) { New-Item -ItemType Directory -Force -Path $directory | Out-Null }
Start-Transcript -Path (Join-Path $logDir ('download-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')) | Out-Null
try {
    $feed = 'https://download.ni.com/support/nipkg/products/ni-d/ni-daqmx/26.8/released/'
    $manager = [ordered]@{
        name = 'NI Package Manager'; version = '26.8.1'; file = 'installers/NIPackageManager26.8.1.exe'
        url = 'https://download.ni.com/support/nipkg/products/ni-package-manager/installers/NIPackageManager26.8.1.exe'
        sha256 = '3a9cfd6e1d17d41ddc2066b0ecc2034f7ecb0b20ed8b72f3bfacd61f6e2914a7'
        bytes = 54680872
    }
    $officialIndex = Join-Path $root 'Packages.official.txt'
    Invoke-WebRequest -UseBasicParsing -Uri ($feed + 'Packages') -OutFile $officialIndex
    $indexText = [IO.File]::ReadAllText($officialIndex).TrimStart([char]0xFEFF)
    $index = @{}
    foreach ($block in ($indexText -split '(?:\r?\n){2}')) {
        $fields = @{}
        foreach ($line in ($block -split '\r?\n')) {
            if ($line -match '^([^:]+): (.*)$') { $fields[$Matches[1]] = $Matches[2] }
        }
        if ($fields.ContainsKey('Package')) { $index[$fields['Package']] = @{ fields = $fields; block = $block } }
    }
    $queue = New-Object 'System.Collections.Generic.Queue[string]'
    $queue.Enqueue('ni-daqmx-runtime-core')
    $queue.Enqueue('ni-certificates')
    $selected = @{}
    while ($queue.Count -gt 0) {
        $name = $queue.Dequeue()
        if ($selected.ContainsKey($name)) { continue }
        if (-not $index.ContainsKey($name)) { throw "Dependency missing in pinned official feed: $name" }
        $entry = $index[$name]
        $selected[$name] = $entry
        foreach ($dependency in ($entry.fields['Depends'] -split ',\s*')) {
            if (-not $dependency) { continue }
            if ($dependency -match '\|') { throw "Alternative dependency requires explicit review: $dependency" }
            $dependencyName = [regex]::Match($dependency, '^([^\s(]+)').Groups[1].Value
            if ($dependencyName) { $queue.Enqueue($dependencyName) }
        }
        foreach ($eula in ($entry.fields['Eula'] -split ',\s*')) { if ($eula) { $queue.Enqueue($eula) } }
    }
    $packageList = @()
    $localBlocks = @()
    foreach ($name in ($selected.Keys | Sort-Object)) {
        $entry = $selected[$name]
        $fields = $entry.fields
        if ($fields['Architecture'] -notin @('windows_x64', 'windows_all')) { throw "Unexpected architecture: $name" }
        if ($fields['SHA256'] -notmatch '^[0-9a-fA-F]{64}$') { throw "Missing official SHA256: $name" }
        $fileName = [IO.Path]::GetFileName($fields['Filename'])
        $url = [Uri]::new([Uri]$feed, $fields['Filename']).AbsoluteUri
        if (-not $url.StartsWith('https://download.ni.com/')) { throw "Non-NI download rejected: $url" }
        $packageList += [ordered]@{ name=$name; version=$fields['Version']; architecture=$fields['Architecture']; file=('packages/' + $fileName); url=$url; bytes=[long]$fields['Size']; sha256=$fields['SHA256'].ToLowerInvariant() }
        $localBlocks += [regex]::Replace($entry.block, '(?m)^Filename: [^\r\n]+', ('Filename: ' + $fileName))
    }
    $manifest = [ordered]@{
        generatedUtc = [DateTime]::UtcNow.ToString('o'); driverVersion = '2026 Q4 / 26.8.0'; feed = $feed
        officialIndexSha256 = (Get-FileHash -LiteralPath $officialIndex -Algorithm SHA256).Hash.ToLowerInvariant()
        selectedTopLevelPackages = @('ni-daqmx-runtime-core', 'ni-certificates')
        includeRecommended = $false; verified = $false; packageManager = $manager; packages = $packageList
    }
    $manifestFile = Join-Path $root 'manifest.json'
    [IO.File]::WriteAllText($manifestFile, ($manifest | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    $localIndex = ($localBlocks -join "`n`n") + "`n`n"
    $localIndexBytes = [Text.UTF8Encoding]::new($false).GetBytes($localIndex)
    [IO.File]::WriteAllBytes((Join-Path $packagesDir 'Packages'), $localIndexBytes)
    $manifest.localIndexSha256 = (Get-FileHash -LiteralPath (Join-Path $packagesDir 'Packages') -Algorithm SHA256).Hash.ToLowerInvariant()
    $compressedFile = [IO.File]::Create((Join-Path $packagesDir 'Packages.gz'))
    try { $gzip = [IO.Compression.GZipStream]::new($compressedFile, [IO.Compression.CompressionMode]::Compress); try { $gzip.Write($localIndexBytes,0,$localIndexBytes.Length) } finally { $gzip.Dispose() } } finally { $compressedFile.Dispose() }
    function Save-VerifiedDownload($item) {
        $target = Join-Path $root $item.file
        if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq $item.sha256) { Write-Host ('Verified cache: ' + $item.file); return }
        Write-Host ('Downloading: ' + $item.file)
        $part = $target + '.partial'
        $ok = $false
        for ($attempt=1; $attempt -le 3; $attempt++) {
            try { Invoke-WebRequest -UseBasicParsing -Uri $item.url -OutFile $part; $ok=$true; break } catch { if($attempt -eq 3){throw}; Start-Sleep -Seconds 2 }
        }
        if (-not $ok) { throw "Download failed: $target" }
        $actual = (Get-FileHash -LiteralPath $part -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $item.sha256) { throw "SHA256 mismatch: $target" }
        if ((Get-Item -LiteralPath $part).Length -ne $item.bytes) { throw "File size mismatch: $target" }
        Move-Item -LiteralPath $part -Destination $target -Force
    }
    Save-VerifiedDownload $manager
    foreach ($item in $packageList) { Save-VerifiedDownload $item }
    $manifest.verified = $true
    $manifest.verifiedUtc = [DateTime]::UtcNow.ToString('o')
    [IO.File]::WriteAllText($manifestFile, ($manifest | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Write-Host ('Complete. Verified packages: ' + $packageList.Count)
} finally { Stop-Transcript | Out-Null }
