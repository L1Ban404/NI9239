[CmdletBinding()]
param([string]$OutputDirectory = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework x64 compiler not found.' }
$source = Join-Path $PSScriptRoot 'src'
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$assemblyInfo = Join-Path $source 'AssemblyInfo.cs'
$channelMetadata = Join-Path $source 'ChannelMetadata.cs'
$references = @('/r:System.dll','/r:Microsoft.VisualBasic.dll','/r:System.Core.dll','/r:System.Web.Extensions.dll')
& $compiler /nologo /optimize+ /codepage:65001 /utf8output /langversion:5 /platform:x64 /target:library ('/out:' + (Join-Path $output 'NI9239.Core.dll')) @references $assemblyInfo $channelMetadata (Join-Path $source 'Core.cs') (Join-Path $source 'Analysis.cs') (Join-Path $source 'DataAnalysis.cs') (Join-Path $source 'MultiDemod.cs') (Join-Path $source 'Tone.cs') (Join-Path $source 'PowerSearch.cs') (Join-Path $source 'Preprocessing.cs') (Join-Path $source 'Workspace.cs') (Join-Path $source 'ContinuousCapture.cs') (Join-Path $source 'VirtualChannels.cs') (Join-Path $source 'Spectrum.cs') (Join-Path $source 'BandSpectrum.cs')
if ($LASTEXITCODE -ne 0) { throw 'Core compilation failed.' }
$coreReference = '/r:' + (Join-Path $output 'NI9239.Core.dll')
& $compiler /nologo /optimize+ /codepage:65001 /utf8output /langversion:5 /platform:x64 /target:exe ('/out:' + (Join-Path $output 'NI9239.Cli.exe')) @references $coreReference $assemblyInfo (Join-Path $source 'Cli.cs')
if ($LASTEXITCODE -ne 0) { throw 'CLI compilation failed.' }
& $compiler /nologo /optimize+ /codepage:65001 /utf8output /langversion:5 /platform:x64 /target:winexe ('/out:' + (Join-Path $output 'NI9239.exe')) @references /r:System.Windows.Forms.dll /r:System.Drawing.dll $coreReference $assemblyInfo (Join-Path $source 'Gui.cs') (Join-Path $source 'Workbench.cs') (Join-Path $source 'SignalPlot.cs') (Join-Path $source 'FolderPicker.cs') (Join-Path $source 'VirtualChannelEditor.cs')
if ($LASTEXITCODE -ne 0) { throw 'GUI compilation failed.' }
Write-Output 'Built NI9239.exe, NI9239.Cli.exe and NI9239.Core.dll.'
