param([string]$Exe = "$PSScriptRoot/../NI9239.exe")
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Windows.Forms
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path $Exe))
$window=$assembly.CreateInstance('Ni9239.MainWindow')
function ReadField($name,$owner=$window) {
    $owner.GetType().GetField($name,36).GetValue($owner)
}
function ShowOffscreen($form) {
    $form.StartPosition='Manual'
    $form.Location=New-Object Drawing.Point(-9000,-9000)
    $form.ShowInTaskbar=$false
    $form.Show()
    [Windows.Forms.Application]::DoEvents()
}
function HoverAt($point,$time,$pattern) {
    $help.GetType().GetMethod('UpdateAt',36).Invoke($help,@($point,[long]$time))
    if($help.Text -notmatch $pattern){throw "Expected $pattern at $time ms, got [$($help.Text)] at $point"}
}
function Center($control) {
    $control.PointToScreen([Drawing.Point]::new($control.Width/2,$control.Height/2))
}
function CellPoint($grid,$column,$row) {
    $rect=$grid.GetCellDisplayRectangle($column,$row,$true)
    $grid.PointToScreen([Drawing.Point]::new($rect.Left+5,$rect.Top+6))
}
function CheckBindings($parent) {
    foreach($child in $parent.Controls) {
        if($child -is [Windows.Forms.ButtonBase] -or $child -is [Windows.Forms.ComboBox] -or
           $child -is [Windows.Forms.NumericUpDown] -or $child -is [Windows.Forms.TextBox]) {
            if(!(ReadField hints $help).ContainsKey($child)){throw "Missing help for $child"}
        } else { CheckBindings $child }
    }
}
try {
    $window.Size=$window.MinimumSize
    ShowOffscreen $window
    $help=ReadField help
    CheckBindings $window
    if(!(ReadField calibrate).Visible -or $help.Controls.Text -match '更多'){throw 'Calibration button'}
    $stop=ReadField stop
    $save=ReadField save
    $bounds=$help.Bounds
    if($stop.Enabled -or $save.Parent -ne $help -or $save.Bottom -gt $help.Height -or $save.Right -gt (ReadField StatusLeft $help)){throw 'Unexpected layout'}
    HoverAt (Center (ReadField method)) -1200 '^$'
    HoverAt (Center (ReadField method)) -700 '通道配置.*频谱'
    HoverAt (Center (ReadField frequency)) -600 '^$'
    HoverAt (Center (ReadField frequency)) -100 '通道配置.*单频精密测量'
    HoverAt (Center $stop) 0 '^$'
    HoverAt (Center $stop) 499 '^$'
    HoverAt (Center $save) 500 '^$'
    HoverAt (Center $save) 999 '^$'
    HoverAt (Center $save) 1000 '仅保存'
    (ReadField mode).SelectedIndex=1
    if((ReadField format).Visible -or !(ReadField start).Visible){throw 'Continuous toolbar'}
    HoverAt (Center $save) 1032 '持续采样无法保存'
    (ReadField mode).SelectedIndex=0
    if(!(ReadField format).Visible -or (ReadField format).Text -ne 'csv'){throw 'Default CSV selector'}
    HoverAt (Center $stop) 1100 '^$'
    HoverAt (Center $stop) 1600 '没有运行'
    HoverAt (Center $help) 1601 '^$'
    HoverAt (Center (ReadField rate).Parent.Controls['rateLabel']) 1700 '^$'
    HoverAt (Center (ReadField rate).Parent.Controls['rateLabel']) 2200 '采集的点数'
    $window.GetType().GetMethod('OnDeactivate',36).Invoke($window,@([EventArgs]::Empty))
    if($help.Text -or $bounds -ne $help.Bounds){throw 'Help did not clear or layout moved'}
    'PASS 500 ms delay, disabled controls, live updates, captions, deactivation and stable layout'
    (ReadField visible).Checked=$true
    $plot=ReadField timePlot
    $zoom=(ReadField zoomButtons)[0]
    HoverAt (Center $zoom) 2210 '^$'
    HoverAt (Center $zoom) 2710 '单独放大'
    $zoom.PerformClick()
    HoverAt (Center $zoom) 2730 '恢复多图'
    $zoom.PerformClick()
    $view=$plot.Bounds
    HoverAt (Center $plot) 2740 '^$'
    HoverAt (Center $plot) 3240 '滚轮'
    $combo=ReadField channel
    $combo.GetType().GetMethod('OnDropDown',36).Invoke($combo,@([EventArgs]::Empty))
    HoverAt (Center $plot) 3750 '^$'
    $combo.GetType().GetMethod('OnDropDownClosed',36).Invoke($combo,@([EventArgs]::Empty))
    if($plot.Bounds -ne $view){throw 'Plot shifted'}
    'PASS chart header, chart help, drop-down suppression and stable chart size'
    (ReadField visible).Checked=$false
    (ReadField stats).Checked=$true
    $grid=ReadField statistics
    if($grid.ShowCellToolTips -or (ReadField toneTable).ShowCellToolTips){throw 'Floating tooltips enabled'}
    $panelBounds=(ReadField statisticsPanel).Bounds
    HoverAt (CellPoint $grid 4 -1) 4300 '^$'
    HoverAt (CellPoint $grid 4 -1) 4800 '包含直流'
    HoverAt (CellPoint $grid 4 0) 4900 '^$'
    HoverAt (CellPoint $grid 9 0) 5300 '^$'
    HoverAt (CellPoint $grid 9 0) 5799 '^$'
    HoverAt (CellPoint $grid 9 0) 5800 '尚无结果'
    $grid.Rows[0].Cells[9].Value=[Math]::Sqrt(2)
    $grid.Rows[0].Cells[10].Value='mV'
    if($panelBounds -ne (ReadField statisticsPanel).Bounds){throw 'Statistics layout moved'}
    $help.Font=[Drawing.Font]::new($window.Font.FontFamily,14)
    HoverAt (CellPoint $grid 9 0) 5900 '1\.4142135623730951 mV.*去均值'
    $fixed=(ReadField statisticsPanel).Bounds
    HoverAt (Center $help) 6000 '^$'
    if($help.Height -lt $help.Font.Height -or $fixed -ne (ReadField statisticsPanel).Bounds){throw 'Large font layout'}
    'PASS grid precision, units, missing results, cell dwell and large font'
    (ReadField stats).Checked=$false
    (ReadField lockVisible).Checked=$true
    $tone=ReadField toneTable
    $result=[Ni9239.AnalysisResult]::new()
    $metric=[Collections.Generic.Dictionary[string,object]]::new()
    $metric['channel']=0
    $metric['enabled']=$true
    $metric['method']='fixed'
    $metric['unit']='mV'
    $metric['quality']='待确认'
    $metric['peak']=[Math]::Sqrt(2)
    $metric['warning']='有效段数不足。' + ('请延长采样时间。'*10)
    $result.Summary=[Collections.Generic.Dictionary[string,object]]::new()
    $result.Summary['channels']=@($metric)
    $window.GetType().GetField('lastLock',36).SetValue($window,$result)
    $window.GetType().GetMethod('RenderToneTable',36).Invoke($window,@($result))
    CheckBindings $window
    HoverAt (CellPoint $tone 1 0) 6100 '^$'
    HoverAt (CellPoint $tone 1 0) 6600 '显示详情.*有效段数不足'
    HoverAt (CellPoint $tone 1 1) 6700 '^$'
    HoverAt (CellPoint $tone 1 1) 7200 '1\.4142135623730951 mV.*均方根'
    HoverAt (CellPoint $tone 0 2) 7300 '^$'
    HoverAt (CellPoint $tone 0 2) 7800 '至少六个'
    $details=$tone.Parent.Controls['toneDiagnostics']
    $details.PerformClick()
    if($tone.Rows[5].Cells[1].Value -ne $metric['warning']){throw 'Missing full warning'}
    HoverAt (Center $details) 7900 '^$'
    HoverAt (Center $details) 8400 '收起'
    'PASS tone precision, unavailable estimate and diagnostic details'
    $argsEditor=[object[]]::new(3)
    $argsEditor[0]=0
    $argsEditor[1]=[Ni9239.VirtualChannelDefinition[]]@([Ni9239.VirtualChannelDefinition]::new())
    $argsEditor[2]=[bool[]]@($true,$true,$true,$true)
    $editor=$assembly.GetType('Ni9239.VirtualChannelEditor').GetConstructors(36)[0].Invoke($argsEditor)
    try {
        $editor.Size=$editor.MinimumSize
        ShowOffscreen $editor
        $help=ReadField help $editor
        CheckBindings $editor
        $expression=ReadField expression $editor
        $errorLabel=ReadField error $editor
        $errorLabel.Text='Invalid test expression'
        HoverAt (Center $expression) 0 '^$'
        HoverAt (Center $expression) 500 '四则运算'
        if($errorLabel.Text -ne 'Invalid test expression' -or $help.Top -lt $expression.Parent.Bottom -or
           $expression.Height -lt $expression.Font.Height){throw 'Editor layout or validation error'}
        'PASS editor controls, separate validation errors and minimum size'
    } finally {$editor.Dispose()}
} finally {$window.Dispose()}
