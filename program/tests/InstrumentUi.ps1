param([string]$Exe="$PSScriptRoot/../NI9239.exe",[switch]$Baseline)
# Windows PowerShell -STA. No mouse movement, recording hardware or real input files required.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Web.Extensions
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path $Exe))
function ReadField($name,$owner=$window) {
    $owner.GetType().GetField($name,36).GetValue($owner)
}
function CheckChannelPanel {
    $rail=ReadField rail
    $sections=@($rail.Controls | Where-Object {$_ -is [Windows.Forms.FlowLayoutPanel]})
    $titles=($sections | ForEach-Object {$_.Controls[0].Controls[0].Text}) -join ','
    if($titles -ne '通道配置,频谱,单频精密测量' -or $rail.Controls.Count -ne 5 -or
       $rail.HorizontalScroll.Visible -or $rail.VerticalScroll.Visible){throw "Unexpected sidebar layout $titles"}
    foreach($section in $sections){
        if(!$section.Visible -or $section.Bottom -gt $rail.ClientSize.Height){throw 'Hidden section'}
        foreach($child in $section.Controls){
            if($child.Visible -and $child.Right -gt $section.ClientSize.Width){throw "Clipped field $child"}
        }
    }
    $channel=ReadField channel
    foreach($field in 'channelAlias','channelUnit'){
        if((ReadField $field).Parent.Top -ne $channel.Parent.Top){throw 'Channel fields wrapped'}
    }
    $row=(ReadField visible).Parent
    if($row.Parent -ne $sections[0] -or $row.Bottom -lt $sections[0].Height-12){throw 'Switch row misplaced'}
    foreach($name in 'visible','stats','psd','lockVisible'){
        $check=ReadField $name
        if(!$check.Visible -or $check.Parent -ne $row -or $check.Right -gt $row.Width){throw "Misplaced $name"}
    }
    $button=ReadField addFunction
    $last=(ReadField acquisitionChecks)[3]
    if(!$button.Visible -or $button.Parent -ne $last.Parent -or $button.Left -lt $last.Right -or
       $button.Right -gt (ReadField start).Left){throw 'Insert function button misplaced'}
}
function WaitAnalysis {
    for($i=0;$i -lt 500;$i++){
        [Windows.Forms.Application]::DoEvents()
        if(!(ReadField analysisPending) -and !(ReadField busy)){break}
        Start-Sleep -Milliseconds 20
    }
    if($i -eq 500 -or (ReadField automaticError)){throw "Analysis failed $(ReadField automaticError)"}
}
function PlotRectangle($plot){
    $bitmap=[Drawing.Bitmap]::new($plot.Width,$plot.Height)
    try{$plot.DrawToBitmap($bitmap,$plot.ClientRectangle)}finally{$bitmap.Dispose()}
    ReadField lastPlot $plot
}
function PromotePlot([int]$index){
    $window.GetType().GetMethod('Promote',36).Invoke($window,@($index))
    [Windows.Forms.Application]::DoEvents()
    if((ReadField mainPlot) -ne $index){throw 'Promotion failed'}
}
function Gesture($control,$method,$button,$x,$y,$delta=0){
    $event=[Windows.Forms.MouseEventArgs]::new($button,1,$x,$y,$delta)
    $control.GetType().GetMethod($method,36).Invoke($control,@($event))
}
$dir=New-Item -ItemType Directory -Path (Join-Path $env:TEMP ('ni-ui-'+[guid]::NewGuid()))
try{
    $s=[Ni9239.SessionInfo]::new()
    $s.Directory=$dir.FullName
    $s.Rate=$s.RateRequested=2048
    $s.Source='hardware'
    $s.Device='synthetic'
    $s.Format='bin'
    $b=[Ni9239.SampleBlock]::new()
    $b.Rate=$s.Rate
    $b.Count=10240
    $b.Data=[double[]]::new(4*$b.Count)
    for($i=0;$i -lt $b.Count;$i++){
        $b.Data[4*$i]=[Math]::Sin(2*[Math]::PI*50*$i/$s.Rate)
        $b.Data[4*$i+1]=2
        $b.Data[4*$i+2]=[Math]::Cos(2*[Math]::PI*50*$i/$s.Rate)
        $b.Data[4*$i+3]=$i/10000
    }
    $writer=$assembly.GetType('Ni9239.SessionWriter').GetConstructors(36)[0].Invoke(@($s))
    try{$writer.GetType().GetMethod('Write',36).Invoke($writer,@($b))}finally{$writer.Dispose()}
    if(!$Baseline){
        $profile=[Ni9239.CalibrationProfile]::new()
        $s.State='completed'
        $fixtureSource=@"
using Ni9239;
using System;
using System.Threading;
public static class MeasureFixture
{
    public static SessionInfo Session;
    public static int Calls;
    public static bool Wait;
    public static Func<CaptureOptions,CancellationToken,SessionInfo> Reader=(options,token)=>{
        if(options.Device!="synthetic" || !options.EnabledChannels[0] || options.EnabledChannels[1])throw new Exception("unexpected capture settings");
        Calls++;
        if(Wait){token.WaitHandle.WaitOne(5000);token.ThrowIfCancellationRequested();}
        return Session;
    };
}
"@
        $compiler=[Microsoft.CSharp.CSharpCodeProvider]::new()
        $cp=[CodeDom.Compiler.CompilerParameters]::new()
        $cp.GenerateInMemory=$true
        $null=$cp.ReferencedAssemblies.Add($assembly.Location)
        $compiled=$compiler.CompileAssemblyFromSource($cp,$fixtureSource)
        if($compiled.Errors.HasErrors){throw $compiled.Errors[0]}
        $null=$compiled.CompiledAssembly
        $compiler.Dispose()
        [MeasureFixture]::Session=$s
        $editor=$assembly.GetType('Ni9239.CalibrationEditor').GetConstructors(36)[0].Invoke(@($profile))
        $editor.GetType().GetField('Acquire',36).SetValue($editor,[MeasureFixture]::Reader)
        $device=ReadField device $editor
        $device.Items.Clear()
        $device.SelectedIndex=$device.Items.Add('synthetic')
        try{
            $editor.StartPosition='Manual'
            $editor.Location=[Drawing.Point]::new(-9000,-9000)
            $editor.ShowInTaskbar=$false
            $editor.Show()
            (ReadField hz $editor).Text='50.01'
            (ReadField peak $editor).Text='1.1'
            [MeasureFixture]::Wait=$true
            (ReadField fit $editor).PerformClick()
            (ReadField fit $editor).PerformClick()
            for($n=0;$n -lt 200 -and (ReadField stop $editor);$n++){
                [Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 20
            }
            if((ReadField stop $editor) -or (ReadField apply $editor).Enabled){throw 'Cancellation failed'}
            [MeasureFixture]::Wait=$false
            [MeasureFixture]::Calls=0
            (ReadField fit $editor).PerformClick()
            for($n=0;$n -lt 200 -and (ReadField stop $editor);$n++){
                [Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 20
            }
            if(!(ReadField apply $editor).Enabled){throw (ReadField result $editor).Text}
            if([MeasureFixture]::Calls -ne 4 -or (ReadField batches (ReadField chart $editor)).Count -ne 4){throw 'Independent verification missing'}
            (ReadField apply $editor).PerformClick()
            $profile=ReadField Result $editor
            if([Math]::Abs($profile.Inputs[0].Gain-1.1) -gt .000001 -or [Math]::Abs($profile.RateFactor-1.0002) -gt .000001){throw 'Calibration preview'}
            'PASS calibration preview and apply'
        }finally{$editor.Close();$editor.Dispose()}
    }
    foreach($scale in 1,1.25,1.5){
        $window=$assembly.CreateInstance('Ni9239.MainWindow')
        try{
            if((ReadField calibration) -or (ReadField appliedCalibration)){throw 'New window inherited a calibration'}
            $window.StartPosition='Manual'
            $window.Location=[Drawing.Point]::new(-9000,-9000)
            $window.ShowInTaskbar=$false
            $window.Show()
            if($scale -ne 1){
                $window.AutoScaleMode='None'
                $window.Scale([Drawing.SizeF]::new($scale,$scale))
                $window.Font=[Drawing.Font]::new($window.Font.FontFamily,9.5*$scale)
            }
            if(!$Baseline){
                $recommend=$window.GetType().GetMethod('RecommendSampling',36)
                $callArgs=[object[]]@([double]0,[double]0)
                $null=$recommend.Invoke($window,$callArgs)
                if($callArgs[0] -ne 0 -or $callArgs[1] -ne 0){throw 'Advice without a target'}
            }
            $stats=ReadField statistics
            if(!$Baseline -and $scale -eq 1){
                $spectrum=ReadField spectrumPanel
                $tone=ReadField tonePanel
                if(!$spectrum.Visible -or !$tone.Visible -or $spectrum.Enabled -or $tone.Enabled -or
                   (ReadField virtualSelector).Visible){throw 'Initial lock or function controls'}
                (ReadField channel).SelectedIndex=1
                (ReadField psd).Checked=$true
                (ReadField method).SelectedIndex=2
                if(!$spectrum.Enabled -or $tone.Enabled){throw 'Spectrum switch affected tone'}
                (ReadField lockVisible).Checked=$true
                (ReadField frequency).Value=137
                (ReadField referenceMode).SelectedIndex=2
                if(!(ReadField referenceChannel).Visible -or (ReadField referenceChannel).Text -ne 'ai0'){
                    throw 'External reference selection'
                }
                (ReadField channel).SelectedIndex=0
                foreach($field in 'frequency','lockQuantity','method','logX','linearY','frequencyMin','toneStart'){
                    if((ReadField $field).Enabled -or !(ReadField $field).Visible){throw "Lock failed for $field"}
                }
                if((ReadField lockVisible).Checked -or (ReadField psd).Checked){throw 'Channel switches leaked'}
                (ReadField channel).SelectedIndex=1
                if(!$tone.Enabled -or !$spectrum.Enabled -or (ReadField frequency).Value -ne 137 -or
                   (ReadField method).SelectedIndex -ne 2 -or (ReadField referenceMode).SelectedIndex -ne 2){
                    throw 'Channel settings lost'
                }
                (ReadField psd).Checked=$false
                (ReadField lockVisible).Checked=$false
                (ReadField channel).SelectedIndex=0
                'PASS shared channel selection, independent analysis settings and disabled sections'
                (ReadField lockVisible).Checked=$true
                if(!$stats.Visible -or !$stats.Rows[0].Visible -or $stats.Columns[2].Visible -or !$stats.Columns[13].Visible){
                    throw 'Single-tone analysis should create its own stats row'
                }
                (ReadField lockVisible).Checked=$false
            }
            foreach($ch in 0,1,2,3){
                (ReadField channel).SelectedIndex=$ch
                (ReadField stats).Checked=$true
            }
            (ReadField channel).SelectedIndex=0
            (ReadField visible).Checked=$true
            (ReadField psd).Checked=$true
            (ReadField method).SelectedIndex=1
            (ReadField frequency).Value=50
            (ReadField lockVisible).Checked=$true
            $window.GetType().GetMethod('ApplySession',36).Invoke($window,@($s,$false))
            WaitAnalysis
            if(!$Baseline){
                foreach($key in 'timePlot','frequencyPlot'){
                    $chart=ReadField $key
                    if(!(ReadField interactive $chart)){throw "No detail source for $key"}
                    $null=PlotRectangle $chart
                    $lane=ReadField detail $chart
                    for($i=0;$i -lt 250 -and (ReadField Running $lane);$i++){
                        [Windows.Forms.Application]::DoEvents()
                        Start-Sleep -Milliseconds 10
                    }
                    if(!(ReadField Ready $lane)){throw "No viewport loaded for $key"}
                }
            }
            foreach($width in 1080,1420){
                $height=if($width -eq 1080){680}else{960}
                $window.Size=[Drawing.Size]::new($width*$scale,$height*$scale)
                [Windows.Forms.Application]::DoEvents()
                $areas=foreach($name in 'timePlot','frequencyPlot','lockPlot'){
                    $plot=ReadField $name
                    $rect=PlotRectangle $plot
                    if(!$Baseline -and ($rect.Height -lt 16 -or $rect.Width -lt 100)){throw "$name $rect"}
                    [int]($rect.Width*$rect.Height)
                }
                "scale $scale width $width plot areas $areas"
                if($Baseline){continue}
                CheckChannelPanel
                $bar=(ReadField start).Parent
                $footer=ReadField help
                foreach($strip in $bar,$footer){
                    $edge=0
                    foreach($child in ($strip.Controls | Where-Object Visible | Sort-Object Left)){
                        if($child.Right -gt $strip.Width -or $child.Left -lt $edge -or $child.Top -lt 0 -or $child.Bottom -gt $strip.Height){
                            throw "Overlapping or clipped control $($child.Text) $($child.Bounds) in $($strip.Size)"
                        }
                        $edge=$child.Right
                    }
                    if($strip -eq $footer -and $edge -gt (ReadField StatusLeft $footer)){throw 'Footer overlaps help'}
                }
                if((ReadField workbench).Bottom -gt $footer.Top -or (ReadField workbench).Top -lt $bar.Bottom){throw 'Workbench overlap'}
                foreach($name in 'timePlot','frequencyPlot','lockPlot'){
                    $chart=ReadField $name
                    $key=ReadField HeaderKey $chart
                    if($key.Bottom -gt $chart.Top -or (PlotRectangle $chart).Top -gt $window.Font.Height){throw "Second header in $name"}
                }
                foreach($check in (ReadField acquisitionChecks)){
                    if($check.Right -gt $check.Parent.Width){throw 'Channel clipped'}
                }
                if($stats.Rows[1].Cells[11].Value -ne '区间' -or $stats.Rows[0].Cells[11].Value -ne '整周期' -or
                   $stats.Rows[1].Cells[4].Value -ne 2 -or $stats.Rows[1].Cells[2].Value -ne '—'){throw 'Interval display'}
                if($stats.Rows[0].Cells[10].Value -ne 'V' -or !$stats.Columns[13].Visible -or
                   [Math]::Abs([double]$stats.Rows[0].Cells[13].Value-1) -gt .000001 -or
                   [Math]::Abs([double]$stats.Rows[0].Cells[12].Value+90) -gt .001 -or
                   [Math]::Abs([double]$stats.Rows[0].Cells[5].Value-50) -gt .000001 -or
                   $stats.Rows[1].Cells[13].Value -ne '—'){throw 'Single-frequency statistics'}
                if($stats.DisplayedRowCount($false) -lt 4){throw "Only $($stats.DisplayedRowCount($false)) statistics rows"}
                if($stats.GetCellDisplayRectangle(10,0,$true).Width -le 0){throw 'Unit outside viewport'}
            }
            if($Baseline){continue}
            $null=$recommend.Invoke($window,$callArgs)
            if($callArgs[0] -le 0 -or $callArgs[1] -lt .64 -or (ReadField rate).Text -ne '50000' -or
               (ReadField seconds).Value -ne 5){throw 'Advice modified sampling inputs or missed the target'}
            $old=ReadField lastLock
            $auto=ReadField automatic
            $actual=ReadField effective
            $resolution=ReadField resolution
            if(!$auto[$resolution].Checked -or $actual[$resolution].Text -notmatch 'Hz'){throw 'No effective spacing'}
            $auto[$resolution].Checked=$false
            $resolution.Text='0.75'
            $window.GetType().GetMethod('CommitResolution',36).Invoke($window,@())
            $auto[$resolution].Checked=$true
            $auto[$resolution].Checked=$false
            if($resolution.Text -ne '0.75'){throw 'Manual value lost'}
            WaitAnalysis
            if(![Object]::ReferenceEquals($old,(ReadField lastLock))){throw 'Unrelated tone recomputed'}
            $data=ReadField displayedData
            (ReadField frequency).Value=50.05
            WaitAnalysis
            if(![Object]::ReferenceEquals($data,(ReadField displayedData))){throw 'Unrelated spectrum recomputed'}
            (ReadField from).Value=1
            (ReadField to).Value=4
            (ReadField to).Value=3
            WaitAnalysis
            foreach($kind in 'data','lockin'){
                if((ReadField results)[$kind].Summary.channels[0].sampleCount -ne 4096){throw "$kind stale interval"}
            }
            $rows=(ReadField results)['data'].Summary.channels
            if($rows[0].statisticsScope -ne 'cycle' -or $rows[1].statisticsScope -ne 'interval'){throw 'Stale scope'}
            $files=(ReadField results)['data'].OutputFiles
            $csv=$files | Where-Object {$_ -match 'statistics.csv$'} | Select-Object -First 1
            $exported=Import-Csv -LiteralPath $csv
            if($exported[1].interval_rms -ne 2 -or $exported[1].cycle_rms -or $exported[1].frequency_Hz -or
               $exported[0].selected_samples -ne 4096){throw 'Stale result CSV'}
            $rev=ReadField configurationRevision
            $plot=ReadField frequencyPlot
            $rect=PlotRectangle $plot
            $x=$rect.Left+$rect.Width/2
            $y=$rect.Top+$rect.Height/2
            Gesture $plot OnMouseWheel None $x $y 120
            $view=$plot.GetViewConfiguration()
            if($view.automatic){throw 'Wheel zoom failed'}
            Gesture $plot OnMouseDown Left $x $y
            Gesture $plot OnMouseUp Left $x $y
            Start-Sleep -Milliseconds ([Windows.Forms.SystemInformation]::DoubleClickTime+60)
            [Windows.Forms.Application]::DoEvents()
            if((ReadField mainPlot) -ne 1){throw 'Chart click did not promote'}
            PromotePlot 2
            PromotePlot 0
            $view2=$plot.GetViewConfiguration()
            if($view2.xMinimum -ne $view.xMinimum -or $view2.xMaximum -ne $view.xMaximum){throw 'Viewport changed'}
            $dragRect=PlotRectangle $plot
            $x=$dragRect.Left+10
            $y=$dragRect.Top+4
            Gesture $plot OnMouseDown Left $x $y
            Gesture $plot OnMouseMove Left ($x+40) ($y+18)
            Gesture $plot OnMouseUp Left ($x+40) ($y+18)
            if((ReadField promoteTimer $plot).Enabled){throw 'A drag promoted a thumbnail'}
            $plot.SavePng((Join-Path $s.Directory 'spectrum.png'))
            $png=[Drawing.Image]::FromFile((Join-Path $s.Directory 'spectrum.png'))
            try{if($png.Width -lt 1280 -or $png.Height -lt 620){throw 'Thumbnail exported'}}finally{$png.Dispose()}
            (ReadField linearY).Checked=$true
            (ReadField moreColumns).PerformClick()
            if(!$stats.Columns[1].Visible -or !$stats.Columns[8].Visible){throw 'Details not shown'}
            (ReadField moreColumns).PerformClick()
            if((ReadField configurationRevision) -ne $rev){throw 'Display operation triggered analysis'}
            $legacy='{"analyses":{"data":{"Kind":"data","ChannelSettings":[{"Channel":0,"StatsEnabled":true,"PsdEnabled":true,"SpectrumMode":"points","FftSize":512,"Overlap":0.25}]},"lockin":{"Kind":"lockin","MeasurementChannels":[{"Channel":0,"Enabled":true,"Frequency":50,"Method":"fixed","SegmentSeconds":0.5}]}}}'
            $window.GetType().GetMethod('ApplyAnalysisConfig',36).Invoke($window,@($legacy))
            WaitAnalysis
            if($auto[(ReadField fftSize)].Checked -or $auto[(ReadField overlap)].Checked -or
                $auto[(ReadField segmentTime)].Checked -or (ReadField fftSize).Value -ne 512 -or
                (ReadField segmentTime).Value -ne .5 -or (ReadField overlap).Value -ne 25){throw 'Legacy manual values lost'}
            $auto[(ReadField segmentTime)].Checked=$true
            $auto[(ReadField fftSize)].Checked=$true
            (ReadField channel).SelectedIndex=1
            (ReadField channel).SelectedIndex=0
            if(!$auto[(ReadField fftSize)].Checked){throw 'Channel switch lost automatic mode'}
            $auto[(ReadField fftSize)].Checked=$false
            if((ReadField fftSize).Value -ne 512){throw 'Channel switch lost last manual FFT size'}
            WaitAnalysis
            if($scale -eq 1){
                (ReadField stats).Checked=$false
                WaitAnalysis
                if(!$stats.Rows[0].Visible -or $stats.Rows[0].Cells[3].Value -ne '—' -or
                   $stats.Rows[0].Cells[5].FormattedValue -notmatch '定' -or !$stats.Columns[13].Visible){throw 'Fixed tone-only stats'}
                (ReadField lockVisible).Checked=$false
                WaitAnalysis
                if($stats.Columns[13].Visible -or $stats.Columns[5].Visible -or $stats.Columns[12].Visible){throw 'Stale tone columns'}
                (ReadField stats).Checked=$true
                $configuration=$window.GetType().GetMethod('Configurations',36).Invoke($window,@())
                $configuration['data'].Calibration=$profile
                $serializer=[System.Web.Script.Serialization.JavaScriptSerializer]::new()
                $config=$serializer.Serialize(@{analyses=$configuration})
                $window.GetType().GetMethod('ApplyAnalysisConfig',36).Invoke($window,@($config))
                WaitAnalysis
                if((ReadField calibration) -or (ReadField appliedCalibration)){throw 'Configuration replaced the calibration'}
                $window.GetType().GetMethod('ApplyCalibration',36).Invoke($window,@($profile))
                WaitAnalysis
                if([Math]::Abs([double]$stats.Rows[0].Cells[2].Value-50.01) -gt .0001 -or
                   [Math]::Abs([double]$stats.Rows[0].Cells[9].Value-1.1) -gt .0001){throw 'Stale calibration result'}
                'PASS tone-only rows, fixed target, hidden columns, calibration reanalysis'
                $configs=$window.GetType().GetMethod('Configurations',36).Invoke($window,@())
                $folder=Join-Path $dir.FullName 'snapshot'
                $token=[Threading.CancellationToken]::None
                $null=[Ni9239.ExperimentSave]::Save($s,'csv',$folder,$configs,$null,$null,$null,$token,$null,$null)
                $open=[Ni9239.ExperimentSave].GetMethod('Open',40)
                $restore=$window.GetType().GetMethod('OpenRecord',36)
                $update=$window.GetType().GetMethod('ApplyCalibration',36)
                $update.Invoke($window,(,[object]$null))
                WaitAnalysis
                $restore.Invoke($window,@($open.Invoke($null,@([string]$folder,$token))))
                WaitAnalysis
                if((ReadField calibration) -or !(ReadField appliedCalibration) -or (ReadField dirty) -or
                   [Math]::Abs([double]$stats.Rows[0].Cells[9].Value-1.1) -gt .0001){throw 'Record snapshot restore'}
                $window.GetType().GetMethod('ClearCurrent',36).Invoke($window,@($true))
                $window.GetType().GetMethod('ApplySession',36).Invoke($window,@($s,$true))
                WaitAnalysis
                if((ReadField appliedCalibration) -or [Math]::Abs([double]$stats.Rows[0].Cells[9].Value-1) -gt .0001){
                    throw 'Record calibration leaked into new samples'
                }
                $restore.Invoke($window,@($open.Invoke($null,@([string]$folder,$token))))
                WaitAnalysis
                $update.Invoke($window,@($profile))
                WaitAnalysis
                if([Math]::Abs([double]$stats.Rows[0].Cells[9].Value-1.1) -gt .0001){throw 'Stacked gain'}
                $configs['data'].Calibration=$configs['lockin'].Calibration=$null
                $other=Join-Path $dir.FullName 'uncalibrated'
                $null=[Ni9239.ExperimentSave]::Save($s,'bin',$other,$configs,$null,$null,$null,$token,$null,$null)
                $restore.Invoke($window,@($open.Invoke($null,@([string]$other,$token))))
                WaitAnalysis
                if(!(ReadField calibration) -or (ReadField appliedCalibration) -or
                   [Math]::Abs([double]$stats.Rows[0].Cells[9].Value-1) -gt .0001){throw 'Global profile leaked into record'}
                $update.Invoke($window,@($profile))
                WaitAnalysis
                if([Math]::Abs([double]$stats.Rows[0].Cells[9].Value-1.1) -gt .0001){throw 'Uncalibrated record did not refresh'}
                'PASS restore both calibrated and uncalibrated records, isolate new samples and reapply once'
                (ReadField mode).SelectedIndex=1
                $gen=[long](ReadField generation)
                $queue=$window.GetType().GetMethod('QueueFrame',36)
                $consume=$window.GetType().GetMethod('ConsumeFrame',36)
                $roots=@()
                foreach($cycle in 1,2,3,4){
                    $frame=[Ni9239.ContinuousFrame]::new()
                    $workspace=[Ni9239.ExperimentWorkspace]::new()
                    $frame.GetType().GetField('ViewFiles',36).SetValue($frame,$workspace)
                    $roots+=$workspace.RootDirectory
                    $frame.Cycle=$cycle
                    $frame.Session=$s
                    $queue.Invoke($window,@($frame,$gen))
                    if($cycle -eq 2 -or $cycle -eq 3){$consume.Invoke($window,@())}
                }
                if((Test-Path $roots[0]) -or (Test-Path $roots[1]) -or !(Test-Path $roots[2]) -or !(Test-Path $roots[3])){
                    throw 'Incorrect continuous frame ownership'
                }
                (ReadField mode).SelectedIndex=0
                if((Test-Path $roots[2]) -or (Test-Path $roots[3])){throw 'Stale continuous frame files'}
                'PASS release superseded, displayed and pending continuous view files'
                $cfg='{"Kind":"data","VirtualChannels":[{"Name":"f1","Expression":"ai0*2","Enabled":true}]}'
                $window.GetType().GetMethod('ApplyAnalysisConfig',36).Invoke($window,@($cfg))
                (ReadField channel).SelectedIndex=4
                if(!(ReadField editFunction).Visible -or !(ReadField virtualActive).Checked -or
                   (ReadField channel).Text -ne 'f1'){throw 'Missing function controls'}
                (ReadField lockVisible).Checked=$true
                (ReadField virtualActive).Checked=$false
                if((ReadField channel).Text -ne 'ai0' -or (ReadField tonePanel).Enabled){throw 'Function fallback'}
                (ReadField virtualActive).Checked=$true
                (ReadField channel).SelectedIndex=4
                if(!(ReadField tonePanel).Enabled){throw 'Function settings lost'}
                'PASS function channel editing, fallback and reactivation'
            }
            "PASS layout, mixed statistics, automatic parameters, dependency reuse, switching and export ($scale)"
        }finally{$window.Close();$window.Dispose()}
    }
}finally{
    if($dir.Parent.FullName -eq (Get-Item -LiteralPath $env:TEMP).FullName -and $dir.Name -like 'ni-ui-*'){
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
