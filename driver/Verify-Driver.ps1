[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root=$PSScriptRoot
$logDir=Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$devices = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.PNPDeviceID -like 'USB\VID_3923*' } | Select-Object Name,PNPDeviceID,ConfigManagerErrorCode,Status,Service)
$files=@()
foreach($path in @((Join-Path $env:windir 'System32\nicaiu.dll'),(Join-Path $env:windir 'System32\drivers\nipalk.sys'))){ if(Test-Path -LiteralPath $path){$f=Get-Item -LiteralPath $path; $files += [ordered]@{path=$path;version=$f.VersionInfo.ProductVersion;sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}} }
$api=[ordered]@{available=$false;driverVersion=$null;deviceNames=$null;devices=@();error=$null}
if(Test-Path -LiteralPath (Join-Path $env:windir 'System32\nicaiu.dll')){
    try{
        if(-not ('Ni9239DriverDiagnostics' -as [type])){
            Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class Ni9239DriverDiagnostics {
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetSysDevNames(StringBuilder names, uint size);
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetDevProductType(string name, StringBuilder value, uint size);
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetDevAIPhysicalChans(string name, StringBuilder value, uint size);
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetSysNIDAQMajorVersion(out uint value);
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetSysNIDAQMinorVersion(out uint value);
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetSysNIDAQUpdateVersion(out uint value);
    [DllImport("nicaiu.dll")] public static extern int DAQmxGetErrorString(int error, StringBuilder value, uint size);
}
'@
        }
        $names=New-Object Text.StringBuilder 16384
        $code=[Ni9239DriverDiagnostics]::DAQmxGetSysDevNames($names,16384)
        if($code -lt 0){$message=New-Object Text.StringBuilder 4096;[void][Ni9239DriverDiagnostics]::DAQmxGetErrorString($code,$message,4096);throw ($code.ToString()+': '+$message.ToString())}
        [uint32]$major=0;[uint32]$minor=0;[uint32]$update=0
        [void][Ni9239DriverDiagnostics]::DAQmxGetSysNIDAQMajorVersion([ref]$major)
        [void][Ni9239DriverDiagnostics]::DAQmxGetSysNIDAQMinorVersion([ref]$minor)
        [void][Ni9239DriverDiagnostics]::DAQmxGetSysNIDAQUpdateVersion([ref]$update)
        $api.available=$true;$api.driverVersion="$major.$minor.$update";$api.deviceNames=$names.ToString()
        foreach($name in ($names.ToString() -split ',\s*')){
            if(-not $name){continue}
            $product=New-Object Text.StringBuilder 1024;$channels=New-Object Text.StringBuilder 4096
            $productCode=[Ni9239DriverDiagnostics]::DAQmxGetDevProductType($name,$product,1024)
            $channelCode=[Ni9239DriverDiagnostics]::DAQmxGetDevAIPhysicalChans($name,$channels,4096)
            $api.devices += [ordered]@{name=$name;product=$product.ToString();aiChannels=$channels.ToString();productQueryCode=$productCode;channelQueryCode=$channelCode}
        }
    }catch{$api.error=$_.Exception.Message}
}
$lastBootUtc=(Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime()
$restartRequired=$false
$installResultPath=Join-Path $logDir 'install-result.json'
if(Test-Path -LiteralPath $installResultPath){
    $installResult=Get-Content -LiteralPath $installResultPath -Raw|ConvertFrom-Json
    if($installResult.finishedUtc -is [DateTime]){$finishedUtc=$installResult.finishedUtc.ToUniversalTime()}else{$finishedUtc=[DateTimeOffset]::Parse([string]$installResult.finishedUtc,[Globalization.CultureInfo]::InvariantCulture).UtcDateTime}
    $restartRequired=($installResult.restartRequested -and $lastBootUtc -lt $finishedUtc)
}
$result=[ordered]@{checkedUtc=[DateTime]::UtcNow.ToString('o');lastBootUtc=$lastBootUtc.ToString('o');restartRequired=$restartRequired;devices=$devices;files=$files;api=$api;driverReady=($devices.Count -gt 0 -and @($devices | Where-Object {$_.ConfigManagerErrorCode -ne 0}).Count -eq 0 -and $api.available)}
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $logDir 'device-status.json') -Encoding UTF8
$result | ConvertTo-Json -Depth 6 | Write-Output
