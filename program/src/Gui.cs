using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Runtime.InteropServices;

namespace Ni9239
{

internal sealed class EditorCommitFilter : IMessageFilter
    {
        internal Action<IntPtr> Commit;
        public bool PreFilterMessage(ref Message m){if((m.Msg==0x201||m.Msg==0x204)&&Commit!=null)Commit(m.HWnd);return false;}
    }
    public sealed partial class MainWindow : Form
    {
        static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
        static readonly JavaScriptSerializer Json=new JavaScriptSerializer{MaxJsonLength=int.MaxValue};
        readonly object sync=new object();
        readonly Panel workbench=new Panel{Dock=DockStyle.Fill};
        readonly ComboBox devices=Combo(250),mode=Combo(160),coupling=Combo(150),format=Combo(75),channel=Combo(80),filter=Combo(115),referenceMode=Combo(105),lockQuantity=Combo(180);
        readonly TextBox rate=new TextBox{Text="50000",Width=95},resolution=new TextBox{Width=142},channelAlias=new TextBox{Width=130,MaxLength=80},channelUnit=new TextBox{Text="V",Width=85,MaxLength=40};
        readonly NumericUpDown seconds=Number(5,.001m,31536000,3,104),cutoff=Number(1000,.001m,25000,3,110),highCutoff=Number(5000,.001m,25000,3,110),notchQ=Number(30,.01m,10000,2,80),fftSize=Number(4096,64,2147483647,0,108);
        readonly NumericUpDown from=Number(0,0,864000,3,110),to=Number(0,0,864000,3,115);
        readonly CheckBox visible=new CheckBox{Text="启用测量",Checked=false,AutoSize=true,Margin=new Padding(4,25,18,0)};
        readonly ComboBox lockChannel=Combo(90),referenceChannel=Combo(90);
        readonly NumericUpDown frequency=Number(10,1,10000,9,151), tracking=Number(0,0,100,4,118),
            searchWidth=Number(.01m,.000000001m,100,9,129),
            segmentTime=Number(0,0,86400,4,126), toneStart=Number(0,0,31536000,4,124),toneEnd=Number(0,0,31536000,4,124);
        readonly ComboBox searchUnit=Combo(88);
        readonly Label searchRange=new Label{AutoSize=true,ForeColor=Color.FromArgb(45,90,150)};
        static readonly string[] toneModes={"search","fixed","external","power"};
        static readonly string[] toneLabels={"自动寻频","固定频率","外部参考","分段非相干平均"};
        static readonly string[] tonePlots={"convergence","segment","drift","phase"};

        readonly CheckBox lockVisible=new CheckBox{Text="启用",Checked=false,AutoSize=true,Margin=new Padding(3,25,14,0)};
        readonly CheckBox[] acquisitionChecks=new CheckBox[4];bool[] captureMask=new[]{true,true,true,true};
        readonly Label connection=LabelText(),dataStatus=LabelText();
        string captureMessage="",sessionMessage="";
        string CaptureMessage { get{return captureMessage;} set{captureMessage=value;UpdateStatus();} }
        string SessionMessage { set{sessionMessage=value;UpdateStatus();} }
        void UpdateStatus()
        {
            string line=captureMessage;
            if(sessionMessage.Length>0 && sessionMessage!="尚无记录")
                line=(line=="分析已更新" || line=="就绪" || line==""?"":line+"  ·  ")+sessionMessage;
            help.SetStatus(line);
        }
        readonly ComboBox virtualSelector=Combo(75); readonly CheckBox virtualActive=new CheckBox{Text="开启",AutoSize=true}; readonly List<VirtualChannelDefinition> virtualDefinitions=new List<VirtualChannelDefinition>(); Button addFunction,editFunction; Panel statisticsPanel; readonly NumericUpDown frequencyMin=Number(1,0,25000,9,155),frequencyMax=Number(100,.000000001m,25000,9,155);
        readonly SignalPlot timePlot=new SignalPlot(),frequencyPlot=new SignalPlot(),lockPlot=new SignalPlot();
        readonly DataGridView statistics=new DataGridView();
        readonly List<Control> samplingControls=new List<Control>(),dataControls=new List<Control>(),measurementControls=new List<Control>();
        readonly List<Button> idleButtons=new List<Button>();
        readonly ProgressBar progress=new ProgressBar{Dock=DockStyle.Bottom,Height=2};
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=100};
        readonly Dictionary<string,AnalysisResult> results=new Dictionary<string,AnalysisResult>();
        readonly Dictionary<string,AnalysisOptions> pageOptions=new Dictionary<string,AnalysisOptions>();
        readonly EditorCommitFilter commitFilter=new EditorCommitFilter();
        ChannelProcessingOptions[] channelSettings=DefaultChannels();
        MeasurementChannelOptions[] lockSettings=DefaultMeasurements();
        readonly HashSet<string> measurementDirty=new HashSet<string>();readonly Dictionary<string,string> measurementConfiguration=new Dictionary<string,string>();
        Dictionary<string,AnalysisResult> continuousResults=new Dictionary<string,AnalysisResult>();
        IList<AnalysisOptions> planSnapshot;
        SessionInfo lastSession,currentShort,processedShort;AnalysisResult displayedData,lastLock;
        ExperimentWorkspace workspace=new ExperimentWorkspace();
        CancellationTokenSource cancel;CaptureProgress snapshot;ContinuousFrame pendingFrame,displayedFrame;
        Button start,stop,save;
        Button calibrate;
        // New measurements share only the calibration applied in this run.
        CalibrationProfile calibration;
        bool busy,capturing,continuous,closing,suppress,dirty,analyzing,analysisPending,saveAfterAnalysis;
        int activeMode=0,editorChannel,lockEditor,pendingReset=-1;long generation,completed,displayedCycle,configurationRevision;DateTime analysisDue;
        decimal shortSeconds=5,continuousSeconds=5;
        double actualRate;string savedDirectory="",dataConfiguration="",preparedSignature="",processedRoot="",automaticError="";object capturedConfiguration;

        public MainWindow()
        {
            Text="NI9239   ·   测量工作台  3.1.0";Size=new Size(1420,960);MinimumSize=new Size(1080,680);StartPosition=FormStartPosition.CenterScreen;
            Font=new Font("Microsoft YaHei UI",9.5F);BackColor=Color.FromArgb(245,247,250);AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            var sampleBar=BuildSampling();
            BuildData();BuildLock();BuildWorkbench();
            Controls.Add(workbench);Controls.Add(sampleBar);
            help.Attach(this);
            BuildFooter();
            Controls.Add(progress);
            StyleInputs(this);RefreshChannelSelectors();PublishPlan();dataConfiguration=ComputationalDataConfiguration();measurementConfiguration["lockin"]=MeasurementSignature("lockin");UpdateUi();
            commitFilter.Commit=delegate(IntPtr target){if(closing||suppress)return;try{if(resolution.ContainsFocus&&target!=resolution.Handle)CommitResolution();if(fftSize.ContainsFocus){Control clicked=Control.FromHandle(target);if(clicked==null||!fftSize.Contains(clicked))CommitFftSize();}}catch(Exception e){CaptureMessage=e.Message;}};
            Application.AddMessageFilter(commitFilter);timer.Tick+=delegate{RefreshUi();};timer.Start();
            Shown+=delegate{RefreshDevices();UpdateUi();};FormClosing+=OnClosing;FormClosed+=delegate{Application.RemoveMessageFilter(commitFilter);};
        }
        static ComboBox Combo(int width){return new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=width};}
        sealed class CompactNumber : NumericUpDown
        {
            protected override void UpdateEditText()
            {
                base.UpdateEditText();
                if(DecimalPlaces==0 || UserEdit)return;
                string compact=Value.ToString("0."+new string('#',DecimalPlaces),CultureInfo.CurrentCulture);
                if(Text==compact)return;
                ChangingText=true;
                Text=compact;
            }
        }
        static NumericUpDown Number(decimal value,decimal min,decimal max,int decimals,int width){return new CompactNumber{Minimum=min,Maximum=max,Value=value,DecimalPlaces=decimals,Width=width};}
        sealed class StatusLabel : Label
        {
            protected override void OnPaint(PaintEventArgs e)
            {
                if(AutoSize){base.OnPaint(e);return;}
                TextRenderer.DrawText(e.Graphics,Text,Font,ClientRectangle,ForeColor,TextFormatFlags.NoPrefix|
                    TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
            }
        }
        static Label LabelText(){return new StatusLabel{AutoSize=true,ForeColor=Color.FromArgb(100,116,139)};}
        static FlowLayoutPanel Bar(){return new FlowLayoutPanel{Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,WrapContents=true,BackColor=Color.White,Padding=new Padding(14,8,8,7)};}
        Button Button(string text,Action action)
        {
            bool primary=text.StartsWith("开始")||text.StartsWith("计算")||text.StartsWith("应用")||text.StartsWith("保存"),stopping=text.StartsWith("停止");
            Button b=new Button{Text=text,AutoSize=true,MinimumSize=new Size(0,34),FlatStyle=FlatStyle.Flat,BackColor=primary?Color.FromArgb(37,99,235):Color.White,ForeColor=primary?Color.White:stopping?Color.FromArgb(190,45,65):Color.FromArgb(51,65,85),Padding=new Padding(10,3,10,3),Margin=new Padding(0,22,8,0),Cursor=Cursors.Hand,UseVisualStyleBackColor=false};
            b.FlatAppearance.BorderColor=primary?Color.FromArgb(37,99,235):Color.FromArgb(218,225,234);b.Click+=delegate{try{action();}catch(Exception e){Error(e);}};return b;
        }
        void Field(FlowLayoutPanel bar,string title,Control control,List<Control> group)
        {
            int width=Math.Max(control.Width,TextRenderer.MeasureText(title,Font).Width+3);Panel field=new Panel{Size=new Size(width,52),Margin=new Padding(0,0,7,2)};
            field.Controls.Add(new Label{Text=title,AutoSize=false,Size=new Size(width,20),ForeColor=Color.FromArgb(100,116,139)});control.Location=new Point(0,22);control.Width=width;control.AccessibleName=title;field.Controls.Add(control);bar.Controls.Add(field);if(group!=null)group.Add(control);
            if(control is FlowLayoutPanel)help.Bind(field.Controls[0],"用通道和四则运算定义新的信号，先求值再进行各通道的预处理。");
            else help.BindLabel(field.Controls[0],control);
        }
        void Hint(FlowLayoutPanel bar,Label label){if(bar.Controls.Count>0)bar.SetFlowBreak(bar.Controls[bar.Controls.Count-1],true);label.Margin=new Padding(0,2,0,0);bar.Controls.Add(label);bar.SetFlowBreak(label,true);bar.SizeChanged+=delegate{label.MaximumSize=new Size(Math.Max(250,bar.ClientSize.Width-30),0);};}

        Button CompactButton(string text,Action action)
        {
            Button button=Button(text,action);
            button.AutoSize=false;button.MinimumSize=Size.Empty;button.Padding=Padding.Empty;
            return button;
        }
        static int LabelWidth(Control c){return TextRenderer.MeasureText(c.Text,c.Font).Width;}
        static void Place(Control c,int x,int width,int height)
        {
            int h=c is Button?height-10:c.PreferredSize.Height;
            c.SetBounds(x,(height-h)/2,width,h);
        }
        Panel BuildSampling()
        {
            var bar=new Panel{Dock=DockStyle.Top,BackColor=Color.FromArgb(235,242,252)};
            Button sidebar=null;
            sidebar=CompactButton("收起设置",delegate{rail.Visible=!rail.Visible;sidebar.Text=rail.Visible?"收起设置":"展开设置";});
            help.Bind(sidebar,()=>rail.Visible?"收起左侧设置，扩大图窗。":"展开通道、频谱和单频设置。");
            Button refresh=CompactButton("刷新",RefreshDevices);
            idleButtons.Add(refresh);
            connection.ForeColor=Color.FromArgb(71,85,105);
            connection.AutoSize=false;connection.BackColor=Color.FromArgb(248,250,252);
            devices.SelectedIndexChanged+=delegate{if(calibrate!=null)calibrate.Text=ActiveCalibration()==null?"校准":"校准 ✓";};
            devices.DropDownWidth=325;devices.AccessibleName="采集设备";
            mode.Items.AddRange(new object[]{"单次采样","持续采样"});mode.SelectedIndex=0;
            coupling.Items.AddRange(new object[]{"直流 DC","交流 AC · 去直流"});coupling.SelectedIndex=0;
            format.Items.AddRange(new object[]{"csv","bin"});format.SelectedIndex=0;
            mode.AccessibleName="采样模式";rate.AccessibleName="采样率 / S/s";seconds.AccessibleName="时长 / s";format.AccessibleName="保存格式";
            var rateLabel=LabelText();rateLabel.Name="rateLabel";rateLabel.Text="采样率";
            var rateUnit=LabelText();rateUnit.Text="S/s";
            var timeLabel=LabelText();timeLabel.Text="时长";
            var timeUnit=LabelText();timeUnit.Text="s";
            help.BindLabel(rateLabel,rate);help.BindLabel(rateUnit,rate);
            help.BindLabel(timeLabel,seconds);help.BindLabel(timeUnit,seconds);
            bar.Controls.AddRange(new Control[]{sidebar,devices,connection,refresh,mode,rateLabel,rate,rateUnit,timeLabel,seconds,timeUnit});
            samplingControls.AddRange(new Control[]{devices,mode,rate,seconds});
            for(int c=0;c<4;c++)
            {
                int physical=c;
                var check=acquisitionChecks[c]=new CheckBox{Text="ai"+c,Checked=true,AutoSize=true,ForeColor=ChannelColor(c)};
                bar.Controls.Add(check);samplingControls.Add(check);
                check.CheckedChanged+=delegate{CaptureChannelsChanged(physical);};
            }
            FlowLayoutPanel functionBar=Bar();FlowLayoutPanel functions=new FlowLayoutPanel{Width=330,WrapContents=false,Height=32};addFunction=Button("插入函数",delegate{EditFunction(-1);});editFunction=Button("编辑",delegate{EditFunction(virtualSelector.SelectedIndex);});foreach(Button b in new[]{addFunction,editFunction}){b.MinimumSize=new Size(0,27);b.Margin=new Padding(0,0,5,0);b.Padding=new Padding(4,0,4,0);}virtualSelector.Margin=new Padding(0,2,5,0);virtualActive.Margin=new Padding(0,4,5,0);functions.Controls.Add(addFunction);functions.Controls.Add(virtualSelector);functions.Controls.Add(virtualActive);functions.Controls.Add(editFunction);functions.Width=286;Field(functionBar,"函数通道",functions,null);AddSection("函数通道",functionBar,false);virtualSelector.SelectedIndexChanged+=delegate{if(suppress)return;RefreshFunctionFields();};virtualActive.CheckedChanged+=delegate{if(!suppress)ToggleFunction();};RefreshFunctionFields();
            start=CompactButton("开始采样",StartCapture);stop=CompactButton("停止",Stop);
            bar.Controls.Add(start);bar.Controls.Add(stop);
            help.Bind(refresh,"重新查找已连接的 NI 9239 设备。");
            bar.Layout+=delegate{
                int em=bar.Font.Height,h=em+Math.Max(21,em);
                bar.Height=h;
                int width=bar.ClientSize.Width;
                int pad=Math.Max(4,em/2);
                int modeWidth=TextRenderer.MeasureText("持续采样",mode.Font).Width+2*em;
                int fixedWidth=LabelWidth(sidebar)+LabelWidth(refresh)+LabelWidth(start)+LabelWidth(stop)+
                    LabelWidth(rateLabel)+LabelWidth(rateUnit)+LabelWidth(timeLabel)+LabelWidth(timeUnit)+
                    acquisitionChecks.Sum(c=>c.PreferredSize.Width)+modeWidth;
                // Give the device selector the remaining width after reserving both
                // action buttons, the four channels and their gaps.
                int spare=width-fixedWidth-2*pad-6;
                // Four button insets (8 gaps), seven field separations and
                // half a gap after each channel. Start with 5 em per input.
                const int gaps=17;
                int gap=Math.Max(3,Math.Min(em*2/3,(spare-17*em)/gaps));
                int field=Math.Max(4*em,Math.Min(6*em,(spare-7*em-gaps*gap)/2));
                int deviceWidth=Math.Max(1,Math.Min(14*em,spare-2*field-gaps*gap));
                int x=pad;
                Action<Control,int,int> add=(c,w,g)=>{Place(c,x,w,h);x+=w+g;};
                Action<Button> button=b=>add(b,LabelWidth(b)+2*gap,gap);
                button(sidebar);
                devices.SetBounds(x,(h-devices.PreferredHeight)/2,deviceWidth,devices.PreferredHeight);
                connection.Bounds=devices.Bounds;
                x+=deviceWidth+gap;
                button(refresh);
                add(mode,modeWidth,gap);
                add(rateLabel,LabelWidth(rateLabel),2);add(rate,field,1);add(rateUnit,LabelWidth(rateUnit),gap);
                add(timeLabel,LabelWidth(timeLabel),2);add(seconds,field,1);add(timeUnit,LabelWidth(timeUnit),gap);
                foreach(var check in acquisitionChecks)add(check,check.PreferredSize.Width,gap/2);
                x=Math.Max(x,width-pad-LabelWidth(start)-LabelWidth(stop)-5*gap);
                button(start);button(stop);
            };
            mode.SelectedIndexChanged+=delegate{if(suppress)return;int requested=mode.SelectedIndex==1?2:0;ClearCurrent(true);if(activeMode==0)shortSeconds=seconds.Value;else continuousSeconds=seconds.Value;activeMode=requested;seconds.Minimum=.001m;seconds.Maximum=31536000;seconds.Value=requested==2?continuousSeconds:shortSeconds;actualRate=0;PublishPlan();UpdateUi();};
            rate.Leave+=delegate{if(busy)return;actualRate=0;PublishPlan();};seconds.ValueChanged+=delegate{if(!suppress&&!busy){PublishPlan();}};
            format.SelectedIndexChanged+=delegate{if(!suppress && lastSession!=null){dirty=true;UpdateUi();}};
            return bar;
        }
        void BuildFooter()
        {
            save=CompactButton("保存",SaveAll);
            var open=CompactButton("打开",OpenSession);idleButtons.Add(open);
            calibrate=CompactButton("校准",OpenCalibration);
            idleButtons.Add(calibrate);
            help.Bind(calibrate,()=>busy?"当前任务结束后可校准。":
                currentShort!=null && appliedCalibration!=calibration?
                    "当前记录"+(appliedCalibration==null?"未校准":"使用保存时的校准")+"，新采样"+(calibration==null?"未校准。":"使用本次运行的校准。"):
                    "校准会重算当前记录并用于后续采样。重启后新采样默认未校准。");
            ConfigureHelp(open);
            help.Controls.AddRange(new Control[]{open,save,format,calibrate});
            help.Layout+=delegate{
                int em=help.Font.Height,h=em+Math.Max(19,em);
                help.Height=h;
                int gap=Math.Max(5,em/3),x=em/2;
                foreach(var c in new Control[]{open,save,format,calibrate})
                {
                    if(c==format && activeMode==2)continue;
                    int width=c==format?em*4:LabelWidth(c)+em;
                    Place(c,x,width,h);x+=width+gap;
                }
                help.StatusLeft=x+gap;
            };
            help.PerformLayout();
        }
        void BuildData()
        {
            FlowLayoutPanel bar=Bar();
            FillChannelChoices(channel,0,-1);filter.Items.AddRange(new object[]{"不滤波","低通","高通","带通","陷波"});filter.SelectedIndex=0;
            FlowLayoutPanel preprocess=Bar();preprocess.Dock=DockStyle.None;preprocess.Padding=new Padding(0);
            preprocess.Controls.Add(new Label{Text="数据预处理",AutoSize=false,Width=105,Height=48,TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(37,99,235),Font=new Font(Font,FontStyle.Bold),Margin=new Padding(0,0,9,0)});
            Field(preprocess,"通道",channel,dataControls);preprocess.Controls.Add(visible);dataControls.Add(visible);Field(preprocess,"别名",channelAlias,dataControls);Field(preprocess,"单位",channelUnit,dataControls);Field(preprocess,"耦合",coupling,dataControls);Field(preprocess,"滤波",filter,dataControls);preprocess.SetFlowBreak(filter.Parent,true);Field(preprocess,"截止/下限 Hz",cutoff,dataControls);Field(preprocess,"上限 Hz",highCutoff,dataControls);Field(preprocess,"陷波 Q",notchQ,dataControls);
            FlowLayoutPanel spectrum=Bar();spectrum.Dock=DockStyle.None;spectrum.Padding=new Padding(0);
            spectrum.Controls.Add(new Label{Text="频域分析",AutoSize=false,Width=105,Height=48,TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(37,99,235),Font=new Font(Font,FontStyle.Bold),Margin=new Padding(0,0,9,0)});
            AutomaticField(spectrum,"FFT 点数",fftSize,dataControls);AutomaticField(spectrum,"间隔 / Hz",resolution,dataControls);Field(spectrum,"目标频段下限 / Hz",frequencyMin,dataControls);Field(spectrum,"目标频段上限 / Hz",frequencyMax,dataControls);bar.Controls.Add(preprocess);bar.Controls.Add(spectrum);
            AddSwitches(preprocess,spectrum);
            var rangeRow=Bar();
            rangeRow.Dock=DockStyle.None;rangeRow.Margin=rangeRow.Padding=Padding.Empty;
            rangeRow.WrapContents=false;
            preprocess.Controls.Add(rangeRow);
            Field(rangeRow,"分析起点 / s",from,dataControls);
            Field(rangeRow,"分析终点 s（0末尾）",to,dataControls);
            foreach(var box in new[]{from,to})
                help.Bind(box,"所有通道共用，终点填 0 表示末尾。修改后自动重算，单频测量取重叠区间。");
            coupling.SelectedIndexChanged+=delegate{if(!suppress)SaveEditor();};
            foreach(TextBox text in new[]{channelAlias,channelUnit})text.Leave+=delegate { if(suppress)return;SaveEditor();RefreshChannelSelectors();PublishPlan();if(displayedData!=null)RenderData(displayedData,true); };
            help.Bind(channelUnit,"只更改显示和导出单位。默认 V，填 1 表示无量纲，数值换算请用函数通道。");
            foreach(NumericUpDown number in new[]{frequencyMin,frequencyMax})number.Leave+=delegate{if(!suppress)SaveEditor();};
            channel.SelectedIndexChanged+=delegate{if(suppress)return;SaveEditor();LoadChannel(ChosenChannel(channel));};
            filter.SelectedIndexChanged+=delegate{if(suppress)return;SaveEditor();UpdateFilterFields();};
            foreach(NumericUpDown number in new[]{cutoff,highCutoff,notchQ})number.ValueChanged+=delegate{if(!suppress)SaveEditor();};
            visible.CheckedChanged+=delegate{if(suppress)return;SaveEditor();if(displayedData!=null)RenderData(displayedData,true);};
            fftSize.Leave+=delegate{if(!suppress)CommitFftSize();};resolution.Leave+=delegate{if(!suppress)CommitResolution();};
            resolution.KeyDown+=delegate(object sender,KeyEventArgs e){if(e.KeyCode==Keys.Enter){CommitResolution();timePlot.Focus();e.SuppressKeyPress=true;}};
            foreach(NumericUpDown number in new[]{from,to})number.ValueChanged+=delegate{if(!suppress){dataConfiguration=ComputationalDataConfiguration();dirty|=lastSession!=null;RequestAutomaticAnalysis();}};
            statisticsPanel=new Panel{Dock=DockStyle.Bottom,Height=164,BackColor=Color.White,Padding=new Padding(0,5,0,0)};
            AddSection("通道与输入",preprocess,true);AddSection("频谱",spectrum,true);

}

        void ConfigureStatistics()
        {
            statistics.ReadOnly=true;statistics.AllowUserToAddRows=false;statistics.AllowUserToDeleteRows=false;statistics.AllowUserToResizeRows=false;statistics.RowHeadersVisible=false;statistics.BackgroundColor=Color.White;statistics.BorderStyle=BorderStyle.None;statistics.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None;statistics.SelectionMode=DataGridViewSelectionMode.FullRowSelect;
            statistics.EnableHeadersVisualStyles=false;statistics.ColumnHeadersHeight=29;statistics.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.DisableResizing;statistics.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(248,250,252);statistics.ColumnHeadersDefaultCellStyle.ForeColor=Color.FromArgb(100,116,139);statistics.DefaultCellStyle.ForeColor=Color.FromArgb(51,65,85);statistics.DefaultCellStyle.SelectionBackColor=Color.FromArgb(235,242,255);statistics.DefaultCellStyle.SelectionForeColor=Color.FromArgb(30,64,175);statistics.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;statistics.GridColor=Color.FromArgb(237,241,246);statistics.RowTemplate.Height=26;statistics.DefaultCellStyle.Padding=new Padding(1,0,1,0);
            string[] titles={"通道","周期数","频率 / Hz","直流均值","总有效值","单频 / Hz","最小值","最大值","峰峰值","交流等效峰值","单位","范围","相位 / °","单频等效峰值"};
            int[] widths={51,58,76,75,75,76,73,73,73,101,47,57,68,101};
            for(int i=0;i<titles.Length;i++)
            {
                int col=statistics.Columns.Add(titles[i],titles[i]);
                statistics.Columns[col].MinimumWidth=(int)Math.Ceiling(widths[i]*Font.Height/19.0);
                statistics.Columns[col].FillWeight=widths[i];
                statistics.Columns[col].SortMode=DataGridViewColumnSortMode.NotSortable;
            }
            for(int i=1;i<=9;i++)statistics.Columns[i].DefaultCellStyle.Alignment=DataGridViewContentAlignment.MiddleRight;
            foreach(DataGridViewColumn col in statistics.Columns)col.HeaderCell.Style.Alignment=col.DefaultCellStyle.Alignment;
            statistics.AlternatingRowsDefaultCellStyle.BackColor=Color.FromArgb(247,250,254);
            statistics.Columns[11].DisplayIndex=1;
            statistics.Columns[5].DisplayIndex=11;
            statistics.Columns[10].DisplayIndex=13;
            foreach(int i in new[]{5,12,13})
            {
                statistics.Columns[i].DefaultCellStyle.Alignment=DataGridViewContentAlignment.MiddleRight;
                statistics.Columns[i].HeaderCell.Style.Alignment=DataGridViewContentAlignment.MiddleRight;
                statistics.Columns[i].DefaultCellStyle.ForeColor=Color.FromArgb(29,78,180);
            }
            statistics.Columns[11].Tag="整周期优先。周期不可靠时按所选区间计算。";
            var bold=new Font(Font,FontStyle.Bold);statistics.Columns[0].DefaultCellStyle.Font=bold;
            statistics.Disposed+=delegate{bold.Dispose();};
            statistics.ColumnHeadersHeight=Font.Height+6;statistics.RowTemplate.Height=Font.Height+5;
            statistics.CellFormatting+=delegate(object sender,DataGridViewCellFormattingEventArgs e)
            {
                if(e.ColumnIndex<2 || !(e.Value is double))return;
                string prefix=e.ColumnIndex==5 && Convert.ToString(statistics.Rows[e.RowIndex].Cells[5].Tag).StartsWith("固定目标")?"定 ":"";
                int space=statistics.Columns[e.ColumnIndex].Width-e.CellStyle.Padding.Horizontal-6;
                for(int digits=e.ColumnIndex==2||e.ColumnIndex==5?10:8;digits>=2;digits--)
                {
                    double value=(double)e.Value;
                    string text=prefix+value.ToString("G"+digits,Inv);
                    if(digits>2 && TextRenderer.MeasureText(text,e.CellStyle.Font).Width>space)continue;
                    e.Value=text;e.FormattingApplied=true;break;
                }
            };
            statistics.Columns[0].Tag="通道名称和当前滤波方式。";
            statistics.Columns[1].Tag="当前分析区间内用于统计的完整周期数";
            statistics.Columns[2].Tag="在时域估计信号频率，不受频谱频带限制。";
            statistics.Columns[3].Tag="直流均值为处理后信号的平均值。测量原始直流偏置时请选择直流 DC 耦合。";
            statistics.Columns[4].Tag="均方根（RMS），包含直流分量";
            statistics.Columns[5].Tag="单频分析拟合的频率。定表示固定目标频率。";
            statistics.Columns[12].Tag="内部参考以分析区间起点的余弦为零相位，外部参考以参考通道为准。";
            statistics.Columns[13].Tag="仅目标频率分量的交流等效峰值，区别于全信号的交流等效峰值。";
            statistics.Columns[6].Tag="当前统计范围内的最小值。";
            statistics.Columns[7].Tag="当前统计范围内的最大值。";
            statistics.Columns[8].Tag="当前统计范围内最大值与最小值之差。";
            statistics.Columns[9].Tag="全信号去均值后的均方根乘 √2，包含所有交流分量。";
            statistics.Columns[10].Tag="该通道的显示和导出单位，频率单独使用 Hz。";
            for(int c=0;c<4;c++)statistics.Rows.Add("ai"+c,"0","—","—","—","—","—","—","—","—","V","—","—","—");
        }
        void BuildLock()
        {
            FlowLayoutPanel bar=Bar();
            referenceMode.Items.AddRange(toneLabels);referenceMode.SelectedIndex=0;referenceMode.Width=143;
            lockQuantity.Items.AddRange(new object[]{"累计等效峰值","分段等效峰值","频率漂移","相位变化"});lockQuantity.SelectedIndex=0;
            FillChannelChoices(lockChannel,0,-1);FillChannelChoices(referenceChannel,1,0);
            Field(bar,"测量通道",lockChannel,measurementControls);bar.Controls.Add(lockVisible);measurementControls.Add(lockVisible);
            bar.SetFlowBreak(lockVisible,true);
            Field(bar,"测量模式",referenceMode,measurementControls);
            Field(bar,"目标频率 / Hz",frequency,measurementControls);
            Field(bar,"参考通道",referenceChannel,measurementControls);
            searchUnit.Items.AddRange(new object[]{"Hz","ppm"});searchUnit.SelectedIndex=0;
            Field(bar,"搜索半宽",searchWidth,measurementControls);
            Field(bar,"单位",searchUnit,measurementControls);
            Hint(bar,searchRange);
            help.Bind(searchWidth,"半宽应覆盖预期频偏并尽量避开邻频干扰。检出表示带内存在候选分量，无法确认信号来源。");
            help.Bind(searchUnit,"切换单位会换算现有半宽。ppm 表示相对目标频率的百万分比。");
            searchUnit.SelectedIndexChanged+=delegate{
                if(suppress)return;
                decimal width=searchUnit.SelectedIndex==1?searchWidth.Value*1000000m/frequency.Value:
                    searchWidth.Value*frequency.Value/1000000m;
                suppress=true;
                try{SetSearchWidth(searchUnit.SelectedIndex==1,(double)width);}
                finally{suppress=false;}
                SaveMeasurementEditor("lockin");
            };
            Field(bar,"显示曲线",lockQuantity,null);
            bar.SetFlowBreak(lockQuantity.Parent,true);
            Field(bar,"起点 / s",toneStart,measurementControls);
            Field(bar,"终点 s（0末尾）",toneEnd,measurementControls);
            AutomaticField(bar,"分段 / s",segmentTime,measurementControls);
            help.Bind(toneStart,"从记录开始计时。默认从 0 秒开始，可跳过启动过程。");
            help.Bind(toneEnd,"默认用到记录末尾。填写秒数可排除末尾的干扰。");
            AutomaticField(bar,"跟踪窗 / s",tracking,measurementControls);
            segmentTime.Minimum=tracking.Minimum=.000000001m;
            segmentTime.DecimalPlaces=tracking.DecimalPlaces=9;
            frequency.ValueChanged+=delegate{if(!suppress)lockSettings[lockEditor].ExplicitFrequency=true;};
            frequencyMax.ValueChanged+=delegate{if(!suppress)channelSettings[editorChannel].ExplicitBand=true;};
            foreach(var n in new[]{frequency,searchWidth})n.Increment=.001m;
            segmentTime.Increment=tracking.Increment=.1m;
            help.Bind(segmentTime,"每段至少两个周期。自动模式根据有效时长选择段长，段过短会降低单段信噪比。");
            help.Bind(tracking,"手动设置覆盖 2 至 100 周期。相位参考需为清晰的同频正弦。");
            AddSection("精密单频测量",bar,false);
            lockChannel.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");LoadMeasurementEditor("lockin",ChosenChannel(lockChannel));};
            referenceMode.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");UpdateMeasurementFields();};referenceChannel.SelectedIndexChanged+=delegate{if(!suppress)SaveMeasurementEditor("lockin");};
            foreach(NumericUpDown number in new[]{frequency,tracking,segmentTime,searchWidth,toneStart,toneEnd})number.ValueChanged+=delegate{if(!suppress)SaveMeasurementEditor("lockin");};
            lockVisible.CheckedChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");RenderMeasurement("lockin",true);};lockQuantity.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");dirty=lastSession!=null||dirty;PublishPlan();RenderMeasurement("lockin",false);};
        }

        static void StyleInputs(Control parent){foreach(Control c in parent.Controls){ComboBox box=c as ComboBox;if(box!=null){box.FlatStyle=FlatStyle.Flat;box.BackColor=Color.FromArgb(248,250,252);}TextBox text=c as TextBox;if(text!=null&&!text.Multiline){text.BorderStyle=BorderStyle.FixedSingle;text.BackColor=Color.FromArgb(248,250,252);}NumericUpDown n=c as NumericUpDown;if(n!=null){n.BorderStyle=BorderStyle.FixedSingle;n.BackColor=Color.FromArgb(248,250,252);}if(c.HasChildren)StyleInputs(c);}}
        static ChannelProcessingOptions[] DefaultChannels(int count=4){var channels=new ChannelProcessingOptions[count];for(int c=0;c<count;c++)channels[c]=new ChannelProcessingOptions{Channel=c,AutoFft=true,AutoSpacing=true,AutoOverlap=true,Coupling="dc",Alias=ChannelMetadata.Identity(c),Unit="V"};return channels;}
        static MeasurementChannelOptions[] DefaultMeasurements(int count=4){var channels=new MeasurementChannelOptions[count];for(int c=0;c<count;c++)channels[c]=new MeasurementChannelOptions{Channel=c,Diagnose=true,ReferenceChannel=c==0?1:0};return channels;}
        static string ChannelName(int c){return c<4?"ai"+c:"f"+(c-3);}
        static Color ChannelColor(int c){Color[] extra={Color.FromArgb(220,65,100),Color.FromArgb(12,145,150),Color.FromArgb(180,110,30),Color.FromArgb(75,90,195)};return c<4?SignalPlot.Colors[c]:extra[(c-4)%extra.Length];}
        bool[] PhysicalMask(){var result=new bool[4];Array.Copy(captureMask,result,4);return result;}
        void EnsureChannelModel()
        {
            int count=4+virtualDefinitions.Count;var settings=DefaultChannels(count);var locks=DefaultMeasurements(count);for(int c=0;c<Math.Min(count,channelSettings.Length);c++){settings[c]=channelSettings[c];locks[c]=lockSettings[c];}channelSettings=settings;lockSettings=locks;
            if(statistics.Columns.Count>0){while(statistics.Rows.Count<count)statistics.Rows.Add(ChannelName(statistics.Rows.Count),"0","—","—","—","—","—","—","—","—","V","—","—","—");while(statistics.Rows.Count>count)statistics.Rows.RemoveAt(statistics.Rows.Count-1);}
        }
        void RefreshFunctionFields()
        {
            bool old=suppress;suppress=true;try{int selected=virtualSelector.SelectedIndex;virtualSelector.Items.Clear();for(int i=0;i<virtualDefinitions.Count;i++)virtualSelector.Items.Add("f"+(i+1));if(virtualDefinitions.Count>0)virtualSelector.SelectedIndex=Math.Max(0,Math.Min(selected,virtualDefinitions.Count-1));virtualSelector.Visible=virtualActive.Visible=editFunction.Visible=virtualDefinitions.Count>0;virtualActive.Checked=virtualSelector.SelectedIndex>=0&&virtualDefinitions[virtualSelector.SelectedIndex].Enabled;}finally{suppress=old;}
        }
        void EditFunction(int index)
        {
            if(busy)return;CommitEditor();SaveMeasurementEditor("lockin");bool adding=index<0;if(adding){if(virtualDefinitions.Count>=VirtualChannelProgram.MaximumFunctions)throw new ArgumentException("最多支持32个函数通道。");index=virtualDefinitions.Count;}
            var values=new List<VirtualChannelDefinition>(VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray()));if(adding)values.Add(new VirtualChannelDefinition{Enabled=false,Name="f"+(index+1),Expression=ChannelName(FirstEnabled(0))});
            using(var dialog=new VirtualChannelEditor(index,values.ToArray(),PhysicalMask())){if(dialog.ShowDialog(this)!=DialogResult.OK)return;if(adding)virtualDefinitions.Add(dialog.Definition);else virtualDefinitions[index]=dialog.Definition;}
            EnsureChannelModel();SetCaptureMask(PhysicalMask());RefreshFunctionFields();virtualSelector.SelectedIndex=index;RequestAutomaticAnalysis();CaptureMessage=ChannelName(index+4)+" 已更新；所有分析可独立选择此函数通道。";
        }
        void ToggleFunction()
        {
            int index=virtualSelector.SelectedIndex;if(index<0||busy)return;var values=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray());values[index].Enabled=virtualActive.Checked;try{VirtualChannelProgram.Validate(values,PhysicalMask());}catch(Exception e){RefreshFunctionFields();CaptureMessage=e.Message;return;}virtualDefinitions[index]=values[index];SetCaptureMask(PhysicalMask());RequestAutomaticAnalysis();
        }
        static string DisplayChannelName(string name,int c){return String.IsNullOrWhiteSpace(name)||name==ChannelName(c)?ChannelName(c):name+" · "+ChannelName(c);}
        string ChannelLabel(int c){return DisplayChannelName(ChannelMetadata.Name(channelSettings,c),c);}
        sealed class ChannelChoice{internal int Channel;internal string Label;internal ChannelChoice(int channel,string label){Channel=channel;Label=label;}public override string ToString(){return Label;}}
        static int ChosenChannel(ComboBox combo){ChannelChoice item=combo.SelectedItem as ChannelChoice;return item==null?-1:item.Channel;}
        int FirstEnabled(int preferred){if(preferred>=0&&preferred<captureMask.Length&&captureMask[preferred])return preferred;for(int c=0;c<captureMask.Length;c++)if(captureMask[c])return c;return -1;}
        void FillChannelChoices(ComboBox combo,int preferred,int exclude)
        {
            combo.Items.Clear();int selected=-1;for(int c=0;c<captureMask.Length;c++)if(captureMask[c]&&c!=exclude){if(c==preferred)selected=combo.Items.Count;combo.Items.Add(new ChannelChoice(c,ChannelLabel(c)));}combo.DropDownWidth=Math.Max(combo.Width,230);combo.SelectedIndex=combo.Items.Count==0?-1:selected>=0?selected:0;
        }
        static void SelectChannel(ComboBox combo,int physical){for(int i=0;i<combo.Items.Count;i++){ChannelChoice item=combo.Items[i] as ChannelChoice;if(item!=null&&item.Channel==physical){combo.SelectedIndex=i;return;}}if(combo.Items.Count>0)combo.SelectedIndex=0;}
        void RefreshChannelSelectors()
        {
            bool previous=suppress;suppress=true;try{FillChannelChoices(channel,editorChannel,-1);FillChannelChoices(lockChannel,lockEditor,-1);}finally{suppress=previous;}
            LoadChannel(FirstEnabled(editorChannel));LoadMeasurementEditor("lockin",FirstEnabled(lockEditor));UpdateInactiveRows();
        }
        void SetCaptureMask(bool[] value)
        {
            bool[] firstFour=new bool[4];if(value==null)for(int c=0;c<4;c++)firstFour[c]=true;else{if(value.Length<4)throw new ArgumentException("采集通道配置不完整。");Array.Copy(value,firstFour,4);}bool[] physical=SessionIO.NormalizeEnabledChannels(firstFour);EnsureChannelModel();captureMask=new bool[4+virtualDefinitions.Count];Array.Copy(physical,captureMask,4);for(int f=0;f<virtualDefinitions.Count;f++)captureMask[4+f]=virtualDefinitions[f].Enabled;bool previous=suppress;suppress=true;try{for(int c=0;c<4;c++)acquisitionChecks[c].Checked=captureMask[c];}finally{suppress=previous;}RefreshChannelSelectors();
        }
        void CaptureChannelsChanged(int changed)
        {
            if(suppress||busy)return;bool[] selected=new bool[4];bool any=false;for(int c=0;c<4;c++){selected[c]=acquisitionChecks[c].Checked;any|=selected[c];}if(!any){suppress=true;try{acquisitionChecks[changed].Checked=true;}finally{suppress=false;}CaptureMessage="至少需要开启一个采集通道。";return;}
            try{VirtualChannelProgram.Validate(virtualDefinitions.ToArray(),selected);}catch(Exception e){suppress=true;acquisitionChecks[changed].Checked=captureMask[changed];suppress=false;CaptureMessage=e.Message;return;}CommitEditor();SaveMeasurementEditor("lockin");ClearCurrent(true);SetCaptureMask(selected);PublishPlan();UpdateUi();CaptureMessage="采集通道已更新；当前临时记录已清理。关闭通道不采集，也不可配置分析。";
        }
        static readonly int[] toneColumns={5,12,13};
        static bool IsToneColumn(int i){return i==5 || i==12 || i==13;}
        void UpdateInactiveRows()
        {
            for(int c=0;c<captureMask.Length;c++)
            {
                DataGridViewRow row=statistics.Rows[c];
                if(!channelSettings[c].StatsEnabled || !captureMask[c])
                {
                    row.Cells[0].Value=ChannelLabel(c);
                    foreach(DataGridViewCell cell in row.Cells)
                    {
                        if(IsToneColumn(cell.ColumnIndex))continue;
                        cell.Tag=null;
                        if(cell.ColumnIndex>0)cell.Value="—";
                    }
                    row.ErrorText="";
                }
                row.Cells[10].Value=ChannelMetadata.UnitText(ChannelMetadata.Unit(channelSettings,c));
            }
        }

        void RenderToneStatistics(AnalysisResult result)
        {
            object items;
            var summary=result==null?null:AsDictionary(result.Summary);
            string error=summary!=null && summary.ContainsKey("error")?Value(summary,"error"):"";
            foreach(DataGridViewRow display in statistics.Rows)
                foreach(int i in toneColumns)
                {
                    var cell=display.Cells[i];
                    cell.Value="—";cell.Tag=lockSettings[display.Index].Enabled?error:"此通道未启用精密单频测量。";
                    cell.Style.ForeColor=Color.FromArgb(100,116,139);
                }
            if(summary==null || !summary.TryGetValue("channels",out items))return;
            foreach(object item in (System.Collections.IEnumerable)items)
            {
                var row=AsDictionary(item);
                int c=Convert.ToInt32(row["channel"],Inv);
                if(c<0 || c>=lockSettings.Length || !captureMask[c] || !lockSettings[c].Enabled || !Convert.ToBoolean(row["enabled"]))continue;
                var cells=statistics.Rows[c].Cells;
                string method=Value(row,"method"),quality=Value(row,"quality");
                bool fixedHz=method=="fixed",failed=row.ContainsKey("error");
                string note=failed?Value(row,"error"):quality;
                foreach(int i in toneColumns)
                {
                    string key=i==5?(fixedHz?"nominalFrequencyHz":"fitHz"):i==12?"phaseDegrees":"peak";
                    object v;
                    var cell=cells[i];
                    bool available=!failed && row.TryGetValue(key,out v) && v!=null;
                    if(available)cell.Value=row[key];
                    cell.Tag=failed?note:i==12 && method=="power"?"非相干平均没有整体相位。":
                        (i==5 && fixedHz?"固定目标频率，未跟踪频偏。":Convert.ToString(statistics.Columns[i].Tag))+"  "+note;
                    cell.Style.ForeColor=quality=="检出（估计）"?Color.FromArgb(29,78,180):Color.FromArgb(167,87,8);
                }
            }
        }
        void LoadMeasurementEditor(string kind,int physical)
        {
            physical=FirstEnabled(physical);if(physical<0)return;bool previous=suppress;suppress=true;try{MeasurementChannelOptions setting=(lockSettings)[physical];if(kind=="lockin"){lockEditor=physical;SelectChannel(lockChannel,physical);referenceMode.SelectedIndex=Array.IndexOf(toneModes,setting.ReferenceMode=="external"?"external":setting.Method);if(referenceMode.SelectedIndex<0)referenceMode.SelectedIndex=0;FillChannelChoices(referenceChannel,setting.ReferenceChannel,physical);bool available=setting.ReferenceChannel>=0&&setting.ReferenceChannel<captureMask.Length&&captureMask[setting.ReferenceChannel]&&setting.ReferenceChannel!=physical;if(setting.ReferenceMode=="external"&&!available)referenceChannel.SelectedIndex=-1;else if(ChosenChannel(referenceChannel)>=0)setting.ReferenceChannel=ChosenChannel(referenceChannel);
                SetNumber(frequency,setting.Frequency);ToggleEditor(tracking,setting.TrackingSeconds==0);
                ToggleEditor(segmentTime,setting.SegmentSeconds==0);
                SetNumber(tracking,setting.TrackingSeconds>0?setting.TrackingSeconds:setting.ManualTrackingSeconds>0?setting.ManualTrackingSeconds:4/setting.Frequency);
                bool ppm=String.Equals(setting.SearchUnit,"ppm",StringComparison.OrdinalIgnoreCase);
                SetSearchWidth(ppm,ppm?setting.SearchPpm:setting.SearchHz);
                SetNumber(segmentTime,setting.SegmentSeconds>0?setting.SegmentSeconds:setting.ManualSegmentSeconds>0?setting.ManualSegmentSeconds:4/setting.Frequency);SetNumber(toneStart,setting.StartSeconds);
                SetNumber(toneEnd,setting.EndSeconds);
                lockVisible.Checked=setting.Enabled;lockQuantity.SelectedIndex=Math.Max(0,Array.IndexOf(tonePlots,setting.DisplayMode));}
            }finally{suppress=previous;}UpdateMeasurementFields();RenderMeasurement(kind,false);
        }
        void SaveMeasurementEditor(string kind)
        {
            if(suppress)return;int physical=lockEditor;if(!captureMask[physical])return;MeasurementChannelOptions setting=(lockSettings)[physical];if(kind=="lockin"){setting.ReferenceMode=referenceMode.SelectedIndex==2?"external":"internal";if(setting.ReferenceMode=="external"&&referenceChannel.Items.Count==0){bool previous=suppress;suppress=true;referenceMode.SelectedIndex=0;suppress=previous;setting.ReferenceMode="internal";CaptureMessage="外部参考需要另一个已开启的通道，已改为内部参考。";}int reference=ChosenChannel(referenceChannel);if(reference>=0)setting.ReferenceChannel=reference;
                setting.Method=toneModes[Math.Max(0,referenceMode.SelectedIndex)];
                setting.Frequency=(double)frequency.Value;setting.ManualTrackingSeconds=(double)tracking.Value;
                setting.TrackingSeconds=automatic[tracking].Checked?0:setting.ManualTrackingSeconds;
                setting.SearchUnit=searchUnit.Text;
                setting.SearchHz=(double)(searchUnit.SelectedIndex==1?searchWidth.Value*frequency.Value/1000000m:searchWidth.Value);
                setting.SearchPpm=(double)(searchUnit.SelectedIndex==1?searchWidth.Value:searchWidth.Value*1000000m/frequency.Value);
                setting.StartSeconds=(double)toneStart.Value;setting.EndSeconds=(double)toneEnd.Value;
                setting.ManualSegmentSeconds=(double)segmentTime.Value;
                setting.SegmentSeconds=automatic[segmentTime].Checked?0:setting.ManualSegmentSeconds;setting.Diagnose=true;
                setting.Enabled=lockVisible.Checked;setting.DisplayMode=tonePlots[Math.Max(0,lockQuantity.SelectedIndex)];}

            string configuration=MeasurementSignature(kind),old;if(!measurementConfiguration.TryGetValue(kind,out old)||old!=configuration){measurementConfiguration[kind]=configuration;if(results.ContainsKey(kind))measurementDirty.Add(kind);dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();if(continuous)CaptureMessage="逐通道参数已更新，将从下一采样窗口生效。";}
        }
        void SetSearchWidth(bool ppm,double width)
        {
            searchUnit.SelectedIndex=ppm?1:0;
            searchWidth.DecimalPlaces=ppm?7:9;
            searchWidth.Minimum=ppm?.0000001m:.000000001m;
            searchWidth.Maximum=ppm?10000000000m:10000m;
            searchWidth.Increment=ppm?1m:.001m;
            SetNumber(searchWidth,width);
        }
        void UpdateMeasurementFields()
        {
            bool on=(!busy||continuous||analyzing)&&lockSettings[lockEditor].Enabled;
            foreach(Control c in new Control[]{referenceMode,frequency,tracking,segmentTime,searchWidth,searchUnit,toneStart,toneEnd})c.Enabled=on;
            int m=referenceMode.SelectedIndex;
            automatic[tracking].Enabled=automatic[segmentTime].Enabled=on;
            referenceChannel.Parent.Visible=m==2;
            tracking.Parent.Visible=m==2;
            toneStart.Parent.Visible=toneEnd.Parent.Visible=segmentTime.Parent.Visible=lockVisible.Checked;
            referenceChannel.Enabled=on&&referenceChannel.Items.Count>0;
            searchWidth.Parent.Visible=searchUnit.Parent.Visible=searchRange.Visible=m==0||m==3;
            decimal hz=searchUnit.SelectedIndex==1?searchWidth.Value*frequency.Value/1000000m:searchWidth.Value;
            searchRange.Text="±"+hz.ToString("0.#########",Inv)+" Hz   ·   ±"+(hz*1000000m/frequency.Value).ToString("0.#######",Inv)+" ppm";

        }
        static T Clone<T>(T value){return Json.Deserialize<T>(Json.Serialize(value));}
        string CouplingMode(){return "dc";}
        void LoadChannel(int index)
        {
            index=FirstEnabled(index);if(index<0)return;suppress=true;try{editorChannel=index;ChannelProcessingOptions setting=channelSettings[index];channelAlias.Text=ChannelMetadata.Name(channelSettings,index);channelUnit.Text=ChannelMetadata.Unit(channelSettings,index);SelectChannel(channel,index);filter.SelectedIndex=Math.Max(0,Array.IndexOf(new[]{"none","lowpass","highpass","bandpass","notch"},setting.Filter));SetNumber(cutoff,setting.Cutoff);SetNumber(highCutoff,setting.HighCutoff);SetNumber(notchQ,setting.NotchQ);coupling.SelectedIndex=setting.Coupling=="ac"?1:0;SetNumber(frequencyMin,setting.FrequencyMinimum);SetNumber(frequencyMax,setting.FrequencyMaximum);LoadSpectrum(setting);}finally{suppress=false;}UpdateFilterFields();if(displayedData!=null)RenderData(displayedData,true);
        }
        void SaveEditor()
        {
            if(suppress||!captureMask[editorChannel])return;ChannelProcessingOptions setting=channelSettings[editorChannel];setting.Alias=channelAlias.Text.Trim();setting.Unit=channelUnit.Text.Trim();setting.Filter=new[]{"none","lowpass","highpass","bandpass","notch"}[Math.Max(0,filter.SelectedIndex)];setting.Cutoff=(double)cutoff.Value;setting.HighCutoff=(double)highCutoff.Value;setting.NotchQ=(double)notchQ.Value;SaveSpectrum(setting);setting.Enabled=setting.Filter!="none";setting.Coupling=coupling.SelectedIndex==1?"ac":"dc";if(frequencyMax.Value>frequencyMin.Value){setting.FrequencyMinimum=(double)frequencyMin.Value;setting.FrequencyMaximum=(double)frequencyMax.Value;}else CaptureMessage="上限必须大于下限，当前仍使用上次有效频带。";ParametersChanged();
        }
        void UpdateFilterFields()
        {
            bool editable=!busy||continuous||analyzing;
            coupling.Enabled=filter.Enabled=editable;
            int selected=filter.SelectedIndex;
            cutoff.Parent.Visible=selected>0;
            highCutoff.Parent.Visible=selected==3;
            notchQ.Parent.Visible=selected==4;
            cutoff.Parent.Controls[0].Text=selected==3?"下限 / Hz":selected==4?"中心频率 / Hz":"截止频率 / Hz";
            cutoff.Enabled=highCutoff.Enabled=notchQ.Enabled=editable;
        }
        void CommitResolution(){SaveEditor();} void CommitFftSize(){SaveEditor();} void CommitEditor(){SaveEditor();}

        string ComputationalDataConfiguration(){return StableKey(DataOptions());}
        string MeasurementSignature(string kind){var settings=Clone(lockSettings);foreach(var setting in settings){setting.DisplayMode="";setting.ManualSegmentSeconds=setting.ManualTrackingSeconds=0;}return StableKey(settings);}
        void ParametersChanged(){if(suppress)return;string current=ComputationalDataConfiguration();if(current==dataConfiguration)return;dataConfiguration=current;dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();if(currentShort!=null)dataStatus.Text="正在计算";else dataStatus.Text="等待采样";if(continuous)CaptureMessage="配置已更新，将从下一窗口生效。";}
        AnalysisOptions DataOptions(){AnalysisOptions options=pageOptions.ContainsKey("data")?Clone(pageOptions["data"]):new AnalysisOptions();options.Kind="data";options.Calibration=ActiveCalibration();options.Coupling=CouplingMode();options.StartSeconds=(double)from.Value;options.EndSeconds=(double)to.Value;options.ChannelSettings=Clone(channelSettings);options.VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray());options.StoreTimeSeriesCsv=false;options.Interactive=true;return options;}
        AnalysisOptions MeasurementOptions(string kind)
        {
            AnalysisOptions o=pageOptions.ContainsKey(kind)?Clone(pageOptions[kind]):new AnalysisOptions();o.Kind=kind;o.Calibration=ActiveCalibration();o.Coupling=CouplingMode();
            o.VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray());o.MeasurementChannels=Clone(lockSettings);o.ChannelSettings=Clone(channelSettings);o.StartSeconds=(double)from.Value;o.EndSeconds=(double)to.Value;
            return o;
        }
        void PublishPlan(){if(suppress)return;var plan=new List<AnalysisOptions>{DataOptions(),MeasurementOptions("lockin")};lock(sync)planSnapshot=plan;}
        string ProcessingSignature(){var channels=new List<object>();foreach(ChannelProcessingOptions c in channelSettings)channels.Add(new{c.Channel,c.Enabled,c.Coupling,c.Filter,c.Cutoff,c.HighCutoff,c.NotchQ,c.Alias,c.Unit});return StableKey(new{VirtualChannels=virtualDefinitions,Channels=channels,Calibration=ActiveCalibration()});}
        void RequestAutomaticAnalysis()
        {
            if(suppress||closing)return;ResetActual();UpdateInactiveRows();RenderToneStatistics(null);configurationRevision++;automaticError="";PublishPlan();if(activeMode==0&&currentShort!=null&&currentShort.SampleCount>0){analysisPending=true;analysisDue=DateTime.UtcNow.AddMilliseconds(350);if(analyzing&&cancel!=null)cancel.Cancel();}UpdateUi();
        }

        void RefreshDevices()
        {
            if(busy)return;
            string selected=devices.Text;
            devices.Items.Clear();
            connection.Text="未发现 NI 9239";
            help.Bind(connection,"连接 NI 9239 并安装 NI-DAQmx 后，点击“刷新”。");
            try
            {
                foreach(DeviceInfo info in Acquisition.ListDevices())
                    if(info.Product.IndexOf("9239",StringComparison.OrdinalIgnoreCase)>=0 && info.Channels.Length>=4)
                    {
                        devices.Items.Add(info.Name+"  |  "+info.Product);
                    }
                if(devices.Items.Count>0)devices.SelectedIndex=Math.Max(0,devices.Items.IndexOf(selected));
            }
            catch(Exception e)
            {
                devices.Items.Clear();connection.Text="驱动未就绪";
                help.Bind(connection,"请检查 NI-DAQmx 驱动。"+e.Message);
            }
            devices.Visible=devices.Items.Count>0;connection.Visible=devices.Items.Count==0;
            calibrate.Text=ActiveCalibration()==null?"校准":"校准 ✓";
        }
        void UpdateUi()
        {
            bool editable=!busy||continuous||analyzing;
            foreach(Control c in samplingControls)c.Enabled=!busy;format.Visible=activeMode!=2;format.Enabled=!busy&&activeMode!=2;
            start.Enabled=!busy;stop.Enabled=busy;foreach(Button b in idleButtons)b.Enabled=!busy;calibrate.Text=ActiveCalibration()==null?"校准":"校准 ✓";
            addFunction.Enabled=!busy;editFunction.Enabled=!busy;virtualSelector.Enabled=!busy;virtualActive.Enabled=!busy;
            foreach(Control c in dataControls)c.Enabled=editable;UpdateFilterFields();from.Enabled=to.Enabled=fftSize.Enabled=resolution.Enabled=frequencyMin.Enabled=frequencyMax.Enabled=editable;SyncPanels();
            foreach(Control c in measurementControls)c.Enabled=editable;UpdateMeasurementFields();
            save.Enabled=(!busy||analyzing)&&activeMode!=2;save.BackColor=save.Enabled?Color.FromArgb(37,99,235):Color.FromArgb(232,237,244);save.ForeColor=save.Enabled?Color.White:Color.FromArgb(148,163,184);
            SessionMessage=activeMode==2?"持续采样 · 已完成 "+completed.ToString("N0")+" 轮 · 显示第 "+displayedCycle.ToString("N0")+" 轮 · 保存禁用":lastSession==null?"尚无记录":"单次采样 · "+lastSession.SampleCount.ToString("N0")+" 扫描/通道 · "+(dirty?"未保存":savedDirectory.Length>0?"已保存："+savedDirectory:"已打开记录");
            if(!busy&&lastSession==null&&completed==0)CaptureMessage=activeMode==2?"":"就绪";
        }
        void ClearResults()
        {
            ResetActual();ReleaseDisplayedFrame();
            foreach(AnalysisResult result in results.Values)DeleteResultFiles(result);results.Clear();measurementDirty.Clear();continuousResults.Clear();displayedData=lastLock=null;if(processedRoot.Length>0)workspace.DeleteOutputRoot(processedRoot);processedRoot=preparedSignature="";processedShort=null;DiscardPendingFrame();
            foreach(SignalPlot plot in new[]{timePlot,frequencyPlot,lockPlot})plot.SetCurves(new List<Curve>(),"","","等待采样 / 自动计算");foreach(DataGridViewRow row in statistics.Rows){row.Cells[0].Value=ChannelName(row.Index);row.Cells[1].Value="0";foreach(DataGridViewCell cell in row.Cells){cell.Tag=null;if(cell.ColumnIndex>=2)cell.Value="—";}row.ErrorText="";}UpdateInactiveRows();dataStatus.Text="等待采样";ToneMessage("等待测量");
        }
        void ClearCurrent(bool replace){analysisPending=saveAfterAnalysis=false;configurationRevision++;automaticError="";ClearResults();if(replace){ExperimentWorkspace old=workspace;workspace=new ExperimentWorkspace();old.Dispose();}lastSession=currentShort=null;capturedConfiguration=null;savedDirectory="";dirty=false;lock(sync){snapshot=null;completed=displayedCycle=0;}}
        void DeleteResultFiles(AnalysisResult result){if(result==null||result.OutputFiles==null)return;var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(string file in result.OutputFiles)if(!String.IsNullOrWhiteSpace(file))directories.Add(Path.GetDirectoryName(Path.GetFullPath(file)));foreach(string directory in directories)workspace.DeleteOutputRoot(directory);}
        void Store(string kind,AnalysisResult result){AnalysisResult old;if(results.TryGetValue(kind,out old))DeleteResultFiles(old);results[kind]=result;dirty=true;}
        double RequestedRate(){double value;if(!Double.TryParse(rate.Text,NumberStyles.Float,Inv,out value)||!Finite(value)||value<=0||value>50000)throw new ArgumentException("采样率须大于0且不超过50000 S/s。");return value;}
        sealed class CaptureOutcome { internal SessionInfo Session;internal Exception Error; }
        void StartCapture()
        {
            if(busy)return;CommitEditor();SaveMeasurementEditor("lockin");double requested=RequestedRate();VirtualChannelProgram.Validate(virtualDefinitions.ToArray(),PhysicalMask());if(devices.SelectedItem==null)throw new InvalidOperationException("请连接 NI 9239 并安装驱动。");
            string device=devices.SelectedItem.ToString().Split('|')[0].Trim();ClearCurrent(true);actualRate=0;capturing=true;continuous=activeMode==2;PublishPlan();long runGeneration;lock(sync)runGeneration=generation;
            CaptureOptions options=new CaptureOptions{Mode="short",Device=device,Rate=requested,Seconds=(double)seconds.Value,Format="bin",Coupling=CouplingMode(),EnabledChannels=PhysicalMask()};
            capturedConfiguration=new{Mode=continuous?"continuous":options.Mode,Device=device,RequestedRateHz=requested,Seconds=options.Seconds,Coupling=options.Coupling,EnabledChannels=PhysicalMask(),VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray()),RawData="physical channel input"};
            if(continuous)
            {
                Work(delegate(CancellationToken token){try{ContinuousCapture.Run(options,delegate{lock(sync)return planSnapshot;},token,delegate(CaptureProgress p){lock(sync){if(generation==runGeneration)snapshot=p;}},frame=>QueueFrame(frame,runGeneration));}catch(OperationCanceledException){if(!token.IsCancellationRequested)throw;}return null;},delegate(object value){CaptureMessage="持续采样已停止 · 可缩放最后一轮波形 · 保存禁用";});
            }
            else
            {
                string output=workspace.CreateOutputRoot("capture");options.OutputDirectory=output;
                Work(delegate(CancellationToken token){CaptureOutcome outcome=new CaptureOutcome();try{outcome.Session=Acquisition.Run(options,token,delegate(CaptureProgress p){lock(sync)snapshot=p;},null);}catch(Exception e){outcome.Error=e;foreach(string path in Directory.GetFiles(output,"session.json",SearchOption.AllDirectories))try{outcome.Session=SessionIO.Load(path,CancellationToken.None);break;}catch{}}return outcome;},delegate(object value){CaptureOutcome outcome=(CaptureOutcome)value;if(outcome.Session!=null){ApplySession(outcome.Session,true);if(activeMode==0&&outcome.Session.SampleCount>0)RequestAutomaticAnalysis();}if(outcome.Error!=null)Error(outcome.Error);});
            }
        }
        void ApplySession(SessionInfo session,bool unsaved)
        {
            lastSession=session;currentShort=session;actualRate=session.Rate;dirty=unsaved;
            appliedCalibration=calibration;
            if(!unsaved)foreach(ChannelDescriptor description in ChannelMetadata.Normalize(session)){if(description.Channel<channelSettings.Length){channelSettings[description.Channel].Alias=description.Alias;channelSettings[description.Channel].Unit=description.Unit;}}
            SetCaptureMask(session.EnabledChannels);dataConfiguration=ComputationalDataConfiguration();measurementConfiguration["lockin"]=MeasurementSignature("lockin");RequestAutomaticAnalysis();UpdateUi();
        }
        sealed class AutomaticOutcome
        {
            internal SessionInfo Processed;internal string PreparedRoot,Signature,Error;internal long Revision;
            internal readonly Dictionary<string,AnalysisResult> Results=new Dictionary<string,AnalysisResult>();
            internal readonly List<string> CreatedRoots=new List<string>();
        }
        // Keys belong to the last accepted revision, never to a pending edit.
        string completedDataKey,completedToneKey;
        long openedRevision=-1;
        // Reflection can change JavaScriptSerializer's member order after a
        // configuration is loaded. Compare canonical values, not JSON order.
        static object OrderedValues(object value)
        {
            var map=value as Dictionary<string,object>;
            if(map!=null)
            {
                var ordered=new SortedDictionary<string,object>(StringComparer.Ordinal);
                foreach(var pair in map)ordered.Add(pair.Key,OrderedValues(pair.Value));
                return ordered;
            }
            var list=value as object[];
            return list==null?value:list.Select(OrderedValues).ToArray();
        }
        static string StableKey(object value)
        {
            return Json.Serialize(OrderedValues(Json.DeserializeObject(Json.Serialize(value))));
        }
        void StartAutomaticAnalysis()
        {
            if(busy||closing||activeMode!=0||currentShort==null||currentShort.SampleCount==0||!analysisPending)return;
            analysisPending=false;long revision=configurationRevision;SessionInfo source=currentShort;string signature=ProcessingSignature();
            AnalysisOptions data=DataOptions(),lockin=MeasurementOptions("lockin");
            if(!saveAfterAnalysis && data.Calibration==null && !data.ChannelSettings.Any(c=>c.HasAnalysis||c.Coupling=="ac"||c.Enabled) && !lockin.MeasurementChannels.Any(c=>c.Enabled) && !data.VirtualChannels.Any(v=>v.Enabled)){ClearResults();UpdateUi();CaptureMessage="记录已就绪 · 可直接保存或勾选分析项目。";return;}
            SessionInfo reusable=processedShort!=null&&preparedSignature==signature?processedShort:null;string reusableRoot=processedRoot;
            AutomaticOutcome outcome=new AutomaticOutcome{Revision=revision,Signature=signature};
            if(reusable==null){outcome.PreparedRoot=workspace.CreateOutputRoot("processed");outcome.CreatedRoots.Add(outcome.PreparedRoot);}else outcome.PreparedRoot=reusableRoot;
            string dataKey=StableKey(data);
            string toneKey=StableKey(new{lockin.StartSeconds,lockin.EndSeconds,lockin.MaxAnalysisSeconds,
                lockin.MaxPlotPoints,Settings=MeasurementSignature("lockin")});
            var directories=new Dictionary<string,string>();
            foreach(string kind in new[]{"data","lockin"})
            {
                bool unchanged=kind=="data"?dataKey==completedDataKey:toneKey==completedToneKey;
                if(reusable!=null && unchanged && results.ContainsKey(kind))
                {
                    outcome.Results[kind]=results[kind];
                    continue;
                }
                string directory=workspace.CreateOutputRoot(kind);
                directories[kind]=directory;outcome.CreatedRoots.Add(directory);
            }
            analyzing=true;progress.Style=ProgressBarStyle.Marquee;CaptureMessage="正在自动处理采样数据并更新已启用分析……";
            Work(delegate(CancellationToken token){
                try{
                    outcome.Processed=reusable??SignalProcessing.Prepare(source,data,outcome.PreparedRoot,token);
                    if(reusable==null&&!Path.GetFullPath(outcome.Processed.Directory).StartsWith(Path.GetFullPath(outcome.PreparedRoot)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&!String.Equals(outcome.Processed.Directory,outcome.PreparedRoot,StringComparison.OrdinalIgnoreCase)){workspace.DeleteOutputRoot(outcome.PreparedRoot);outcome.CreatedRoots.Remove(outcome.PreparedRoot);outcome.PreparedRoot="";}
                    foreach(AnalysisOptions options in new[]{data,lockin}){token.ThrowIfCancellationRequested();if(outcome.Results.ContainsKey(options.Kind))continue;if(options==data?!data.ChannelSettings.Any(c=>c.HasAnalysis):!lockin.MeasurementChannels.Any(c=>c.Enabled)){workspace.DeleteOutputRoot(directories[options.Kind]);outcome.CreatedRoots.Remove(directories[options.Kind]);outcome.Results[options.Kind]=new AnalysisResult{Kind=options.Kind,Summary=new Dictionary<string,object>()};continue;}outcome.Results[options.Kind]=AnalysisEngine.Run(outcome.Processed,options,directories[options.Kind],token);}
                    token.ThrowIfCancellationRequested();return outcome;
                }catch(OperationCanceledException){foreach(string root in outcome.CreatedRoots)workspace.DeleteOutputRoot(root);throw;}
                catch(Exception error){foreach(string root in outcome.CreatedRoots)workspace.DeleteOutputRoot(root);outcome.CreatedRoots.Clear();outcome.Error=error.Message;return outcome;}
            },delegate(object value){
                AutomaticOutcome complete=(AutomaticOutcome)value;
                if(complete.Revision!=configurationRevision){foreach(string root in complete.CreatedRoots)workspace.DeleteOutputRoot(root);analysisPending=true;return;}
                if(complete.Error!=null){ClearResults();automaticError=complete.Error;saveAfterAnalysis=false;CaptureMessage="自动处理失败："+complete.Error;dataStatus.Text=CaptureMessage;ToneMessage(CaptureMessage);return;}
                bool keepData=Object.ReferenceEquals(displayedData,complete.Results["data"]);
                bool keepTone=Object.ReferenceEquals(lastLock,complete.Results["lockin"]);
                foreach(var old in results)
                {
                    AnalysisResult current;
                    if(!complete.Results.TryGetValue(old.Key,out current) || !Object.ReferenceEquals(old.Value,current))
                        DeleteResultFiles(old.Value);
                }
                results.Clear();
                completedDataKey=dataKey;completedToneKey=toneKey;
                if(processedRoot.Length>0&&processedRoot!=complete.PreparedRoot)workspace.DeleteOutputRoot(processedRoot);
                processedShort=complete.Processed;processedRoot=complete.PreparedRoot??"";preparedSignature=complete.Signature;
                foreach(var entry in complete.Results)results[entry.Key]=entry.Value;
                pageOptions["data"]=data;pageOptions["lockin"]=lockin;displayedData=results["data"];lastLock=results["lockin"];
                measurementDirty.Clear();automaticError="";dirty|=configurationRevision!=openedRevision;RenderData(displayedData,keepData);RenderMeasurement("lockin",keepTone);UpdateUi();CaptureMessage="分析已更新";
                if(saveAfterAnalysis){saveAfterAnalysis=false;SaveAll();}
            });
        }

        void RenderCycleRow(DataGridViewRow display,Dictionary<string,object> row)
        {
            string[] keys={"cycleCount","frequencyHz","meanV","rmsV",null,"minV","maxV","peakToPeakV","acEquivalentPeak"};
            bool interval=Value(row,"statisticsScope")=="interval";
            if(interval)keys=new[]{"cycleCount","frequencyHz","intervalMean","intervalRms",null,
                "intervalMin","intervalMax","intervalPeakToPeak","intervalAcEquivalentPeak"};
            display.Cells[11].Value=interval?"区间":Value(row,"statisticsScope")=="cycle"?"整周期":"—";
            display.Cells[11].Style.ForeColor=interval?Color.FromArgb(174,92,12):Color.FromArgb(35,107,97);
            string reason=Value(row,"frequencyReason");
            display.Cells[11].Tag=interval?reason:null;
            if(Value(row,"frequencyMethod")=="sine_fit")reason="短记录正弦拟合";
            else if(Value(row,"frequencyMethod")=="edge_regression")reason="同向边沿插值与周期回归";
            for(int i=0;i<keys.Length;i++)
            {
                if(keys[i]==null)continue;
                var cell=display.Cells[i+1];
                object v;
                bool available=row.TryGetValue(keys[i],out v) && v!=null;
                cell.Value=available?v:"—";
                cell.Tag=reason;
            }
            display.Cells[10].Value=ChannelMetadata.UnitText(ResultUnit(row,Convert.ToInt32(row["channel"],Inv)));
            display.ErrorText="";
        }

        void RenderData(AnalysisResult result,bool preserve)
        {
            displayedData=result;
            var time=new List<Curve>();
            var spectrum=new List<Curve>();
            var units=new HashSet<string>();
            foreach(AnalysisSeries series in result.Series)
            {
                int c=series.Channel;
                if(c<0 || c>=captureMask.Length || !captureMask[c] || !channelSettings[c].HasAnalysis)continue;
                string unit=String.IsNullOrWhiteSpace(series.Unit)?"1":series.Unit;
                units.Add(unit);
                string name=DisplayChannelName(series.Alias,c)+(unit=="1"?"":" / "+unit);
                if(series.Domain=="frequency" && channelSettings[c].PsdEnabled)
                {
                    int skip=logX.Checked && series.X.Length>0 && series.X[0]==0?1:0;
                    var x=logX.Checked?series.X.Skip(skip).Select(Math.Log10).ToArray():series.X;
                    var y=linearY.Checked?series.Y.Skip(skip).Select(db=>Math.Pow(10,db/10)).ToArray():
                        skip==0?series.Y:series.Y.Skip(skip).ToArray();
                    spectrum.Add(new Curve(name,x,y,ChannelColor(c)){Detail=series.Detail,LinearPower=linearY.Checked});
                }
                else if(series.Domain=="time" && channelSettings[c].TimeEnabled)
                    time.Add(new Curve(name,series.X,series.Y,ChannelColor(c)){Detail=series.Detail});
            }
            string shared=units.Count==1?new List<string>(units)[0]:"U（各通道见图例）";
            timePlot.SetCurves(time,"时间 / s","信号 / "+ChannelMetadata.UnitText(shared),"时域 · 各通道处理后"+(activeMode==2?" · 第 "+displayedCycle+" 轮":""),preserve);
            int band=channelSettings[editorChannel].PsdEnabled?editorChannel:Array.FindIndex(channelSettings,c=>c.PsdEnabled && captureMask[c.Channel]);
            if(band<0)band=editorChannel;
            double low=channelSettings[band].FrequencyMinimum,high=channelSettings[band].FrequencyMaximum;frequencyPlot.LogFrequency=logX.Checked;frequencyPlot.SetXRange(logX.Checked?Math.Log10(low>0?low:Math.Min(high/10,1e-6)):low,logX.Checked?Math.Log10(high):high);frequencyPlot.SetCurves(spectrum,logX.Checked?"频率 / Hz（对数）":"频率 / Hz",linearY.Checked?"功率谱密度 / "+shared+"²/Hz":units.Count<=1?"功率谱密度 / dB("+(shared=="1"?"1":shared+"²")+"/Hz)":"功率谱密度 / dB(U²/Hz)","频域 · 各通道处理后",preserve);
            var summary=AsDictionary(result.Summary);object error;if(summary.TryGetValue("error",out error)){foreach(DataGridViewRow row in statistics.Rows){row.Cells[1].Value="0";foreach(DataGridViewCell cell in row.Cells){cell.Tag=null;if(cell.ColumnIndex>=2)cell.Value="—";}row.ErrorText="";}dataStatus.Text="当前窗口分析失败："+Convert.ToString(error,Inv);return;}
            object channels;if(summary.TryGetValue("channels",out channels))foreach(object item in (System.Collections.IEnumerable)channels){var row=AsDictionary(item);int c=Convert.ToInt32(row["channel"],Inv);if(c<0||c>=captureMask.Length||c>=statistics.Rows.Count||!captureMask[c])continue;statistics.Rows[c].Cells[0].Value=ResultChannelName(row,c);statistics.Rows[c].Cells[0].Tag=FilterName(Value(row,"filter"));RenderCycleRow(statistics.Rows[c],row);if(c==band && channelSettings[c].PsdEnabled)ShowBandInfo(row,c);}UpdateInactiveRows();
        }
        string ResultChannelName(Dictionary<string,object> row,int c){object value;return row.TryGetValue("alias",out value)&&!String.IsNullOrWhiteSpace(Convert.ToString(value,Inv))?DisplayChannelName(Convert.ToString(value,Inv),c):ChannelLabel(c);}
        string ResultUnit(Dictionary<string,object> row,int c){object value;return row.TryGetValue("unit",out value)&&!String.IsNullOrWhiteSpace(Convert.ToString(value,Inv))?Convert.ToString(value,Inv):ChannelMetadata.Unit(channelSettings,c);}
        static string FilterName(string name){return name=="lowpass"?"低通":name=="highpass"?"高通":name=="bandpass"?"带通":name=="notch"?"陷波":"不滤波";}

        void RenderMeasurement(string kind,bool preserve)
        {
            AnalysisResult result=lastLock;if(result==null)return;
            if(!analysisPending && !analyzing)RenderToneStatistics(result);
            RenderToneTable(result);
            int selected=lockSettings[lockEditor].Enabled?lockEditor:Array.FindIndex(lockSettings,m=>m.Enabled && captureMask[m.Channel]);
            if(selected<0)selected=lockEditor;
            int index=Math.Max(0,Array.IndexOf(tonePlots,lockSettings[selected].DisplayMode));
            var curves=new List<Curve>();
            string unit=ChannelMetadata.UnitText(ChannelMetadata.Unit(channelSettings,selected));
            string label=Convert.ToString(lockQuantity.Items[index]);
            foreach(var series in result.Series)
            {
                if(series.Channel!=selected || series.Quantity!=tonePlots[index] || !lockSettings[selected].Enabled)continue;
                curves.Add(new Curve(series.Name,series.X,series.Y,ChannelColor(selected),false));
                if(!series.Y.Any(v=>Finite(v)))label+=" · 有效数据不足";
            }
            lockPlot.RightYLabel="";
            lockPlot.SetCurves(curves,"时间 / s",index==3?"相位 / °":index==2?"相对目标频偏 / Hz":"交流等效峰值 / "+unit,
                ChannelName(selected)+" · "+label,preserve);
        }
        void QueueFrame(ContinuousFrame frame,long revision)
        {
            ContinuousFrame unused=frame;
            lock(sync)
            {
                if(generation==revision)
                {
                    unused=pendingFrame;pendingFrame=frame;completed=frame.Cycle;
                }
            }
            if(unused!=null)unused.Dispose();
        }
        void DiscardPendingFrame()
        {
            ContinuousFrame unused;
            lock(sync){generation++;unused=pendingFrame;pendingFrame=null;}
            if(unused!=null)unused.Dispose();
        }
        void ReleaseDisplayedFrame()
        {
            var old=displayedFrame;displayedFrame=null;
            if(old!=null)old.Dispose();
        }
        void ConsumeFrame()
        {
            foreach(SignalPlot plot in new[]{timePlot,frequencyPlot,lockPlot})if(plot.IsInteracting)return;
            ContinuousFrame frame;
            lock(sync){frame=pendingFrame;pendingFrame=null;}
            if(frame==null)return;
            if(closing){frame.Dispose();return;}
            ReleaseDisplayedFrame();displayedFrame=frame;
            continuousResults=frame.Results;displayedCycle=frame.Cycle;actualRate=frame.Session.Rate;
            AnalysisResult result;
            if(frame.Results.TryGetValue("data",out result))RenderData(result,true);
            else if(displayedData!=null)
            {
                displayedData=null;timePlot.SetCurves(null,"","","等待采样");frequencyPlot.SetCurves(null,"","","等待采样");
            }
            if(frame.Results.TryGetValue("lockin",out result)){lastLock=result;RenderMeasurement("lockin",true);}else RenderToneStatistics(null);SessionMessage="持续采样 · 第 "+displayedCycle+" 轮 · "+frame.Session.SampleCount.ToString("N0")+" 扫描/通道 · 窗口 "+frame.CapturedSeconds.ToString("G6",Inv)+" s · 处理 "+frame.ProcessingSeconds.ToString("F3",Inv)+" s · 保存禁用";
        }
        void RefreshUi()
        {
            if(calibrating)return;
            if(activeMode==2)ConsumeFrame();if(analysisPending&&!busy&&DateTime.UtcNow>=analysisDue)StartAutomaticAnalysis();CaptureProgress p;lock(sync)p=snapshot;if(!capturing||p==null)return;if(p.Rate>0&&p.Rate!=actualRate){actualRate=p.Rate;PublishPlan();}
            CaptureMessage=(continuous?(p.State??"").Replace("cycle ","第 ").Replace("/ acquiring","轮 · 采样").Replace("/ processing ","轮 · 处理 ").Replace("data","数据分析"):"采样中")+" · "+p.Samples.ToString("N0")+" 扫描/通道 · 实际 "+p.Rate.ToString("G9",Inv)+" S/s · 临时缓存 "+(p.Bytes/1048576.0).ToString("F1",Inv)+" MiB";
            if(seconds.Value>0)progress.Value=Math.Max(0,Math.Min(100,(int)(p.Elapsed/(double)seconds.Value*100)));
        }
        void Stop(){analysisPending=saveAfterAnalysis=false;if(!busy)return;if(analyzing){preparedSignature="";automaticError="分析已停止，请修改设置重新分析。";}if(!closing&&activeMode==2)ConsumeFrame();DiscardPendingFrame();if(cancel!=null)cancel.Cancel();}
        void Work(Func<CancellationToken,object> work,Action<object> done)
        {
            if(busy)return;bool wasCapture=capturing,wasAnalysis=analyzing;busy=true;UpdateUi();var owner=new CancellationTokenSource();cancel=owner;
            Task.Factory.StartNew(delegate{return work(owner.Token);}).ContinueWith(delegate(Task<object> task){Post(delegate{if(wasCapture)capturing=continuous=false;if(wasAnalysis){analyzing=false;progress.Style=ProgressBarStyle.Blocks;}busy=false;cancel=null;progress.Value=0;UpdateUi();if(closing){owner.Dispose();Close();return;}if(pendingReset>=0){int page=pendingReset;pendingReset=-1;if(task.IsFaulted)System.Diagnostics.Trace.TraceError(task.Exception.ToString());else if(!task.IsCanceled&&wasAnalysis){AutomaticOutcome unused=task.Result as AutomaticOutcome;if(unused!=null)foreach(string root in unused.CreatedRoots)workspace.DeleteOutputRoot(root);}owner.Dispose();ResetPage(page);return;}try{if(task.IsFaulted){Exception e=task.Exception.GetBaseException();if(!(e is OperationCanceledException))Error(e);else CaptureMessage="任务已取消";}else if(!task.IsCanceled)done(task.Result);}catch(Exception e){Error(e);}finally{owner.Dispose();}});});
        }
        void Post(Action action){if(!IsDisposed&&IsHandleCreated)BeginInvoke(action);}
        void ResetCurrentWindow(){if(busy){if(!continuous&&!analyzing)return;pendingReset=0;Stop();CaptureMessage="正在停止并清理缓存，随后重置当前窗口……";return;}ResetPage(0);}
        void ResetPage(int page){ClearResults();pageOptions.Clear();channelSettings=DefaultChannels(captureMask.Length);lockSettings=DefaultMeasurements(captureMask.Length);suppress=true;try{from.Value=to.Value=0;logX.Checked=linearY.Checked=false;foreach(var v in virtualDefinitions)v.Enabled=false;}finally{suppress=false;}SetCaptureMask(PhysicalMask());RefreshFunctionFields();RequestAutomaticAnalysis();}

        void OpenSession()
        {
            if(busy)return;
            using(var dialog=new OpenFileDialog{Filter="测量记录|session.json"})
            {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                string path=dialog.FileName;
                if(ExperimentWorkspace.IsScratchPath(path))throw new InvalidOperationException("请选择正式保存的记录。");
                Work(token=>ExperimentSave.Open(path,token),value=>OpenRecord((ExperimentSave.Record)value));
            }
        }

        void OpenRecord(ExperimentSave.Record record)
        {
            ClearCurrent(true);
            var session=record.Raw;
            var data=record.Data;
            suppress=true;
            try
            {
                activeMode=0;mode.SelectedIndex=0;
                seconds.Minimum=.001m;seconds.Maximum=31536000;
                SetNumber(seconds,session.SampleCount/session.Rate);
                rate.Text=session.RateRequested.ToString("G10",Inv);
                format.SelectedIndex=session.Format=="bin"?1:0;
                SetNumber(from,data.StartSeconds);SetNumber(to,data.EndSeconds);
                pageOptions.Clear();
                pageOptions["data"]=data;pageOptions["lockin"]=record.Tone;
                virtualDefinitions.Clear();
                virtualDefinitions.AddRange(VirtualChannelProgram.CopyDefinitions(data.VirtualChannels));
                channelSettings=DefaultChannels(4+virtualDefinitions.Count);
                lockSettings=DefaultMeasurements(channelSettings.Length);
                foreach(var item in data.ChannelSettings??new ChannelProcessingOptions[0])channelSettings[item.Channel]=Clone(item);
                foreach(var item in record.Tone.MeasurementChannels??new MeasurementChannelOptions[0])lockSettings[item.Channel]=Clone(item);
                EnsureChannelModel();RefreshFunctionFields();
                lastSession=currentShort=session;
                actualRate=session.Rate;
                appliedCalibration=data.Calibration;
            }
            finally{suppress=false;}
            SetCaptureMask(session.EnabledChannels);
            dataConfiguration=ComputationalDataConfiguration();
            measurementConfiguration["lockin"]=MeasurementSignature("lockin");
            RequestAutomaticAnalysis();
            openedRevision=configurationRevision;
        }

        Dictionary<string,AnalysisOptions> Configurations()
        {
            var data=DataOptions();var tone=MeasurementOptions("lockin");
            return new Dictionary<string,AnalysisOptions>{{"data",data},{"lockin",tone}};
        }
        void SaveAll()
        {
            if(activeMode==2||closing)return;if(busy){if(analyzing){saveAfterAnalysis=true;CaptureMessage="自动分析完成后继续保存全部数据与配置。";}return;}
            CommitEditor();SaveMeasurementEditor("lockin");
            if(currentShort!=null&&currentShort.SampleCount>0&&(analysisPending||processedShort==null||preparedSignature!=ProcessingSignature())){saveAfterAnalysis=true;analysisPending=true;StartAutomaticAnalysis();return;}
            if(automaticError.Length>0){CaptureMessage="请修正处理参数后再保存："+automaticError;return;}
            string directory=FolderPicker.Choose(this,savedDirectory.Length>0?savedDirectory:Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"保存原始数据、分析结果与配置 — 选择文件夹");if(directory==null)return;
            SessionInfo session=currentShort;var configs=Configurations();var outputs=new Dictionary<string,AnalysisResult>(results);var images=new Dictionary<string,string>();string figures=workspace.CreateOutputRoot("figures");
            if(session!=null&&session.Mode=="short"){string[] names={"time","spectrum","lockin"};SignalPlot[] plots={timePlot,frequencyPlot,lockPlot};for(int i=0;i<plots.Length;i++)if(plots[i].Curves.Count>0 && (mask&(1<<i))!=0){string file=Path.Combine(figures,names[i]+".png");plots[i].SavePng(file);images[names[i]+".png"]=file;}}
            object configuration=new{sampling=new{Mode="short",RequestedRateHz=RequestedRate(),Seconds=seconds.Value,VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray()),EnabledChannels=PhysicalMask(),SaveFormat=format.Text,Device=devices.Text},sourceSampling=capturedConfiguration,processingBasis="gain and common timebase calibration before functions, coupling and filtering. waveform stores uncorrected physical voltages and device timestamps",selectedChannel=editorChannel,plotViews=new{time=timePlot.GetViewConfiguration(),frequency=frequencyPlot.GetViewConfiguration(),lockin=lockPlot.GetViewConfiguration()}};
            string selectedFormat=format.Text,figuresRoot=figures;
            Work(delegate(CancellationToken token){try{return ExperimentSave.Save(session,selectedFormat,directory,configs,configuration,outputs,images,token,delegate(CaptureProgress p){Post(delegate{SessionMessage=p.State+" · "+(p.Bytes/1048576.0).ToString("F1",Inv)+" MiB";});},files=>(bool)Invoke(new Func<bool>(()=>MessageBox.Show(this,"以下文件已存在，是否覆盖？\r\n"+string.Join("\r\n",files.Select(Path.GetFileName).ToArray()),"确认保存",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes)));}finally{if(figuresRoot!=null)workspace.DeleteOutputRoot(figuresRoot);}},delegate(object value){savedDirectory=(string)value;AdoptSaved(savedDirectory);dirty=false;UpdateUi();CaptureMessage=session==null?"配置已保存。":"原始数据、分析结果与配置已保存。";});
        }

        void AdoptSaved(string directory){if(lastSession!=null&&!File.Exists(Path.Combine(directory,"session.json")))throw new IOException("缺少保存的记录。");}

        void LoadConfig()
        {
            if(busy)return;using(var dialog=new OpenFileDialog{Filter="分析配置 JSON|*.json"}){if(dialog.ShowDialog(this)!=DialogResult.OK)return;ApplyAnalysisConfig(File.ReadAllText(dialog.FileName));}
        }
        void ApplyAnalysisConfig(string configurationText)
        {
                var env=Json.Deserialize<Dictionary<string,object>>(configurationText);if(env.ContainsKey("analyses")){var saved=Json.Deserialize<Dictionary<string,AnalysisOptions>>(Json.Serialize(env["analyses"]));configurationText=Json.Serialize(saved["data"]);}AnalysisOptions options=Json.Deserialize<AnalysisOptions>(configurationText);if(options==null)throw new ArgumentException("空配置。");string kind=(options.Kind??"data").ToLowerInvariant();if(kind!="data"&&kind!="filter"&&kind!="fft"&&kind!="lockin"&&kind!="stats")throw new ArgumentException("不支持此分析类型。");
                string requestedCoupling=SessionIO.NormalizeCoupling(options.Coupling);
                if(options.Calibration!=null)options.Calibration.Validate();
                if(kind=="data"&&options.VirtualChannels!=null){var definitions=VirtualChannelProgram.CopyDefinitions(options.VirtualChannels);VirtualChannelProgram.Validate(definitions,PhysicalMask());ClearResults();virtualDefinitions.Clear();virtualDefinitions.AddRange(definitions);EnsureChannelModel();SetCaptureMask(PhysicalMask());RefreshFunctionFields();}
                suppress=true;try{
                if(env.ContainsKey("analyses")){var saved=Json.Deserialize<Dictionary<string,AnalysisOptions>>(Json.Serialize(env["analyses"]));if(saved.ContainsKey("lockin"))LoadMeasurementConfiguration("lockin",saved["lockin"]);}
                if(kind=="data"){var settings=Clone(channelSettings);if(options.ChannelSettings!=null)foreach(ChannelProcessingOptions c in options.ChannelSettings){if(c==null||c.Channel<0||c.Channel>=settings.Length)throw new ArgumentException("配置包含不存在的通道。");if(captureMask[c.Channel]){ChannelProcessingOptions updated=Clone(c);if(updated.Alias==null)updated.Alias=settings[c.Channel].Alias;if(updated.Unit==null)updated.Unit=settings[c.Channel].Unit;settings[c.Channel]=updated;if(String.IsNullOrWhiteSpace(settings[c.Channel].Coupling))settings[c.Channel].Coupling=requestedCoupling;}}else foreach(var c in settings)c.Coupling=requestedCoupling;channelSettings=settings;SetNumber(from,options.StartSeconds);SetNumber(to,options.EndSeconds);pageOptions["data"]=options;}
                else if(kind=="filter"||kind=="fft"||kind=="stats"){int c=options.Channel;if(c<0||c>=captureMask.Length||!captureMask[c])throw new ArgumentException("该分析通道未开启，不可配置。");ChannelProcessingOptions setting=channelSettings[c];if(kind=="stats")setting.StatsEnabled=true;if(kind=="fft"){setting.PsdEnabled=true;setting.SpectrumMode="points";setting.AutoFft=setting.AutoSpacing=setting.AutoOverlap=false;if(options.ChannelSettings!=null)foreach(var sc in options.ChannelSettings)if(sc.Channel==c){setting.AutoFft=sc.AutoFft;setting.AutoSpacing=sc.AutoSpacing;setting.AutoOverlap=sc.AutoOverlap;setting.ExplicitBand=sc.ExplicitBand;setting.SpectrumMode=sc.SpectrumMode;setting.TargetHz=sc.TargetHz;setting.Overlap=sc.Overlap;setting.FrequencyMinimum=sc.FrequencyMinimum;setting.FrequencyMaximum=sc.FrequencyMaximum;options.FftSize=sc.FftSize;}}if(kind=="filter"){setting.Enabled=true;setting.Filter=options.Filter;setting.Cutoff=options.Cutoff;setting.HighCutoff=options.HighCutoff;setting.NotchQ=options.NotchQ;}setting.FftSize=options.FftSize;setting.Coupling=requestedCoupling;editorChannel=c;}
                else if(kind=="lockin"){LoadMeasurementConfiguration(kind,options);pageOptions[kind]=options;if(results.ContainsKey(kind))measurementDirty.Add(kind);}}finally{suppress=false;}
                RefreshChannelSelectors();dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();
        }
        void LoadMeasurementConfiguration(string kind,AnalysisOptions options)
        {
            MeasurementChannelOptions[] settings=lockSettings;
            if(options.MeasurementChannels!=null){bool[] seen=new bool[captureMask.Length];foreach(MeasurementChannelOptions setting in options.MeasurementChannels){if(setting==null)continue;if(setting.Channel<0||setting.Channel>=captureMask.Length||seen[setting.Channel])throw new ArgumentException("解调通道编号必须存在且不重复。");seen[setting.Channel]=true;if(captureMask[setting.Channel])settings[setting.Channel]=Clone(setting);}}
            else{int c=options.Channel;if(c<0||c>=captureMask.Length||!captureMask[c])throw new ArgumentException("该分析通道未开启，不可配置。");settings[c]=new MeasurementChannelOptions{Enabled=true,Channel=c,ReferenceMode=options.ReferenceMode,ReferenceChannel=options.ReferenceChannel,Frequency=options.Frequency,Tau=options.Tau,ReferencePhaseDegrees=options.ReferencePhaseDegrees,StartSeconds=options.StartSeconds,EndSeconds=options.EndSeconds,SearchFraction=options.SearchFraction};if(kind=="lockin")lockEditor=c;}
            foreach(var setting in settings)setting.Diagnose=true;
        }
        static Dictionary<string,object> AsDictionary(object value){var d=value as Dictionary<string,object>;return d??Json.Deserialize<Dictionary<string,object>>(Json.Serialize(value));}
        static string Value(Dictionary<string,object> values,string key){object value;if(!values.TryGetValue(key,out value)||value==null)return "—";if(value is double||value is float||value is decimal)return Convert.ToDouble(value,Inv).ToString("G12",Inv);return Convert.ToString(value,Inv);}
        static string BriefNumber(Dictionary<string,object> row,string key)
        {
            object v;
            return row.TryGetValue(key,out v)&&v!=null?Convert.ToDouble(v,Inv).ToString("G6",Inv):"—";
        }
        static bool Finite(double value){return !Double.IsNaN(value)&&!Double.IsInfinity(value);}
        static void SetNumber(NumericUpDown number,double value){if(Finite(value))number.Value=(decimal)Math.Max((double)number.Minimum,Math.Min((double)number.Maximum,value));}
        void Error(Exception error){MessageBox.Show(this,error.Message,"NI9239",MessageBoxButtons.OK,MessageBoxIcon.Information);}
        protected override bool ProcessCmdKey(ref Message message,Keys keys)
        {
            try
            {
                if(keys==(Keys.Control|Keys.S)){SaveAll();return true;}
                if(!busy && keys==(Keys.Control|Keys.L)){LoadConfig();return true;}
                if(!busy && keys==(Keys.Control|Keys.J)){SamplingAdvice();return true;}
                if(!busy && keys==(Keys.Control|Keys.Shift|Keys.R))
                {
                    if(MessageBox.Show(this,"重置并关闭各项分析？采样和校准设置会保留。","重置分析",MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes)ResetCurrentWindow();
                    return true;
                }
            }
            catch(Exception e){Error(e);return true;}
            return base.ProcessCmdKey(ref message,keys);
        }
        void OnClosing(object sender,FormClosingEventArgs e){if(busy){e.Cancel=true;closing=true;Stop();CaptureMessage="正在停止并清理磁盘临时数据……";return;}closing=true;timer.Stop();DiscardPendingFrame();ReleaseDisplayedFrame();lock(sync)planSnapshot=null;results.Clear();continuousResults.Clear();displayedData=lastLock=null;try{workspace.Dispose();}catch(Exception error){System.Diagnostics.Trace.TraceError(error.ToString());}}
    }
    public static class Gui
    {
        [DllImport("user32.dll")]static extern bool SetProcessDPIAware();
        [STAThread]public static void Main(){SetProcessDPIAware();Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Application.Run(new MainWindow());}
    }
}
