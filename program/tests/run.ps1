param([string]$Session)
$ErrorActionPreference='Stop'
$folder=Join-Path $PSScriptRoot '../../artifacts'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$exe=Join-Path $folder 'Regression.exe'
$src=Get-ChildItem "$PSScriptRoot/../src/*.cs" | Where-Object Name -NotMatch 'Gui|Plot|Editor|FolderPicker|Workbench|Cli'
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /codepage:65001 /optimize+ /r:Microsoft.VisualBasic.dll /r:System.Web.Extensions.dll "/out:$exe" $src.FullName (Join-Path $PSScriptRoot 'Regression.cs')
if($LASTEXITCODE -ne 0){throw 'Test build failed'}
if($Session){& $exe $Session}else{& $exe}
if($LASTEXITCODE -ne 0){throw 'Regression failed'}
