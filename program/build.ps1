[CmdletBinding()]
param([string]$OutputDirectory = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework x64 compiler not found.' }
$source = Join-Path $PSScriptRoot 'src'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$exe = Join-Path $output 'NI9239.exe'
$license = Join-Path (Split-Path $PSScriptRoot -Parent) 'LICENSE'
$sources = (Get-ChildItem -LiteralPath $source -Filter '*.cs' -File | Sort-Object Name).FullName
$references = @('/r:System.dll','/r:Microsoft.VisualBasic.dll','/r:System.Core.dll','/r:System.Web.Extensions.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll')
& $compiler /nologo /optimize+ /codepage:65001 /utf8output /langversion:5 /platform:x64 /target:winexe ('/out:' + $exe) ('/resource:' + $license + ',LICENSE') @references @sources
if ($LASTEXITCODE -ne 0) { throw 'GUI compilation failed.' }
$version = (Get-Content (Join-Path (Split-Path $PSScriptRoot -Parent) 'VERSION') -Raw).Trim()
if ((Get-Item $exe).VersionInfo.ProductVersion -ne $version) { throw 'GUI version differs from VERSION.' }
Write-Output "Built $exe"
