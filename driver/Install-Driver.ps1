[CmdletBinding()]
param([switch]$NoElevate)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
$principal=New-Object Security.Principal.WindowsPrincipal($identity)
if(-not $principal.IsInRole([Security.Principal.WindowsBuiltinRole]::Administrator)){
    if($NoElevate){throw 'Administrator privileges required.'}
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'logs') | Out-Null
    $arguments='-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '" -NoElevate'
    try{
        $p=Start-Process -FilePath (Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe') -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    }catch{
        [ordered]@{finishedUtc=[DateTime]::UtcNow.ToString('o');elevationSucceeded=$false;error=$_.Exception.Message;automaticRetry=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'logs\elevation-result.json') -Encoding UTF8
        throw
    }
    Write-Output ('Elevated installer exit code: ' + $p.ExitCode)
    exit $p.ExitCode
}
$logDir=Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
Start-Transcript -Path (Join-Path $logDir ('install-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')) | Out-Null
try{
    $manifest=Get-Content -LiteralPath (Join-Path $root 'manifest.json') -Raw | ConvertFrom-Json
    if(-not $manifest.verified){throw 'Run Prepare-Driver.ps1 first.'}
    if(-not $manifest.localIndexSha256){throw 'Manifest is missing the local feed checksum; run Prepare-Driver.ps1.'}
    if((Get-FileHash -LiteralPath (Join-Path $root 'packages\Packages') -Algorithm SHA256).Hash -ne $manifest.localIndexSha256){throw 'Local feed SHA256 mismatch.'}
    foreach($item in @($manifest.packageManager) + @($manifest.packages)){
        $path=Join-Path $root $item.file
        if((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $item.sha256){throw ('SHA256 mismatch: ' + $path)}
    }
    $nipkg=Join-Path $env:ProgramFiles 'National Instruments\NI Package Manager\nipkg.exe'
    if(-not (Test-Path -LiteralPath $nipkg)){
        $bootstrap=Join-Path $root $manifest.packageManager.file
        $signature=Get-AuthenticodeSignature -LiteralPath $bootstrap
        if($signature.Status -ne 'Valid'){throw ('Installer signature invalid: ' + $signature.Status)}
        Write-Host ('Verified publisher: ' + $signature.SignerCertificate.Subject)
        $p=Start-Process -FilePath $bootstrap -ArgumentList '--quiet --accept-eulas --prevent-reboot' -WindowStyle Hidden -Wait -PassThru
        Write-Host ('NI Package Manager exit code: ' + $p.ExitCode)
        if($p.ExitCode -notin @(0,3010,-125071)){throw ('NI Package Manager installation failed: ' + $p.ExitCode)}
    }
    if(-not (Test-Path -LiteralPath $nipkg)){throw 'NI Package Manager CLI is unavailable after installation.'}
    & $nipkg show-version
    & $nipkg help install | Out-File -LiteralPath (Join-Path $logDir 'nipkg-help-install.txt') -Encoding UTF8
    $localFeed=Join-Path $root 'packages'
    $configuredFeeds=((& $nipkg feed-list) -join "`n") -replace "`0",''
    $existingFeed=@($configuredFeeds -split '\r?\n' | Where-Object {$_ -match '^ni9239-local\s'})
    if($existingFeed.Count -eq 0){
        & $nipkg feed-add --system --name=ni9239-local $localFeed
        if($LASTEXITCODE -ne 0){throw ('Registering local feed failed: ' + $LASTEXITCODE)}
    }else{
        $existingPath=($existingFeed[0] -split '\s+',2)[1].Trim()
        if([IO.Path]::GetFullPath($existingPath).TrimEnd('\') -ne [IO.Path]::GetFullPath($localFeed).TrimEnd('\')){throw 'The ni9239-local feed already points to a different directory. Inspect NIPM feed-list before proceeding.'}
        Write-Host ('Reusing verified local feed: '+$localFeed)
    }
    & $nipkg update ni9239-local
    if($LASTEXITCODE -ne 0){throw ('Updating local feed failed: ' + $LASTEXITCODE)}
    $installArguments=@('install','--accept-eulas','--yes','ni-daqmx-runtime-core','ni-certificates')
    $helpText=Get-Content -LiteralPath (Join-Path $logDir 'nipkg-help-install.txt') -Raw
    if($helpText -match '--prevent-reboot'){$installArguments += '--prevent-reboot'}
    # Do not use --passive, --include-recommended, downgrade, or uninstall flags.
    & $nipkg @installArguments
    $code=$LASTEXITCODE
    Write-Host ('DAQmx install exit code: ' + $code)
    if($code -notin @(0,3010,-125071)){throw ('DAQmx runtime installation failed: ' + $code)}
    & $nipkg list-installed | Out-File -LiteralPath (Join-Path $logDir 'installed-packages.txt') -Encoding UTF8
    [ordered]@{finishedUtc=[DateTime]::UtcNow.ToString('o');exitCode=$code;restartRequested=($code -in @(3010,-125071));automaticRestart=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $logDir 'install-result.json') -Encoding UTF8
    & (Join-Path $root 'Verify-Driver.ps1')
}finally{Stop-Transcript | Out-Null}
