param([string]$Revision='4fb0a54',[string]$Name='baseIO')
$ErrorActionPreference='Stop'
$dir=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../../artifacts/study/$Name"))
New-Item -ItemType Directory -Path $dir -Force | Out-Null
if($Revision -eq 'working'){
 Copy-Item "$PSScriptRoot/../../src/*.cs" $dir -Force
}else{
 git -C "$PSScriptRoot/../../.." archive -o "$dir/core.zip" ($Revision+':program/src')
 if($LASTEXITCODE){throw 'git archive'}
 Expand-Archive "$dir/core.zip" $dir -Force
}
$path=Join-Path $dir Core.cs
$s=[IO.File]::ReadAllText($path).Replace('byte[] bytes = reader.ReadBytes(take * scanBytes);','byte[] bytes = reader.ReadBytes(take * scanBytes); Bench.ReadBytes+=bytes.Length;')
[IO.File]::WriteAllText($path,$s)
$src=Get-ChildItem "$dir/*.cs" | Where-Object Name -NotMatch 'Gui|Plot|Editor|FolderPicker|Workbench|Cli'
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 /codepage:65001 /optimize+ /r:Microsoft.VisualBasic.dll /r:System.Web.Extensions.dll "/out:$dir/bench.exe" $src.FullName (Join-Path $PSScriptRoot 'Bench.cs')
if($LASTEXITCODE){throw 'compile failed'}
& "$dir/bench.exe" | Tee-Object -FilePath "$dir/metrics.csv"
if($LASTEXITCODE){throw 'benchmark failed'}
