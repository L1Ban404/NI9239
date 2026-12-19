param([int]$Workers=10)
$ErrorActionPreference='Stop'
Push-Location (Join-Path $PSScriptRoot '../../..')
try {
    New-Item -ItemType Directory -Path artifacts/study -Force | Out-Null
    node program/tests/study/jobs.js
    if($LASTEXITCODE){throw 'job generation failed'}
    & "$PSScriptRoot/build.ps1"
    & "$PSScriptRoot/build.ps1" working guard
    function Invoke-StudySet([string]$Name,[string]$Build,[string]$OutputName){
        $parallel=if($Name -eq 'rate'){1}else{$Workers}
        & "./artifacts/study/$Build/study.exe" "artifacts/study/$Name.jobs" "artifacts/study/$OutputName.csv" $parallel
        if($LASTEXITCODE){throw "study failed $OutputName"}
    }
    Invoke-StudySet scan baseline scan
    node program/tests/study/jobs.js --focus
    if($LASTEXITCODE){throw 'invalid scan'}
    foreach($n in 'focus','critical','blank','neighbor','default','rate','independent','steady','hold','control'){
        Invoke-StudySet $n baseline $n
        Invoke-StudySet $n guard "guard$n"
    }
    node program/tests/study/report.js check
    if($LASTEXITCODE){throw 'validation failed'}
    node program/tests/study/report.js
    if($LASTEXITCODE){throw 'report failed'}
    & "$PSScriptRoot/bench.ps1"
    & "$PSScriptRoot/bench.ps1" working finalIO
}finally{Pop-Location}
