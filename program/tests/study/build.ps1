param([string]$Revision='4fb0a54',[string]$Name='baseline')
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
# Execute production numerical code with in-memory input and no per-trial CSV/plot IO.
$path=Join-Path $dir Tone.cs
$s=[IO.File]::ReadAllText($path).Replace('Selected(session,first,last,null,cancel)','StudyBlocks').Replace('Selected(s,first,last,null,cancel)','StudyBlocks')
$i=$s.IndexOf('string file=Path.Combine(directory,"lockin.csv")')
if($i -lt 0){throw 'missing summary'}
[IO.File]::WriteAllText($path,$s.Substring(0,$i)+'return result; } } }')
$src=Get-ChildItem "$dir/*.cs" | Where-Object Name -NotMatch 'Gui|Plot|Editor|FolderPicker|Workbench|Cli'
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 /codepage:65001 /optimize+ /r:Microsoft.VisualBasic.dll /r:System.Web.Extensions.dll "/out:$dir/study.exe" $src.FullName (Join-Path $PSScriptRoot 'Study.cs')
if($LASTEXITCODE){throw 'compile failed'}
[IO.File]::WriteAllText("$dir/study.exe.config",'<configuration><runtime><gcServer enabled="true"/></runtime></configuration>')
