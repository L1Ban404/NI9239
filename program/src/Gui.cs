using System;
using System.IO;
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
    internal sealed class WorkspaceTabs : TabControl
    {
        internal WorkspaceTabs(){DrawMode=TabDrawMode.OwnerDrawFixed;SizeMode=TabSizeMode.Fixed;ItemSize=new Size(150,40);SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint,true);}
        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            bool selected=e.Index==SelectedIndex;Rectangle r=e.Bounds;
            using(Brush b=new SolidBrush(selected?Color.White:Color.FromArgb(245,247,250)))e.Graphics.FillRectangle(b,r);
            TextRenderer.DrawText(e.Graphics,TabPages[e.Index].Text,Font,r,!TabPages[e.Index].Enabled?Color.FromArgb(174,183,195):selected?Color.FromArgb(37,99,235):Color.FromArgb(91,104,123),TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
            if(selected)using(Brush b=new SolidBrush(Color.FromArgb(37,99,235)))e.Graphics.FillRectangle(b,r.Left+16,r.Bottom-3,r.Width-32,3);
        }
    }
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
        readonly WorkspaceTabs tabs=new WorkspaceTabs();
        readonly ComboBox devices=Combo(250),mode=Combo(200),coupling=Combo(150),format=Combo(75),channel=Combo(80),filter=Combo(115),referenceMode=Combo(105),lockQuantity=Combo(180),iqQuantity=Combo(180);
        readonly TextBox rate=new TextBox{Text="50000",Width=95},resolution=new TextBox{Width=142},channelAlias=new TextBox{Width=130,MaxLength=80},channelUnit=new TextBox{Text="1",Width=85,MaxLength=40};
        readonly NumericUpDown seconds=Number(5,.001m,31536000,3,150),cutoff=Number(1000,.001m,25000,3,110),highCutoff=Number(5000,.001m,25000,3,110),notchQ=Number(30,.01m,10000,2,80),fftSize=Number(4096,64,1048576,0,108);
        readonly NumericUpDown from=Number(0,0,864000,3,110),to=Number(0,0,864000,3,115);
        readonly CheckBox visible=new CheckBox{Text="启用",Checked=true,AutoSize=true,Margin=new Padding(4,25,18,0)};
        readonly ComboBox lockChannel=Combo(90),referenceChannel=Combo(90),iqChannel=Combo(90);
        readonly NumericUpDown frequency=Number(1000,1,10000,3,115),tau=Number(0,0,10000,3,130),lockPhase=Number(0,-360000,360000,3,110);
        readonly NumericUpDown iqFrequency=Number(1000,.001m,24999.999m,3,110),iqBandwidth=Number(100,.001m,12500,3,110),iqRate=Number(1000,0,50000,3,120),iqPhase=Number(0,-360000,360000,3,115),iqFrom=Number(0,0,864000,3,100),iqTo=Number(0,0,864000,3,115);
        readonly CheckBox lockVisible=new CheckBox{Text="启用",Checked=true,AutoSize=true,Margin=new Padding(3,25,14,0)},iqVisible=new CheckBox{Text="启用",Checked=true,AutoSize=true,Margin=new Padding(3,25,14,0)};
        readonly CheckBox[] acquisitionChecks=new CheckBox[4];bool[] captureMask=new[]{true,true,true,true};
        readonly Label connection=LabelText(),captureStatus=LabelText(),sessionLabel=LabelText(),dataStatus=LabelText();
        readonly ComboBox virtualSelector=Combo(75); readonly CheckBox virtualActive=new CheckBox{Text="开启",AutoSize=true}; readonly List<VirtualChannelDefinition> virtualDefinitions=new List<VirtualChannelDefinition>(); Button addFunction,editFunction; Panel statisticsPanel; readonly NumericUpDown frequencyMin=Number(1,0,25000,3,95),frequencyMax=Number(100,.001m,25000,3,95);
        readonly SignalPlot timePlot=new SignalPlot(),frequencyPlot=new SignalPlot(),lockPlot=new SignalPlot(),iqPlot=new SignalPlot();
        readonly DataGridView statistics=new DataGridView();
        readonly TextBox lockSummary=SummaryBox(),iqSummary=SummaryBox();
        readonly List<Control> samplingControls=new List<Control>(),dataControls=new List<Control>(),measurementControls=new List<Control>();
        readonly List<Button> idleButtons=new List<Button>();
        readonly ProgressBar progress=new ProgressBar{Dock=DockStyle.Bottom,Height=4};
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=100};
        readonly Dictionary<string,AnalysisResult> results=new Dictionary<string,AnalysisResult>();
        readonly Dictionary<string,AnalysisOptions> pageOptions=new Dictionary<string,AnalysisOptions>();
        readonly EditorCommitFilter commitFilter=new EditorCommitFilter();
        ChannelProcessingOptions[] channelSettings=DefaultChannels();
        MeasurementChannelOptions[] lockSettings=DefaultMeasurements(),iqSettings=DefaultMeasurements();
        readonly HashSet<string> measurementDirty=new HashSet<string>();readonly Dictionary<string,string> measurementConfiguration=new Dictionary<string,string>();
        Dictionary<string,AnalysisResult> continuousResults=new Dictionary<string,AnalysisResult>();
        IList<AnalysisOptions> planSnapshot;
        SessionInfo lastSession,currentShort,processedShort;AnalysisResult displayedData,lastLock,lastIq;
        ExperimentWorkspace workspace=new ExperimentWorkspace();
        CancellationTokenSource cancel;CaptureProgress snapshot;ContinuousFrame pendingFrame;
        Button start,stop,save,reset;Control dataSurface;
        bool busy,capturing,continuous,closing,suppress,dirty,analyzing,analysisPending,saveAfterAnalysis;
        int activeMode=2,editorChannel,lockEditor,iqEditor,pendingReset=-1;long generation,completed,displayedCycle,configurationRevision;DateTime analysisDue;
        decimal shortSeconds=5,continuousSeconds=5;
        double actualRate;string savedDirectory="",dataConfiguration="",preparedSignature="",processedRoot="",automaticError="";object capturedConfiguration;

        public MainWindow()
        {
            Text="NI9239";Size=new Size(1420,960);MinimumSize=new Size(1080,800);StartPosition=FormStartPosition.CenterScreen;
            Font=new Font("Microsoft YaHei UI",9.5F);BackColor=Color.FromArgb(245,247,250);AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            FlowLayoutPanel deviceBar=Bar();deviceBar.Padding=new Padding(20,10,20,8);
            deviceBar.Controls.Add(new Label{Text="采集设备",AutoSize=true,Margin=new Padding(0,9,12,0),ForeColor=Color.FromArgb(71,85,105)});
            devices.Margin=new Padding(0,5,14,0);deviceBar.Controls.Add(devices);Button refresh=Button("刷新设备",RefreshDevices);refresh.Margin=new Padding(0,0,16,0);deviceBar.Controls.Add(refresh);idleButtons.Add(refresh);
            connection.Margin=new Padding(0,9,0,0);connection.ForeColor=Color.FromArgb(5,130,102);deviceBar.Controls.Add(connection);samplingControls.Add(devices);
            FlowLayoutPanel sampleBar=BuildSampling();
            tabs.Dock=DockStyle.Fill;BuildData();BuildLock();BuildIq();BuildCoupling();

            FlowLayoutPanel footer=Bar();footer.Dock=DockStyle.Bottom;footer.Padding=new Padding(20,5,12,10);
            sessionLabel.Margin=new Padding(0,0,0,5);footer.Controls.Add(sessionLabel);footer.SetFlowBreak(sessionLabel,true);
            save=Button("保存全部数据与配置",SaveAll);Button open=Button("打开记录",OpenSession),load=Button("加载分析配置",LoadConfig);reset=Button("重置当前窗口",ResetCurrentWindow);
            foreach(Button b in new[]{save,open,load,reset}){b.Margin=new Padding(0,0,8,0);footer.Controls.Add(b);}idleButtons.Add(open);idleButtons.Add(load);
            tips.SetToolTip(reset,"恢复当前窗口默认配置并停止该页衍生计算；耦合历史保留。持续采样中会先停止，顶部采样设置保持不变。");
            Controls.Add(tabs);Controls.Add(sampleBar);Controls.Add(deviceBar);Controls.Add(footer);Controls.Add(progress);
            StyleInputs(this);RefreshChannelSelectors();PublishPlan();dataConfiguration=ComputationalDataConfiguration();measurementConfiguration["lockin"]=MeasurementSignature("lockin");measurementConfiguration["iq"]=MeasurementSignature("iq");UpdateUi();
            commitFilter.Commit=delegate(IntPtr target){if(closing||suppress)return;try{if(resolution.ContainsFocus&&target!=resolution.Handle)CommitResolution();if(fftSize.ContainsFocus){Control clicked=Control.FromHandle(target);if(clicked==null||!fftSize.Contains(clicked))CommitFftSize();}}catch(Exception e){captureStatus.Text=e.Message;}};
            Application.AddMessageFilter(commitFilter);timer.Tick+=delegate{RefreshUi();};timer.Start();
            Shown+=delegate{RefreshDevices();UpdateUi();};FormClosing+=OnClosing;FormClosed+=delegate{Application.RemoveMessageFilter(commitFilter);};
        }
        readonly ToolTip tips=new ToolTip();
        static ComboBox Combo(int width){return new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=width};}
        static NumericUpDown Number(decimal value,decimal min,decimal max,int decimals,int width){return new NumericUpDown{Minimum=min,Maximum=max,Value=value,DecimalPlaces=decimals,Width=width};}
        static Label LabelText(){return new Label{AutoSize=true,ForeColor=Color.FromArgb(100,116,139)};}
        static TextBox SummaryBox(){return new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,BorderStyle=BorderStyle.None,BackColor=Color.White,ForeColor=Color.FromArgb(71,85,105)};}
        static FlowLayoutPanel Bar(){return new FlowLayoutPanel{Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,WrapContents=true,BackColor=Color.White,Padding=new Padding(14,8,8,7)};}
        Button Button(string text,Action action)
        {
            bool primary=text.StartsWith("开始")||text.StartsWith("计算")||text.StartsWith("应用")||text.StartsWith("保存"),stopping=text.StartsWith("停止");
            Button b=new Button{Text=text,AutoSize=true,MinimumSize=new Size(0,34),FlatStyle=FlatStyle.Flat,BackColor=primary?Color.FromArgb(37,99,235):Color.White,ForeColor=primary?Color.White:stopping?Color.FromArgb(190,45,65):Color.FromArgb(51,65,85),Padding=new Padding(10,3,10,3),Margin=new Padding(0,22,8,0),Cursor=Cursors.Hand,UseVisualStyleBackColor=false};
            b.FlatAppearance.BorderColor=primary?Color.FromArgb(37,99,235):Color.FromArgb(218,225,234);b.Click+=delegate{try{action();}catch(Exception e){Error(e);}};return b;
        }
        void Field(FlowLayoutPanel bar,string title,Control control,List<Control> group)
        {
            int width=Math.Max(control.Width,TextRenderer.MeasureText(title,Font).Width+3);Panel field=new Panel{Size=new Size(width,52),Margin=new Padding(0,0,12,3)};
            field.Controls.Add(new Label{Text=title,AutoSize=false,Size=new Size(width,20),ForeColor=Color.FromArgb(100,116,139)});control.Location=new Point(0,22);control.Width=width;control.AccessibleName=title;field.Controls.Add(control);bar.Controls.Add(field);if(group!=null)group.Add(control);
        }
        void Hint(FlowLayoutPanel bar,Label label){if(bar.Controls.Count>0)bar.SetFlowBreak(bar.Controls[bar.Controls.Count-1],true);label.Margin=new Padding(0,2,0,0);bar.Controls.Add(label);bar.SetFlowBreak(label,true);bar.SizeChanged+=delegate{label.MaximumSize=new Size(Math.Max(250,bar.ClientSize.Width-30),0);};}
        TabPage Page(string title){TabPage page=new TabPage(title){Padding=new Padding(12,9,12,10),BackColor=BackColor};tabs.TabPages.Add(page);return page;}
        FlowLayoutPanel BuildSampling()
        {
            FlowLayoutPanel bar=Bar();bar.Padding=new Padding(20,2,12,8);
            mode.Items.AddRange(new object[]{"单次采样","持续采样 · 窗口循环"});mode.SelectedIndex=1;seconds.Maximum=31536000;coupling.Items.AddRange(new object[]{"直流 DC","交流 AC · 去直流"});coupling.SelectedIndex=0;format.Items.AddRange(new object[]{"csv","bin"});format.SelectedIndex=0;
            Field(bar,"采样模式",mode,samplingControls);Field(bar,"采样率 / S/s",rate,samplingControls);Field(bar,"窗口 / 时长 s",seconds,samplingControls);Field(bar,"数据保存格式",format,samplingControls);
            FlowLayoutPanel enabledChannels=new FlowLayoutPanel{Width=265,Height=27,WrapContents=false};for(int c=0;c<4;c++){int physical=c;CheckBox check=new CheckBox{Text="ai"+c,Checked=true,AutoSize=true,ForeColor=ChannelColor(c),Margin=new Padding(0,2,10,0)};acquisitionChecks[c]=check;enabledChannels.Controls.Add(check);check.CheckedChanged+=delegate{CaptureChannelsChanged(physical);};}Field(bar,"采集通道（勾选开启）",enabledChannels,samplingControls);
            FlowLayoutPanel functions=new FlowLayoutPanel{Width=330,WrapContents=false,Height=32};addFunction=Button("插入函数",delegate{EditFunction(-1);});editFunction=Button("编辑",delegate{EditFunction(virtualSelector.SelectedIndex);});foreach(Button b in new[]{addFunction,editFunction}){b.MinimumSize=new Size(0,27);b.Margin=new Padding(0,0,5,0);b.Padding=new Padding(4,0,4,0);}virtualSelector.Margin=new Padding(0,2,5,0);virtualActive.Margin=new Padding(0,4,5,0);functions.Controls.Add(addFunction);functions.Controls.Add(virtualSelector);functions.Controls.Add(virtualActive);functions.Controls.Add(editFunction);Field(bar,"函数通道",functions,null);virtualSelector.SelectedIndexChanged+=delegate{if(suppress)return;RefreshFunctionFields();};virtualActive.CheckedChanged+=delegate{if(!suppress)ToggleFunction();};RefreshFunctionFields();
            start=Button("开始采样",StartCapture);stop=Button("停止当前任务",Stop);bar.Controls.Add(start);bar.Controls.Add(stop);Hint(bar,captureStatus);
            mode.SelectedIndexChanged+=delegate{if(suppress)return;int requested=mode.SelectedIndex==1?2:0;ClearCurrent(true);if(activeMode==0)shortSeconds=seconds.Value;else continuousSeconds=seconds.Value;activeMode=requested;seconds.Minimum=.001m;seconds.Maximum=31536000;seconds.Value=requested==2?continuousSeconds:shortSeconds;actualRate=0;NormalizeAllFft();PublishPlan();UpdateUi();};
            rate.Leave+=delegate{if(busy)return;actualRate=0;NormalizeAllFft();PublishPlan();};seconds.ValueChanged+=delegate{if(!suppress&&!busy){NormalizeAllFft();PublishPlan();}};
            format.SelectedIndexChanged+=delegate{if(!suppress)ParametersChanged();};
            tips.SetToolTip(coupling,"当前通道独立去除完整窗口均值，随后滤波；锁相、IQ、统计和保存均使用处理后电压。");
            return bar;
        }
        void BuildData()
        {
            TabPage page=Page("数据分析");FlowLayoutPanel bar=Bar();bar.FlowDirection=FlowDirection.TopDown;bar.WrapContents=false;bar.Padding=new Padding(10,3,10,3);
            FillChannelChoices(channel,0,-1);filter.Items.AddRange(new object[]{"不滤波","低通","高通","带通","陷波"});filter.SelectedIndex=0;
            FlowLayoutPanel preprocess=Bar();preprocess.Dock=DockStyle.None;preprocess.Padding=new Padding(0);
            preprocess.Controls.Add(new Label{Text="数据预处理",AutoSize=false,Width=105,Height=48,TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(37,99,235),Font=new Font(Font,FontStyle.Bold),Margin=new Padding(0,0,9,0)});
            Field(preprocess,"待处理通道",channel,dataControls);preprocess.Controls.Add(visible);dataControls.Add(visible);Field(preprocess,"别名",channelAlias,dataControls);Field(preprocess,"单位（1=无量纲）",channelUnit,dataControls);Field(preprocess,"输入耦合",coupling,dataControls);Field(preprocess,"处理方法",filter,dataControls);Field(preprocess,"截止/下限 Hz",cutoff,dataControls);Field(preprocess,"上限 Hz",highCutoff,dataControls);Field(preprocess,"陷波 Q",notchQ,dataControls);
            FlowLayoutPanel spectrum=Bar();spectrum.Dock=DockStyle.None;spectrum.Padding=new Padding(0);
            spectrum.Controls.Add(new Label{Text="频域分析",AutoSize=false,Width=105,Height=48,TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(37,99,235),Font=new Font(Font,FontStyle.Bold),Margin=new Padding(0,0,9,0)});
            Field(spectrum,"起点 / s",from,dataControls);Field(spectrum,"终点 s（0末尾）",to,dataControls);Field(spectrum,"FFT 点数",fftSize,dataControls);Field(spectrum,"频率分辨率 / Hz",resolution,dataControls);Field(spectrum,"目标频段下限 / Hz",frequencyMin,dataControls);Field(spectrum,"目标频段上限 / Hz",frequencyMax,dataControls);bar.Controls.Add(preprocess);bar.Controls.Add(spectrum);
            bar.SizeChanged+=delegate{preprocess.MaximumSize=spectrum.MaximumSize=new Size(Math.Max(800,bar.ClientSize.Width-24),0);};
            coupling.SelectedIndexChanged+=delegate{if(!suppress)SaveEditor();};
            foreach(TextBox text in new[]{channelAlias,channelUnit})text.Leave+=delegate { if(suppress)return;SaveEditor();RefreshChannelSelectors();PublishPlan();if(displayedData!=null)RenderData(displayedData,true); };
            tips.SetToolTip(channelUnit,"只设置显示和导出单位，不换算数值；1 或空白表示无量纲。需要换算比例可使用函数通道。");
            foreach(NumericUpDown number in new[]{frequencyMin,frequencyMax})number.Leave+=delegate{if(suppress)return;if(frequencyMax.Value<=frequencyMin.Value){suppress=true;frequencyMax.Value=Math.Min(frequencyMax.Maximum,frequencyMin.Value+1);if(frequencyMax.Value<=frequencyMin.Value)frequencyMin.Value=frequencyMax.Value-1;suppress=false;}SaveEditor();dirty=lastSession!=null||dirty;PublishPlan();if(displayedData!=null)RenderData(displayedData,false);};
            channel.SelectedIndexChanged+=delegate{if(suppress)return;SaveEditor();LoadChannel(ChosenChannel(channel));};
            filter.SelectedIndexChanged+=delegate{if(suppress)return;SaveEditor();UpdateFilterFields();};
            foreach(NumericUpDown number in new[]{cutoff,highCutoff,notchQ})number.ValueChanged+=delegate{if(!suppress)SaveEditor();};
            visible.CheckedChanged+=delegate{if(suppress)return;SaveEditor();if(displayedData!=null)RenderData(displayedData,true);};
            fftSize.Leave+=delegate{if(!suppress)CommitFftSize();};resolution.Leave+=delegate{if(!suppress)CommitResolution();};
            resolution.KeyDown+=delegate(object sender,KeyEventArgs e){if(e.KeyCode==Keys.Enter){CommitResolution();timePlot.Focus();e.SuppressKeyPress=true;}};
            foreach(NumericUpDown number in new[]{from,to})number.ValueChanged+=delegate{if(!suppress){NormalizeAllFft();ParametersChanged();}};
            Panel bottom=statisticsPanel=new Panel{Dock=DockStyle.Bottom,Height=164,BackColor=Color.White,Padding=new Padding(0,5,0,0)};
            dataStatus.Dock=DockStyle.Top;dataStatus.AutoSize=false;dataStatus.Height=24;dataStatus.Padding=new Padding(10,2,0,0);statistics.Dock=DockStyle.Fill;ConfigureStatistics();bottom.Controls.Add(statistics);bottom.Controls.Add(dataStatus);
            SplitContainer plots=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Vertical,SplitterWidth=8,BackColor=BackColor,Width=1200};
            plots.Panel1MinSize=250;plots.Panel2MinSize=250;plots.SplitterDistance=595;plots.Panel1.Controls.Add(timePlot);plots.Panel2.Controls.Add(frequencyPlot);
            bool sized=false;plots.SizeChanged+=delegate{if(!sized&&plots.Width>600){plots.SplitterDistance=(plots.Width-8)/2;sized=true;}};
            dataSurface=new Panel{Dock=DockStyle.Fill};dataSurface.Controls.Add(plots);dataSurface.Controls.Add(bottom);
            page.Controls.Add(dataSurface);page.Controls.Add(bar);

        }

        void ConfigureStatistics()
        {
            statistics.ReadOnly=true;statistics.AllowUserToAddRows=false;statistics.AllowUserToDeleteRows=false;statistics.AllowUserToResizeRows=false;statistics.RowHeadersVisible=false;statistics.BackgroundColor=Color.White;statistics.BorderStyle=BorderStyle.None;statistics.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;statistics.SelectionMode=DataGridViewSelectionMode.FullRowSelect;
            statistics.EnableHeadersVisualStyles=false;statistics.ColumnHeadersHeight=29;statistics.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.DisableResizing;statistics.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(248,250,252);statistics.ColumnHeadersDefaultCellStyle.ForeColor=Color.FromArgb(100,116,139);statistics.DefaultCellStyle.ForeColor=Color.FromArgb(51,65,85);statistics.DefaultCellStyle.SelectionBackColor=Color.FromArgb(235,242,255);statistics.DefaultCellStyle.SelectionForeColor=Color.FromArgb(30,64,175);statistics.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;statistics.GridColor=Color.FromArgb(237,241,246);statistics.RowTemplate.Height=26;statistics.DefaultCellStyle.Padding=new Padding(7,0,0,0);
            foreach(string name in new[]{"通道 / 处理","样本数","均值","有效值 RMS","标准差","最小值","最大值","峰峰值","频率 / Hz","信号单位"})statistics.Columns.Add(name,name);for(int c=0;c<4;c++)statistics.Rows.Add("ai"+c,"0","—","—","—","—","—","—","—","无量纲");
        }
        void BuildLock()
        {
            TabPage page=Page("锁相测量");FlowLayoutPanel bar=Bar();referenceMode.Items.AddRange(new object[]{"internal","external"});referenceMode.SelectedIndex=0;lockQuantity.Items.AddRange(new object[]{"同相 / 正交","有效值 R / 相位"});lockQuantity.SelectedIndex=0;FillChannelChoices(lockChannel,0,-1);FillChannelChoices(referenceChannel,1,0);
            Field(bar,"待配置通道",lockChannel,measurementControls);bar.Controls.Add(lockVisible);measurementControls.Add(lockVisible);Field(bar,"参考方式",referenceMode,measurementControls);Field(bar,"外部参考通道",referenceChannel,measurementControls);Field(bar,"目标频率 Hz",frequency,measurementControls);Field(bar,"每级 τ / s（0自动）",tau,measurementControls);Field(bar,"参考相位 °",lockPhase,measurementControls);Field(bar,"图形显示量",lockQuantity,null);
            Label hint=LabelText();hint.Text="启用后自动计算和绘图 · 输入为共用预处理后的信号 · X/Y/R 为目标频率分量的有效值标度，沿用本通道单位 · 改参自动更新";Hint(bar,hint);MeasurementLayout(page,bar,lockPlot,lockSummary);
            lockChannel.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");LoadMeasurementEditor("lockin",ChosenChannel(lockChannel));};
            referenceMode.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");UpdateMeasurementFields();};referenceChannel.SelectedIndexChanged+=delegate{if(!suppress)SaveMeasurementEditor("lockin");};
            foreach(NumericUpDown number in new[]{frequency,tau,lockPhase})number.ValueChanged+=delegate{if(!suppress)SaveMeasurementEditor("lockin");};
            lockVisible.CheckedChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");RenderMeasurement("lockin",true);};lockQuantity.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("lockin");dirty=lastSession!=null||dirty;PublishPlan();RenderMeasurement("lockin",false);};
        }
        void BuildIq()
        {
            TabPage page=Page("IQ 解调");FlowLayoutPanel bar=Bar();iqQuantity.Items.AddRange(new object[]{"同相 / 正交","峰值包络 / 相位"});iqQuantity.SelectedIndex=0;FillChannelChoices(iqChannel,0,-1);
            Field(bar,"待配置通道",iqChannel,measurementControls);bar.Controls.Add(iqVisible);measurementControls.Add(iqVisible);Field(bar,"载波 Hz",iqFrequency,measurementControls);Field(bar,"低通带宽 Hz",iqBandwidth,measurementControls);Field(bar,"输出 S/s（0自动）",iqRate,measurementControls);Field(bar,"参考相位 °",iqPhase,measurementControls);
            Field(bar,"起点 / s",iqFrom,measurementControls);Field(bar,"终点 s（0末尾）",iqTo,measurementControls);Field(bar,"图形显示量",iqQuantity,null);
            Label hint=LabelText();hint.Text="启用后自动计算和绘图 · 输入为共用预处理后的信号 · I/Q 为峰值标度；包络/√2 为载波等效有效值 · 八阶低通";Hint(bar,hint);MeasurementLayout(page,bar,iqPlot,iqSummary);
            iqChannel.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("iq");LoadMeasurementEditor("iq",ChosenChannel(iqChannel));};foreach(NumericUpDown number in new[]{iqFrequency,iqBandwidth,iqRate,iqPhase,iqFrom,iqTo})number.ValueChanged+=delegate{if(!suppress)SaveMeasurementEditor("iq");};
            iqVisible.CheckedChanged+=delegate{if(suppress)return;SaveMeasurementEditor("iq");RenderMeasurement("iq",true);};iqQuantity.SelectedIndexChanged+=delegate{if(suppress)return;SaveMeasurementEditor("iq");dirty=lastSession!=null||dirty;PublishPlan();RenderMeasurement("iq",false);};
        }
        void MeasurementLayout(TabPage page,Control bar,SignalPlot plot,TextBox summary)
        {
            SplitContainer split=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,SplitterWidth=8,Height=600,BackColor=BackColor};split.Panel1MinSize=160;split.Panel2MinSize=100;split.SplitterDistance=380;split.Panel1.Controls.Add(plot);split.Panel2.Padding=new Padding(15,10,15,10);split.Panel2.BackColor=Color.White;split.Panel2.Controls.Add(summary);page.Controls.Add(split);page.Controls.Add(bar);
        }
        static void StyleInputs(Control parent){foreach(Control c in parent.Controls){ComboBox box=c as ComboBox;if(box!=null){box.FlatStyle=FlatStyle.Flat;box.BackColor=Color.FromArgb(248,250,252);}TextBox text=c as TextBox;if(text!=null&&!text.Multiline){text.BorderStyle=BorderStyle.FixedSingle;text.BackColor=Color.FromArgb(248,250,252);}NumericUpDown n=c as NumericUpDown;if(n!=null){n.BorderStyle=BorderStyle.FixedSingle;n.BackColor=Color.FromArgb(248,250,252);}if(c.HasChildren)StyleInputs(c);}}
        static ChannelProcessingOptions[] DefaultChannels(int count=4){var channels=new ChannelProcessingOptions[count];for(int c=0;c<count;c++)channels[c]=new ChannelProcessingOptions{Channel=c,Coupling="dc",Alias=ChannelMetadata.Identity(c),Unit="1"};return channels;}
        static MeasurementChannelOptions[] DefaultMeasurements(int count=4){var channels=new MeasurementChannelOptions[count];for(int c=0;c<count;c++)channels[c]=new MeasurementChannelOptions{Channel=c,ReferenceChannel=c==0?1:0};return channels;}
        static string ChannelName(int c){return c<4?"ai"+c:"f"+(c-3);}
        static Color ChannelColor(int c){Color[] extra={Color.FromArgb(220,65,100),Color.FromArgb(12,145,150),Color.FromArgb(180,110,30),Color.FromArgb(75,90,195)};return c<4?SignalPlot.Colors[c]:extra[(c-4)%extra.Length];}
        bool[] PhysicalMask(){var result=new bool[4];Array.Copy(captureMask,result,4);return result;}
        void EnsureChannelModel()
        {
            int count=4+virtualDefinitions.Count;var settings=DefaultChannels(count);var locks=DefaultMeasurements(count);var iqs=DefaultMeasurements(count);for(int c=0;c<Math.Min(count,channelSettings.Length);c++){settings[c]=channelSettings[c];locks[c]=lockSettings[c];iqs[c]=iqSettings[c];}channelSettings=settings;lockSettings=locks;iqSettings=iqs;
            if(statistics.Columns.Count>0){while(statistics.Rows.Count<count)statistics.Rows.Add(ChannelName(statistics.Rows.Count),"0","—","—","—","—","—","—");while(statistics.Rows.Count>count)statistics.Rows.RemoveAt(statistics.Rows.Count-1);if(statisticsPanel!=null)statisticsPanel.Height=Math.Min(240,60+count*26);}
        }
        void RefreshFunctionFields()
        {
            bool old=suppress;suppress=true;try{int selected=virtualSelector.SelectedIndex;virtualSelector.Items.Clear();for(int i=0;i<virtualDefinitions.Count;i++)virtualSelector.Items.Add("f"+(i+1));if(virtualDefinitions.Count>0)virtualSelector.SelectedIndex=Math.Max(0,Math.Min(selected,virtualDefinitions.Count-1));virtualSelector.Visible=virtualActive.Visible=editFunction.Visible=virtualDefinitions.Count>0;virtualActive.Checked=virtualSelector.SelectedIndex>=0&&virtualDefinitions[virtualSelector.SelectedIndex].Enabled;}finally{suppress=old;}
        }
        void EditFunction(int index)
        {
            if(busy||lastSession!=null&&lastSession.ProcessingApplied)return;CommitEditor();SaveMeasurementEditor("lockin");SaveMeasurementEditor("iq");bool adding=index<0;if(adding){if(virtualDefinitions.Count>=VirtualChannelProgram.MaximumFunctions)throw new ArgumentException("最多支持32个函数通道。");index=virtualDefinitions.Count;}
            var values=new List<VirtualChannelDefinition>(VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray()));if(adding)values.Add(new VirtualChannelDefinition{Name="f"+(index+1),Expression=ChannelName(FirstEnabled(0))});
            using(var dialog=new VirtualChannelEditor(index,values.ToArray(),PhysicalMask())){if(dialog.ShowDialog(this)!=DialogResult.OK)return;if(adding)virtualDefinitions.Add(dialog.Definition);else virtualDefinitions[index]=dialog.Definition;}
            EnsureChannelModel();SetCaptureMask(PhysicalMask());RefreshFunctionFields();virtualSelector.SelectedIndex=index;RequestAutomaticAnalysis();captureStatus.Text=ChannelName(index+4)+" 已更新；所有分析可独立选择此函数通道。";
        }
        void ToggleFunction()
        {
            int index=virtualSelector.SelectedIndex;if(index<0||busy)return;var values=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray());values[index].Enabled=virtualActive.Checked;try{VirtualChannelProgram.Validate(values,PhysicalMask());}catch(Exception e){RefreshFunctionFields();captureStatus.Text=e.Message;return;}virtualDefinitions[index]=values[index];SetCaptureMask(PhysicalMask());RequestAutomaticAnalysis();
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
            bool previous=suppress;suppress=true;try{FillChannelChoices(channel,editorChannel,-1);FillChannelChoices(lockChannel,lockEditor,-1);FillChannelChoices(iqChannel,iqEditor,-1);}finally{suppress=previous;}
            LoadChannel(FirstEnabled(editorChannel));LoadMeasurementEditor("lockin",FirstEnabled(lockEditor));LoadMeasurementEditor("iq",FirstEnabled(iqEditor));UpdateInactiveRows();RefreshCouplingChannels();
        }
        void SetCaptureMask(bool[] value)
        {
            bool[] firstFour=new bool[4];if(value==null)for(int c=0;c<4;c++)firstFour[c]=true;else{if(value.Length<4)throw new ArgumentException("采集通道配置不完整。");Array.Copy(value,firstFour,4);}bool[] physical=SessionIO.NormalizeEnabledChannels(firstFour);EnsureChannelModel();captureMask=new bool[4+virtualDefinitions.Count];Array.Copy(physical,captureMask,4);for(int f=0;f<virtualDefinitions.Count;f++)captureMask[4+f]=virtualDefinitions[f].Enabled;bool previous=suppress;suppress=true;try{for(int c=0;c<4;c++)acquisitionChecks[c].Checked=captureMask[c];}finally{suppress=previous;}RefreshChannelSelectors();
        }
        void CaptureChannelsChanged(int changed)
        {
            if(suppress||busy)return;bool[] selected=new bool[4];bool any=false;for(int c=0;c<4;c++){selected[c]=acquisitionChecks[c].Checked;any|=selected[c];}if(!any){suppress=true;try{acquisitionChecks[changed].Checked=true;}finally{suppress=false;}captureStatus.Text="至少需要开启一个采集通道。";return;}
            try{VirtualChannelProgram.Validate(virtualDefinitions.ToArray(),selected);}catch(Exception e){suppress=true;acquisitionChecks[changed].Checked=captureMask[changed];suppress=false;captureStatus.Text=e.Message;return;}CommitEditor();SaveMeasurementEditor("lockin");SaveMeasurementEditor("iq");ClearCurrent(true);SetCaptureMask(selected);PublishPlan();UpdateUi();captureStatus.Text="采集通道已更新；当前临时记录已清理。关闭通道不采集，也不可配置分析。";
        }
        void UpdateInactiveRows(){for(int c=0;c<captureMask.Length;c++){DataGridViewRow row=statistics.Rows[c];bool active=captureMask[c]&&channelSettings[c].Enabled;row.DefaultCellStyle.ForeColor=active?Color.FromArgb(51,65,85):Color.FromArgb(148,163,184);if(!active){row.Cells[0].Value=ChannelLabel(c)+(captureMask[c]?" / 未启用分析":" / 采集关闭");row.Cells[1].Value="—";for(int j=2;j<statistics.Columns.Count;j++)row.Cells[j].Value="—";row.ErrorText="";if(c==editorChannel)dataStatus.Text=!captureMask[c]?"该通道未参与采集。":lastSession!=null&&lastSession.ProcessingApplied?"该通道未启用数据分析；输入沿用已保存的处理数据。":"该通道未启用数据分析；对应的共用滤波旁路。";}}}
        void LoadMeasurementEditor(string kind,int physical)
        {
            physical=FirstEnabled(physical);if(physical<0)return;bool previous=suppress;suppress=true;try{MeasurementChannelOptions setting=(kind=="lockin"?lockSettings:iqSettings)[physical];if(kind=="lockin"){lockEditor=physical;SelectChannel(lockChannel,physical);referenceMode.SelectedItem=setting.ReferenceMode;if(referenceMode.SelectedIndex<0)referenceMode.SelectedIndex=0;FillChannelChoices(referenceChannel,setting.ReferenceChannel,physical);bool available=setting.ReferenceChannel>=0&&setting.ReferenceChannel<captureMask.Length&&captureMask[setting.ReferenceChannel]&&setting.ReferenceChannel!=physical;if(setting.ReferenceMode=="external"&&!available)referenceChannel.SelectedIndex=-1;else if(ChosenChannel(referenceChannel)>=0)setting.ReferenceChannel=ChosenChannel(referenceChannel);if(referenceChannel.Items.Count==0&&referenceMode.SelectedIndex==1){referenceMode.SelectedIndex=0;setting.ReferenceMode="internal";}SetNumber(frequency,setting.Frequency);SetNumber(tau,setting.Tau);SetNumber(lockPhase,setting.ReferencePhaseDegrees);lockVisible.Checked=setting.Enabled;lockQuantity.SelectedIndex=setting.DisplayMode=="polar"?1:0;}
            else{iqEditor=physical;SelectChannel(iqChannel,physical);SetNumber(iqFrequency,setting.Frequency);SetNumber(iqBandwidth,setting.IqBandwidthHz);SetNumber(iqRate,setting.IqOutputRateHz);SetNumber(iqPhase,setting.ReferencePhaseDegrees);SetNumber(iqFrom,setting.StartSeconds);SetNumber(iqTo,setting.EndSeconds);iqVisible.Checked=setting.Enabled;iqQuantity.SelectedIndex=setting.DisplayMode=="polar"?1:0;}}finally{suppress=previous;}UpdateMeasurementFields();RenderMeasurement(kind,false);
        }
        void SaveMeasurementEditor(string kind)
        {
            if(suppress)return;int physical=kind=="lockin"?lockEditor:iqEditor;if(!captureMask[physical])return;MeasurementChannelOptions setting=(kind=="lockin"?lockSettings:iqSettings)[physical];if(kind=="lockin"){setting.ReferenceMode=referenceMode.Text;if(setting.ReferenceMode=="external"&&referenceChannel.Items.Count==0){bool previous=suppress;suppress=true;referenceMode.SelectedIndex=0;suppress=previous;setting.ReferenceMode="internal";captureStatus.Text="外部参考需要另一个已开启的通道，已改为内部参考。";}int reference=ChosenChannel(referenceChannel);if(reference>=0)setting.ReferenceChannel=reference;setting.Frequency=(double)frequency.Value;setting.Tau=(double)tau.Value;setting.ReferencePhaseDegrees=(double)lockPhase.Value;setting.Enabled=lockVisible.Checked;setting.DisplayMode=lockQuantity.SelectedIndex==1?"polar":"quadrature";}
            else{setting.ReferenceMode="internal";setting.Frequency=(double)iqFrequency.Value;setting.IqBandwidthHz=(double)iqBandwidth.Value;setting.IqOutputRateHz=(double)iqRate.Value;setting.ReferencePhaseDegrees=(double)iqPhase.Value;setting.StartSeconds=(double)iqFrom.Value;setting.EndSeconds=(double)iqTo.Value;setting.Enabled=iqVisible.Checked;setting.DisplayMode=iqQuantity.SelectedIndex==1?"polar":"quadrature";}
            string configuration=MeasurementSignature(kind),old;if(!measurementConfiguration.TryGetValue(kind,out old)||old!=configuration){measurementConfiguration[kind]=configuration;if(results.ContainsKey(kind))measurementDirty.Add(kind);dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();if(continuous)captureStatus.Text="逐通道参数已更新，将从下一采样窗口生效。";}RefreshCouplingChannels();
        }
        void UpdateMeasurementFields(){bool editable=(!busy||continuous||analyzing),lockEnabled=editable&&lockSettings[lockEditor].Enabled,iqEnabled=editable&&iqSettings[iqEditor].Enabled;foreach(Control c in new Control[]{referenceMode,frequency,tau,lockPhase})c.Enabled=lockEnabled;referenceChannel.Enabled=lockEnabled&&referenceMode.SelectedIndex==1&&referenceChannel.Items.Count>0;foreach(Control c in new Control[]{iqFrequency,iqBandwidth,iqRate,iqPhase,iqFrom,iqTo})c.Enabled=iqEnabled;}
        static T Clone<T>(T value){return Json.Deserialize<T>(Json.Serialize(value));}
        string CouplingMode(){return "dc";}
        double DisplayRate(){if(currentShort!=null)return currentShort.Rate;if(actualRate>0)return actualRate;double value;return Double.TryParse(rate.Text,NumberStyles.Float,Inv,out value)&&value>0&&Finite(value)?value:50000;}
        long AvailableSamples()
        {
            double fs=DisplayRate(),duration=currentShort!=null?currentShort.SampleCount/fs:(double)seconds.Value;
            double a=(double)from.Value,z=to.Value>0?Math.Min(duration,(double)to.Value):duration;
            if(Math.Max(a,z)*fs>=Int64.MaxValue)return Int64.MaxValue;return Math.Max(1,(long)SessionIO.ScanCeiling(z*fs)-(long)SessionIO.ScanCeiling(a*fs));
        }
        void LoadChannel(int index)
        {
            index=FirstEnabled(index);if(index<0)return;suppress=true;try{editorChannel=index;ChannelProcessingOptions setting=channelSettings[index];channelAlias.Text=ChannelMetadata.Name(channelSettings,index);channelUnit.Text=ChannelMetadata.Unit(channelSettings,index);SelectChannel(channel,index);filter.SelectedIndex=Math.Max(0,Array.IndexOf(new[]{"none","lowpass","highpass","bandpass","notch"},setting.Filter));SetNumber(cutoff,setting.Cutoff);SetNumber(highCutoff,setting.HighCutoff);SetNumber(notchQ,setting.NotchQ);visible.Checked=setting.Enabled;coupling.SelectedIndex=setting.Coupling=="ac"?1:0;SetNumber(frequencyMin,setting.FrequencyMinimum);SetNumber(frequencyMax,setting.FrequencyMaximum);fftSize.Value=FftResolution.FromSize(setting.FftSize,AvailableSamples());setting.FftSize=(int)fftSize.Value;resolution.Text=FftResolution.ActualHz(DisplayRate(),setting.FftSize).ToString("G12",Inv);}finally{suppress=false;}UpdateFilterFields();if(displayedData!=null)RenderData(displayedData,true);
        }
        void SaveEditor()
        {
            if(suppress||!captureMask[editorChannel])return;ChannelProcessingOptions setting=channelSettings[editorChannel];setting.Alias=channelAlias.Text.Trim();setting.Unit=channelUnit.Text.Trim();setting.Filter=new[]{"none","lowpass","highpass","bandpass","notch"}[Math.Max(0,filter.SelectedIndex)];setting.Cutoff=(double)cutoff.Value;setting.HighCutoff=(double)highCutoff.Value;setting.NotchQ=(double)notchQ.Value;setting.Enabled=visible.Checked;setting.Coupling=coupling.SelectedIndex==1?"ac":"dc";setting.FrequencyMinimum=(double)frequencyMin.Value;setting.FrequencyMaximum=(double)frequencyMax.Value;ParametersChanged();
        }
        void UpdateFilterFields(){bool editable=(!busy||continuous||analyzing)&&channelSettings[editorChannel].Enabled&&!(lastSession!=null&&lastSession.ProcessingApplied);coupling.Enabled=editable;filter.Enabled=editable;cutoff.Enabled=editable&&filter.SelectedIndex>0;highCutoff.Enabled=editable&&filter.SelectedIndex==3;notchQ.Enabled=editable&&filter.SelectedIndex==4;}
        void CommitResolution()
        {
            if(suppress)return;double requested;int size;
            if(Double.TryParse(resolution.Text,NumberStyles.Float,Inv,out requested)&&requested>0&&Finite(requested))size=FftResolution.FromResolution(DisplayRate(),requested,AvailableSamples());
            else{size=channelSettings[editorChannel].FftSize;captureStatus.Text="分辨率需为正数，已恢复实际值。";}
            channelSettings[editorChannel].FftSize=size;suppress=true;try{fftSize.Value=size;resolution.Text=FftResolution.ActualHz(DisplayRate(),size).ToString("G12",Inv);}finally{suppress=false;}ParametersChanged();
        }
        void CommitFftSize(){if(suppress)return;int size=FftResolution.FromSize((int)fftSize.Value,AvailableSamples());channelSettings[editorChannel].FftSize=size;suppress=true;try{fftSize.Value=size;resolution.Text=FftResolution.ActualHz(DisplayRate(),size).ToString("G12",Inv);}finally{suppress=false;}ParametersChanged();}
        void CommitEditor(){CommitCouplingDimensionEditor();if(resolution.ContainsFocus)CommitResolution();else CommitFftSize();SaveEditor();}
        void NormalizeAllFft(){if(suppress)return;long count=AvailableSamples();foreach(ChannelProcessingOptions setting in channelSettings)setting.FftSize=FftResolution.FromSize(setting.FftSize,count);if(!resolution.ContainsFocus&&!fftSize.ContainsFocus){suppress=true;try{fftSize.Value=channelSettings[editorChannel].FftSize;resolution.Text=FftResolution.ActualHz(DisplayRate(),channelSettings[editorChannel].FftSize).ToString("G12",Inv);}finally{suppress=false;}}}
        string ComputationalDataConfiguration(){var options=DataOptions();options.MetricChannels=new int[0];options.CouplingGraph=null;return Json.Serialize(options);}
        string MeasurementSignature(string kind){var settings=Clone(kind=="lockin"?lockSettings:iqSettings);foreach(var setting in settings)setting.DisplayMode="";return Json.Serialize(settings);}
        void ParametersChanged(){if(suppress)return;string current=ComputationalDataConfiguration();if(current==dataConfiguration)return;dataConfiguration=current;dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();if(currentShort!=null)dataStatus.Text="配置已更新，正在自动处理。";else if(continuous)captureStatus.Text="配置已更新，将从下一窗口生效。";}
        AnalysisOptions DataOptions(){AnalysisOptions options=pageOptions.ContainsKey("data")?Clone(pageOptions["data"]):new AnalysisOptions();options.Kind="data";options.Coupling=CouplingMode();options.StartSeconds=(double)from.Value;options.EndSeconds=(double)to.Value;options.ChannelSettings=Clone(channelSettings);options.VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray());options.StoreTimeSeriesCsv=format.Text!="bin";options.MetricChannels=RequiredCouplingChannels();options.CouplingGraph=CouplingConfiguration();return options;}
        AnalysisOptions MeasurementOptions(string kind)
        {
            AnalysisOptions o=pageOptions.ContainsKey(kind)?Clone(pageOptions[kind]):new AnalysisOptions();o.Kind=kind;o.Coupling=CouplingMode();
            o.VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray());o.MeasurementChannels=Clone(kind=="lockin"?lockSettings:iqSettings);o.ChannelSettings=Clone(channelSettings);o.StartSeconds=o.EndSeconds=0;
            return o;
        }
        void PublishPlan(){if(suppress)return;var plan=new List<AnalysisOptions>{DataOptions(),MeasurementOptions("lockin"),MeasurementOptions("iq")};lock(sync)planSnapshot=plan;}
        string ProcessingSignature(){var channels=new List<object>();foreach(ChannelProcessingOptions c in channelSettings)channels.Add(new{c.Channel,c.Enabled,c.Coupling,c.Filter,c.Cutoff,c.HighCutoff,c.NotchQ,c.Alias,c.Unit});return Json.Serialize(new{VirtualChannels=virtualDefinitions,Channels=channels});}
        void RequestAutomaticAnalysis()
        {
            if(suppress||closing)return;configurationRevision++;automaticError="";PublishPlan();if(activeMode==0&&currentShort!=null&&currentShort.SampleCount>0){analysisPending=true;analysisDue=DateTime.UtcNow.AddMilliseconds(350);if(analyzing&&cancel!=null)cancel.Cancel();}UpdateUi();
        }

        void RefreshDevices(){if(busy)return;devices.Items.Clear();try{foreach(DeviceInfo info in Acquisition.ListDevices())if(info.Product.IndexOf("9239",StringComparison.OrdinalIgnoreCase)>=0&&info.Channels.Length>=4)devices.Items.Add(info.Name+"  |  "+info.Product);if(devices.Items.Count>0){devices.SelectedIndex=0;connection.Text="设备已连接 · 四通道输入";}else connection.Text="未发现 NI 9239";}catch(Exception e){connection.Text="NI-DAQmx 未就绪";tips.SetToolTip(connection,e.Message);}}
        void UpdateUi()
        {
            bool editable=!busy||continuous||analyzing,readOnly=lastSession!=null&&lastSession.ProcessingApplied;
            foreach(Control c in samplingControls)c.Enabled=!busy;format.Enabled=!busy&&activeMode!=2;
            start.Enabled=!busy;stop.Enabled=busy;foreach(Button b in idleButtons)b.Enabled=!busy;
            addFunction.Enabled=!busy&&!readOnly;editFunction.Enabled=!busy&&!readOnly;virtualSelector.Enabled=!busy&&!readOnly;virtualActive.Enabled=!busy&&!readOnly;
            foreach(Control c in dataControls)c.Enabled=editable;UpdateFilterFields();from.Enabled=to.Enabled=fftSize.Enabled=resolution.Enabled=frequencyMin.Enabled=frequencyMax.Enabled=editable&&channelSettings[editorChannel].Enabled;
            foreach(Control c in measurementControls)c.Enabled=editable;UpdateMeasurementFields();
            reset.Enabled=!closing&&pendingReset<0&&(!busy||continuous||analyzing);save.Enabled=(!busy||analyzing)&&activeMode!=2;save.BackColor=save.Enabled?Color.FromArgb(37,99,235):Color.FromArgb(232,237,244);save.ForeColor=save.Enabled?Color.White:Color.FromArgb(148,163,184);
            sessionLabel.Text=activeMode==2?"持续采样 · 已完成 "+completed.ToString("N0")+" 轮 · 显示第 "+displayedCycle.ToString("N0")+" 轮 · 保存禁用":lastSession==null?"尚无记录 · 临时数据在磁盘，切换或退出自动清理":"单次采样 · "+lastSession.SampleCount.ToString("N0")+" 扫描/通道 · "+(dirty?"未保存":savedDirectory.Length>0?"已保存："+savedDirectory:"已打开记录");
            UpdateCouplingUi();if(readOnly&&!busy)captureStatus.Text="已处理记录沿用保存时的函数与预处理；可调整频域和解调参数。新采样前可重新配置预处理。";
            else if(!busy&&lastSession==null&&completed==0)captureStatus.Text=activeMode==2?"持续采样 · 启用的通道自动计算和绘图 · 逐轮清理磁盘 · 保存禁用":"采样完成后自动处理 · CSV / BIN 均可分析 · 正式保存包含处理后电压。";
        }
        void ClearResults()
        {
            foreach(AnalysisResult result in results.Values)DeleteResultFiles(result);results.Clear();measurementDirty.Clear();continuousResults.Clear();displayedData=lastLock=lastIq=null;if(processedRoot.Length>0)workspace.DeleteOutputRoot(processedRoot);processedRoot=preparedSignature="";processedShort=null;lock(sync){generation++;pendingFrame=null;}
            foreach(SignalPlot plot in new[]{timePlot,frequencyPlot,lockPlot,iqPlot})plot.SetCurves(new List<Curve>(),"","","等待采样 / 自动计算");foreach(DataGridViewRow row in statistics.Rows){row.Cells[0].Value=ChannelName(row.Index);row.Cells[1].Value="0";for(int i=2;i<statistics.Columns.Count;i++)row.Cells[i].Value="—";row.ErrorText="";}UpdateInactiveRows();dataStatus.Text="启用通道处理后统计 · 尚无结果";lockSummary.Text=iqSummary.Text="启用后，有对应采样数据便会自动计算和绘图。";
        }
        void ClearCurrent(bool replace){pendingCouplingKey=null;pendingSingleCoupling=null;analysisPending=saveAfterAnalysis=false;configurationRevision++;automaticError="";ClearResults();if(replace){ExperimentWorkspace old=workspace;workspace=new ExperimentWorkspace();old.Dispose();}lastSession=currentShort=null;capturedConfiguration=null;savedDirectory="";dirty=false;lock(sync){snapshot=null;completed=displayedCycle=0;}}
        void DeleteResultFiles(AnalysisResult result){if(result==null||result.OutputFiles==null)return;var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(string file in result.OutputFiles)if(!String.IsNullOrWhiteSpace(file))directories.Add(Path.GetDirectoryName(Path.GetFullPath(file)));foreach(string directory in directories)workspace.DeleteOutputRoot(directory);}
        void Store(string kind,AnalysisResult result){AnalysisResult old;if(results.TryGetValue(kind,out old))DeleteResultFiles(old);results[kind]=result;dirty=true;}
        double RequestedRate(){double value;if(!Double.TryParse(rate.Text,NumberStyles.Float,Inv,out value)||!Finite(value)||value<=0||value>50000)throw new ArgumentException("采样率须大于0且不超过50000 S/s。");return value;}
        sealed class CaptureOutcome { internal SessionInfo Session;internal Exception Error; }
        void StartCapture()
        {
            if(busy)return;CommitEditor();SaveMeasurementEditor("lockin");SaveMeasurementEditor("iq");double requested=RequestedRate();VirtualChannelProgram.Validate(virtualDefinitions.ToArray(),PhysicalMask());if(devices.SelectedItem==null)throw new InvalidOperationException("请连接 NI 9239 并安装驱动。");
            string device=devices.SelectedItem.ToString().Split('|')[0].Trim();ClearCurrent(true);actualRate=0;capturing=true;continuous=activeMode==2;string couplingRun=BeginCouplingCapture(continuous);PublishPlan();long runGeneration;lock(sync)runGeneration=generation;
            CaptureOptions options=new CaptureOptions{Mode="short",Device=device,Rate=requested,Seconds=(double)seconds.Value,Format="bin",Coupling=CouplingMode(),EnabledChannels=PhysicalMask()};
            capturedConfiguration=new{Mode=continuous?"continuous":options.Mode,Device=device,RequestedRateHz=requested,Seconds=options.Seconds,Coupling=options.Coupling,EnabledChannels=PhysicalMask(),VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray()),RawData="temporary acquisition input"};
            if(continuous)
            {
                Work(delegate(CancellationToken token){try{ContinuousCapture.Run(options,delegate{lock(sync)return planSnapshot;},token,delegate(CaptureProgress p){lock(sync){if(generation==runGeneration)snapshot=p;}},delegate(ContinuousFrame frame){lock(sync){if(generation==runGeneration){AppendCouplingFrame(frame,couplingRun);pendingFrame=frame;completed=frame.Cycle;}}});}catch(OperationCanceledException){if(!token.IsCancellationRequested)throw;}return null;},delegate(object value){captureStatus.Text="持续采样已停止 · 当前窗口磁盘缓存已清理 · 保存禁用";});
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
            if(session.ProcessingApplied){virtualDefinitions.Clear();virtualDefinitions.AddRange(VirtualChannelProgram.CopyDefinitions(session.VirtualChannels));EnsureChannelModel();RefreshFunctionFields();}
            if(!unsaved)foreach(ChannelDescriptor description in ChannelMetadata.Normalize(session)){if(description.Channel<channelSettings.Length){channelSettings[description.Channel].Alias=description.Alias;channelSettings[description.Channel].Unit=description.Unit;}}
            RestoreAppliedProcessing();SetCaptureMask(session.EnabledChannels);NormalizeAllFft();dataConfiguration=ComputationalDataConfiguration();measurementConfiguration["lockin"]=MeasurementSignature("lockin");measurementConfiguration["iq"]=MeasurementSignature("iq");RequestAutomaticAnalysis();UpdateUi();
        }
        void RestoreAppliedProcessing()
        {
            if(lastSession==null||!lastSession.ProcessingApplied)return;AnalysisOptions applied=SignalProcessing.AppliedOptions(lastSession);if(applied==null)return;
            bool previous=suppress;suppress=true;try{if(applied.ChannelSettings!=null)foreach(ChannelProcessingOptions c in applied.ChannelSettings){if(c.Channel<0||c.Channel>=channelSettings.Length)continue;channelSettings[c.Channel].Coupling=String.IsNullOrWhiteSpace(c.Coupling)?applied.Coupling:c.Coupling;channelSettings[c.Channel].Filter=c.Enabled?c.Filter:"none";channelSettings[c.Channel].Cutoff=c.Cutoff;channelSettings[c.Channel].HighCutoff=c.HighCutoff;channelSettings[c.Channel].NotchQ=c.NotchQ;}}finally{suppress=previous;}
        }
        sealed class AutomaticOutcome
        {
            internal SessionInfo Processed;internal string PreparedRoot,Signature,Error;internal long Revision;
            internal readonly Dictionary<string,AnalysisResult> Results=new Dictionary<string,AnalysisResult>();
            internal readonly List<string> CreatedRoots=new List<string>();
        }
        void StartAutomaticAnalysis()
        {
            if(busy||closing||activeMode!=0||currentShort==null||currentShort.SampleCount==0||!analysisPending)return;
            analysisPending=false;long revision=configurationRevision;SessionInfo source=currentShort;string signature=ProcessingSignature();
            AnalysisOptions data=DataOptions(),lockin=MeasurementOptions("lockin"),iq=MeasurementOptions("iq");
            SessionInfo reusable=processedShort!=null&&preparedSignature==signature?processedShort:null;string reusableRoot=processedRoot;
            AutomaticOutcome outcome=new AutomaticOutcome{Revision=revision,Signature=signature};
            if(reusable==null){outcome.PreparedRoot=workspace.CreateOutputRoot("processed");outcome.CreatedRoots.Add(outcome.PreparedRoot);}else outcome.PreparedRoot=reusableRoot;
            var directories=new Dictionary<string,string>();foreach(string kind in new[]{"data","lockin","iq"}){string directory=workspace.CreateOutputRoot(kind);directories[kind]=directory;outcome.CreatedRoots.Add(directory);}
            analyzing=true;captureStatus.Text="正在自动处理采样数据并更新已启用分析……";
            Work(delegate(CancellationToken token){
                try{
                    outcome.Processed=reusable??SignalProcessing.Prepare(source,data,outcome.PreparedRoot,token);
                    if(reusable==null&&!Path.GetFullPath(outcome.Processed.Directory).StartsWith(Path.GetFullPath(outcome.PreparedRoot)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&!String.Equals(outcome.Processed.Directory,outcome.PreparedRoot,StringComparison.OrdinalIgnoreCase)){workspace.DeleteOutputRoot(outcome.PreparedRoot);outcome.CreatedRoots.Remove(outcome.PreparedRoot);outcome.PreparedRoot="";}
                    foreach(AnalysisOptions options in new[]{data,lockin,iq}){token.ThrowIfCancellationRequested();outcome.Results[options.Kind]=AnalysisEngine.Run(outcome.Processed,options,directories[options.Kind],token);}
                    token.ThrowIfCancellationRequested();return outcome;
                }catch(OperationCanceledException){foreach(string root in outcome.CreatedRoots)workspace.DeleteOutputRoot(root);throw;}
                catch(Exception error){foreach(string root in outcome.CreatedRoots)workspace.DeleteOutputRoot(root);outcome.CreatedRoots.Clear();outcome.Error=error.Message;return outcome;}
            },delegate(object value){
                AutomaticOutcome complete=(AutomaticOutcome)value;
                if(complete.Revision!=configurationRevision){foreach(string root in complete.CreatedRoots)workspace.DeleteOutputRoot(root);analysisPending=true;return;}
                if(complete.Error!=null){ClearResults();automaticError=complete.Error;saveAfterAnalysis=false;captureStatus.Text="自动处理失败："+complete.Error;dataStatus.Text=captureStatus.Text;lockSummary.Text=iqSummary.Text=captureStatus.Text;return;}
                foreach(AnalysisResult old in results.Values)DeleteResultFiles(old);results.Clear();if(processedRoot.Length>0&&processedRoot!=complete.PreparedRoot)workspace.DeleteOutputRoot(processedRoot);
                processedShort=complete.Processed;processedRoot=complete.PreparedRoot??"";preparedSignature=complete.Signature;
                foreach(var entry in complete.Results)results[entry.Key]=entry.Value;
                pageOptions["data"]=data;pageOptions["lockin"]=lockin;pageOptions["iq"]=iq;displayedData=results["data"];lastLock=results["lockin"];lastIq=results["iq"];
                measurementDirty.Clear();automaticError="";dirty=true;RenderData(displayedData,false);RenderMeasurement("lockin",false);RenderMeasurement("iq",false);UpdateUi();captureStatus.Text="已自动更新启用通道 · 保存和解调均使用共用处理后的电压";
                CommitSingleCoupling(complete.Processed,displayedData,lastLock);if(saveAfterAnalysis){saveAfterAnalysis=false;SaveAll();}
            });
        }

        void RenderData(AnalysisResult result,bool preserve)
        {
            displayedData=result;var time=new List<Curve>();var spectrum=new List<Curve>();var units=new HashSet<string>();foreach(AnalysisSeries series in result.Series){int c=series.Channel;if(c<0||c>=captureMask.Length||!captureMask[c]||!channelSettings[c].Enabled)continue;string unit=String.IsNullOrWhiteSpace(series.Unit)?"1":series.Unit;units.Add(unit);string name=DisplayChannelName(series.Alias,c)+" / "+ChannelMetadata.UnitText(unit);var curve=new Curve(name,series.X,series.Y,ChannelColor(c));if(series.Domain=="frequency")spectrum.Add(curve);else if(series.Domain=="time")time.Add(curve);}
            string shared=units.Count==1?new List<string>(units)[0]:"U（各通道见图例）";
            timePlot.SetCurves(time,"时间 / s","信号 / "+ChannelMetadata.UnitText(shared),"时域 · 各通道处理后"+(activeMode==2?" · 第 "+displayedCycle+" 轮":""),preserve);
            frequencyPlot.SetXRange(channelSettings[editorChannel].FrequencyMinimum,channelSettings[editorChannel].FrequencyMaximum);frequencyPlot.SetCurves(spectrum,"频率 / Hz",units.Count<=1?"功率谱密度 / dB("+(shared=="1"?"1":shared+"²")+"/Hz)":"功率谱密度 / dB(U²/Hz)","频域 · 各通道处理后",preserve);
            var summary=AsDictionary(result.Summary);object error;if(summary.TryGetValue("error",out error)){foreach(DataGridViewRow row in statistics.Rows){row.Cells[1].Value="0";for(int j=2;j<statistics.Columns.Count;j++)row.Cells[j].Value="—";row.ErrorText="";}dataStatus.Text="当前窗口分析失败："+Convert.ToString(error,Inv);return;}
            object channels;if(summary.TryGetValue("channels",out channels))foreach(object item in (System.Collections.IEnumerable)channels){var row=AsDictionary(item);int c=Convert.ToInt32(row["channel"],Inv);if(c<0||c>=captureMask.Length||c>=statistics.Rows.Count||!captureMask[c])continue;statistics.Rows[c].Cells[0].Value=ResultChannelName(row,c)+" / "+FilterName(Value(row,"filter"));string[] keys={"count","meanV","rmsV","sampleStdDevV","minV","maxV","peakToPeakV","frequencyHz"};for(int j=0;j<keys.Length;j++)statistics.Rows[c].Cells[j+1].Value=Value(row,keys[j]);statistics.Rows[c].Cells[9].Value=ChannelMetadata.UnitText(ResultUnit(row,c));object valid;if(row.TryGetValue("valid",out valid)&&!Convert.ToBoolean(valid,Inv)){for(int j=1;j<9;j++)statistics.Rows[c].Cells[j].Value="—";statistics.Rows[c].ErrorText=Value(row,"error");}else statistics.Rows[c].ErrorText="";statistics.Rows[c].Cells[8].ToolTipText=row.ContainsKey("frequencyReason")?Value(row,"frequencyReason"):"目标频段 PSD 峰值点频率";if(c==editorChannel)dataStatus.Text="处理后统计 · 实际 "+Value(summary,"actualSampleRateHz")+" S/s · "+ResultChannelName(row,c)+"："+Value(row,"fftSize")+" 点 / "+Value(row,"resolutionHz")+" Hz / "+Value(row,"segments")+" 段 · 峰频搜索 "+Value(row,"frequencyMinimumHz")+"～"+Value(row,"frequencyMaximumHz")+" Hz"+(row.ContainsKey("spectrumError")?" · "+Value(row,"spectrumError"):"");}UpdateInactiveRows();
        }
        string ResultChannelName(Dictionary<string,object> row,int c){object value;return row.TryGetValue("alias",out value)&&!String.IsNullOrWhiteSpace(Convert.ToString(value,Inv))?DisplayChannelName(Convert.ToString(value,Inv),c):ChannelLabel(c);}
        string ResultUnit(Dictionary<string,object> row,int c){object value;return row.TryGetValue("unit",out value)&&!String.IsNullOrWhiteSpace(Convert.ToString(value,Inv))?Convert.ToString(value,Inv):ChannelMetadata.Unit(channelSettings,c);}
        static string FilterName(string name){return name=="lowpass"?"低通":name=="highpass"?"高通":name=="bandpass"?"带通":name=="notch"?"陷波":"不滤波";}

        void RenderMeasurement(string kind,bool preserve)
        {
            AnalysisResult result=kind=="lockin"?lastLock:lastIq;if(result==null)return;SignalPlot plot=kind=="lockin"?lockPlot:iqPlot;TextBox summary=kind=="lockin"?lockSummary:iqSummary;summary.Text=Readable(result,activeMode==2);
            int selected=kind=="lockin"?lockEditor:iqEditor;bool polar=(kind=="lockin"?lockQuantity:iqQuantity).SelectedIndex==1;
            string first=polar?(kind=="lockin"?"R":"envelope"):(kind=="lockin"?"X":"I"),second=polar?"phase":kind=="lockin"?"Y":"Q";
            var curves=new List<Curve>();foreach(AnalysisSeries series in result.Series){int c=series.Channel;if(c!=selected||c<0||c>=captureMask.Length||!captureMask[c]||!(kind=="lockin"?lockSettings:iqSettings)[c].Enabled)continue;if(series.Quantity!=first&&series.Quantity!=second)continue;bool right=polar&&series.Quantity==second;curves.Add(new Curve(series.Name,series.X,series.Y,series.Quantity==first?Color.FromArgb(37,99,235):Color.FromArgb(234,120,35),right));}
            string unit=ChannelMetadata.Unit(channelSettings,selected),alias=ChannelMetadata.Name(channelSettings,selected);foreach(AnalysisSeries series in result.Series)if(series.Channel==selected){if(!String.IsNullOrWhiteSpace(series.Unit))unit=series.Unit;if(!String.IsNullOrWhiteSpace(series.Alias))alias=series.Alias;break;}
            plot.RightYLabel=polar?"相位 / °":"";plot.SetCurves(curves,"时间 / s",(polar?(kind=="lockin"?"R（等效有效值）":"包络（峰值标度）"):(kind=="lockin"?"X / Y（有效值标度）":"I / Q（峰值标度）"))+" / "+ChannelMetadata.UnitText(unit),DisplayChannelName(alias,selected)+(kind=="lockin"?" · 锁相":" · IQ")+" · "+(polar?(kind=="lockin"?"有效值 / 相位":"峰值包络 / 相位"):"同相 / 正交")+" · 空缺为未稳定 / 无效",preserve);
        }
        void ConsumeFrame()
        {
            foreach(SignalPlot plot in new[]{timePlot,frequencyPlot,lockPlot,iqPlot})if(plot.IsInteracting)return;ContinuousFrame frame;lock(sync){frame=pendingFrame;pendingFrame=null;}if(frame==null||closing)return;continuousResults=frame.Results;displayedCycle=frame.Cycle;actualRate=frame.Session.Rate;NormalizeAllFft();AnalysisResult result;if(frame.Results.TryGetValue("data",out result))RenderData(result,true);if(frame.Results.TryGetValue("lockin",out result)){lastLock=result;RenderMeasurement("lockin",true);}if(frame.Results.TryGetValue("iq",out result)){lastIq=result;RenderMeasurement("iq",true);}sessionLabel.Text="持续采样 · 第 "+displayedCycle+" 轮 · "+frame.Session.SampleCount.ToString("N0")+" 扫描/通道 · 窗口 "+frame.CapturedSeconds.ToString("G6",Inv)+" s · 处理 "+frame.ProcessingSeconds.ToString("F3",Inv)+" s · 保存禁用";
        }
        void RefreshUi()
        {
            RefreshCouplingGraph();if(activeMode==2)ConsumeFrame();if(analysisPending&&!busy&&DateTime.UtcNow>=analysisDue)StartAutomaticAnalysis();CaptureProgress p;lock(sync)p=snapshot;if(!capturing||p==null)return;if(p.Rate>0&&p.Rate!=actualRate){actualRate=p.Rate;NormalizeAllFft();PublishPlan();}
            captureStatus.Text=(continuous?(p.State??"").Replace("cycle ","第 ").Replace("/ acquiring","轮 · 采样").Replace("/ processing ","轮 · 处理 ").Replace("data","数据分析"):"采样中")+" · "+p.Samples.ToString("N0")+" 扫描/通道 · 实际 "+p.Rate.ToString("G9",Inv)+" S/s · 临时缓存 "+(p.Bytes/1048576.0).ToString("F1",Inv)+" MiB";
            if(seconds.Value>0)progress.Value=Math.Max(0,Math.Min(100,(int)(p.Elapsed/(double)seconds.Value*100)));
        }
        void Stop(){analysisPending=saveAfterAnalysis=false;if(!busy)return;if(!closing&&activeMode==2)ConsumeFrame();lock(sync){generation++;pendingFrame=null;}if(cancel!=null)cancel.Cancel();}
        void Work(Func<CancellationToken,object> work,Action<object> done)
        {
            if(busy)return;bool wasCapture=capturing,wasAnalysis=analyzing;busy=true;UpdateUi();var owner=new CancellationTokenSource();cancel=owner;
            Task.Factory.StartNew(delegate{return work(owner.Token);}).ContinueWith(delegate(Task<object> task){Post(delegate{if(wasCapture)capturing=continuous=false;if(wasAnalysis)analyzing=false;busy=false;cancel=null;progress.Value=0;UpdateUi();if(closing){owner.Dispose();Close();return;}if(pendingReset>=0){int page=pendingReset;pendingReset=-1;if(task.IsFaulted)System.Diagnostics.Trace.TraceError(task.Exception.ToString());else if(!task.IsCanceled&&wasAnalysis){AutomaticOutcome unused=task.Result as AutomaticOutcome;if(unused!=null)foreach(string root in unused.CreatedRoots)workspace.DeleteOutputRoot(root);}owner.Dispose();ResetPage(page);return;}try{if(task.IsFaulted){Exception e=task.Exception.GetBaseException();if(!(e is OperationCanceledException))Error(e);}else if(!task.IsCanceled)done(task.Result);}catch(Exception e){Error(e);}finally{owner.Dispose();}});});
        }
        void Post(Action action){if(!IsDisposed&&IsHandleCreated)BeginInvoke(action);}
        void ResetCurrentWindow(){if(busy){if(!continuous&&!analyzing)return;pendingReset=tabs.SelectedIndex;Stop();reset.Enabled=false;captureStatus.Text="正在停止并清理缓存，随后重置当前窗口……";return;}ResetPage(tabs.SelectedIndex);}
        void ResetPage(int page)
        {
            if(page==3){ResetCouplingPage();return;}string kind=page==0?"data":page==1?"lockin":"iq";AnalysisResult old;if(results.TryGetValue(kind,out old))DeleteResultFiles(old);results.Remove(kind);continuousResults.Remove(kind);pageOptions.Remove(kind);
            suppress=true;try{if(page==0){channelSettings=DefaultChannels(captureMask.Length);foreach(var setting in channelSettings)setting.Enabled=false;from.Value=to.Value=0;displayedData=null;timePlot.SetCurves(new List<Curve>(),"时间 / s","信号 / 无量纲","数据分析已重置");frequencyPlot.SetCurves(new List<Curve>(),"频率 / Hz","功率谱密度 / dB(1/Hz)","数据分析已重置");foreach(DataGridViewRow row in statistics.Rows){row.Cells[0].Value=ChannelName(row.Index);row.Cells[1].Value="0";for(int j=2;j<statistics.Columns.Count;j++)row.Cells[j].Value="—";}dataStatus.Text="已恢复默认参数并关闭本页自动分析；启用后重新计算。";}
            else if(page==1){lastLock=null;lockSettings=DefaultMeasurements(captureMask.Length);foreach(var setting in lockSettings)setting.Enabled=false;lockQuantity.SelectedIndex=0;lockPlot.SetCurves(new List<Curve>(),"","","锁相窗口已重置");lockSummary.Text="已恢复默认参数；各通道锁相计算已关闭。";}
            else{lastIq=null;iqSettings=DefaultMeasurements(captureMask.Length);foreach(var setting in iqSettings)setting.Enabled=false;iqQuantity.SelectedIndex=0;iqPlot.SetCurves(new List<Curve>(),"","","IQ 窗口已重置");iqSummary.Text="已恢复默认参数；各通道 IQ 计算已关闭。";}}finally{suppress=false;}
            if(page==0){ClearResults();RestoreAppliedProcessing();LoadChannel(FirstEnabled(0));}else{measurementDirty.Remove(kind);LoadMeasurementEditor(kind,FirstEnabled(0));measurementConfiguration[kind]=MeasurementSignature(kind);}UpdateInactiveRows();RefreshCouplingChannels();dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();captureStatus.Text="当前窗口已重置，衍生计算已关闭；可逐通道重新启用。";
        }
        void OpenSession()
        {
            if(busy)return;using(var dialog=new OpenFileDialog{Filter="会话 / 实验 JSON|session.json;workspace.json|JSON|*.json"}){if(dialog.ShowDialog(this)!=DialogResult.OK)return;string path=dialog.FileName;if(Path.GetFileName(path).Equals("workspace.json",StringComparison.OrdinalIgnoreCase)){var manifest=Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(path));object entry;if((!manifest.TryGetValue("dataSession",out entry)&&!manifest.TryGetValue("rawSession",out entry))||entry==null)throw new ArgumentException("该实验没有数据会话。");string parent=Path.GetDirectoryName(path);path=Path.GetFullPath(Path.Combine(parent,Convert.ToString(entry,Inv)));if(!path.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("数据会话路径无效。");}
                if(ExperimentWorkspace.IsScratchPath(path))throw new InvalidOperationException("请打开已保存的数据会话，临时采集缓存由程序自动管理。");string selected=path;bool owned=false;Work(delegate(CancellationToken token){return SessionIO.Load(selected,token);},delegate(object value){if(owned){results.Clear();continuousResults.Clear();displayedData=lastLock=lastIq=null;lastSession=currentShort=null;dirty=false;}else ClearCurrent(true);SessionInfo session=(SessionInfo)value;suppress=true;try{activeMode=0;mode.SelectedIndex=0;seconds.Minimum=.001m;seconds.Maximum=31536000;session.Mode="short";format.SelectedItem=session.Format;SetNumber(seconds,session.SampleCount/session.Rate);rate.Text=session.RateRequested.ToString("G10",Inv);from.Value=to.Value=0;}finally{suppress=false;}ApplySession(session,owned);if(currentShort!=null&&currentShort.SampleCount>0)RequestAutomaticAnalysis();});}
        }
        Dictionary<string,AnalysisOptions> Configurations(){return new Dictionary<string,AnalysisOptions>{{"data",DataOptions()},{"lockin",MeasurementOptions("lockin")},{"iq",MeasurementOptions("iq")},{"coupling",CouplingConfigurationFile()}};}
        void SaveAll()
        {
            if(activeMode==2||closing)return;if(busy){if(analyzing){saveAfterAnalysis=true;captureStatus.Text="自动分析完成后继续保存全部数据与配置。";}return;}
            CommitEditor();SaveMeasurementEditor("lockin");SaveMeasurementEditor("iq");
            if(currentShort!=null&&currentShort.SampleCount>0&&(analysisPending||processedShort==null||preparedSignature!=ProcessingSignature())){saveAfterAnalysis=true;analysisPending=true;StartAutomaticAnalysis();return;}
            if(automaticError.Length>0){captureStatus.Text="请修正处理参数后再保存："+automaticError;return;}
            string directory=FolderPicker.Choose(this,savedDirectory.Length>0?Path.GetDirectoryName(savedDirectory):Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"保存全部处理后数据与配置 — 选择文件夹");if(directory==null)return;
            SessionInfo session=processedShort;var configs=Configurations();var outputs=new Dictionary<string,AnalysisResult>(results);var images=new Dictionary<string,string>();string figures=workspace.CreateOutputRoot("figures");
            if(session!=null&&session.Mode=="short"){string[] names={"time","frequency","lockin","iq"};SignalPlot[] plots={timePlot,frequencyPlot,lockPlot,iqPlot};for(int i=0;i<plots.Length;i++)if(plots[i].Curves.Count>0){string file=Path.Combine(figures,names[i]+".png");plots[i].SavePng(file);images[names[i]+".png"]=file;}}
            outputs["coupling"]=PrepareCouplingSave(figures,images);object configuration=new{couplingGraph=CouplingConfiguration(),sampling=new{Mode="short",RequestedRateHz=RequestedRate(),Seconds=seconds.Value,VirtualChannels=VirtualChannelProgram.CopyDefinitions(virtualDefinitions.ToArray()),EnabledChannels=PhysicalMask(),SaveFormat=format.Text,Device=devices.Text},sourceSampling=capturedConfiguration,processingBasis="shared coupling and per-channel filtering; original measurements are not exported",selectedChannel=editorChannel,plotViews=new{time=timePlot.GetViewConfiguration(),frequency=frequencyPlot.GetViewConfiguration(),lockin=lockPlot.GetViewConfiguration(),iq=iqPlot.GetViewConfiguration(),coupling=couplingPlot.GetViewConfiguration()}};
            string selectedFormat=format.Text,figuresRoot=figures;
            Work(delegate(CancellationToken token){try{return ExperimentSave.Save(session,selectedFormat,directory,configs,configuration,outputs,images,token,delegate(CaptureProgress p){Post(delegate{sessionLabel.Text=p.State+" · "+(p.Bytes/1048576.0).ToString("F1",Inv)+" MiB";});});}finally{if(figuresRoot!=null)workspace.DeleteOutputRoot(figuresRoot);}},delegate(object value){savedDirectory=(string)value;AdoptSaved(savedDirectory);dirty=false;UpdateUi();captureStatus.Text="全部处理后数据、分析结果与配置已保存；未导出原始测量电压。";});
        }

        void AdoptSaved(string directory)
        {
            var manifest=Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(directory,"workspace.json")));object entries;if(manifest.TryGetValue("analysisFiles",out entries)){var files=entries as Dictionary<string,object>;if(files!=null)foreach(var pair in results){object paths;if(!files.TryGetValue(pair.Key,out paths))continue;var relocated=new List<string>();foreach(object item in (System.Collections.IEnumerable)paths){string path=Path.GetFullPath(Path.Combine(directory,Convert.ToString(item,Inv)));if(!path.StartsWith(directory+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("保存路径无效。");relocated.Add(path);}pair.Value.OutputFiles=relocated.ToArray();}}
            if(lastSession!=null){object entry;if(!manifest.TryGetValue("dataSession",out entry)&&!manifest.TryGetValue("rawSession",out entry))throw new InvalidDataException("保存结果没有数据会话。");string path=Path.GetFullPath(Path.Combine(directory,Convert.ToString(entry,Inv)));lastSession=Json.Deserialize<SessionInfo>(File.ReadAllText(path));lastSession.Directory=Path.GetDirectoryName(path);currentShort=lastSession;processedShort=currentShort;virtualDefinitions.Clear();virtualDefinitions.AddRange(VirtualChannelProgram.CopyDefinitions(lastSession.VirtualChannels));EnsureChannelModel();RefreshFunctionFields();RestoreAppliedProcessing();RefreshChannelSelectors();preparedSignature=ProcessingSignature();processedRoot="";}workspace.DeleteOwnedContents();
        }
        void LoadConfig()
        {
            if(busy)return;using(var dialog=new OpenFileDialog{Filter="分析配置 JSON|*.json"}){if(dialog.ShowDialog(this)!=DialogResult.OK)return;string configurationText=File.ReadAllText(dialog.FileName);AnalysisOptions options=Json.Deserialize<AnalysisOptions>(configurationText);if(options==null)throw new ArgumentException("空配置。");string kind=(options.Kind??"data").ToLowerInvariant();if(kind=="coupling"){if(options.CouplingGraph==null){var envelope=Json.Deserialize<Dictionary<string,object>>(configurationText);object graph;if(envelope.TryGetValue("configuration",out graph)&&graph!=null)options.CouplingGraph=Json.Deserialize<CouplingOptions>(Json.Serialize(graph));}LoadCouplingConfiguration(options.CouplingGraph);tabs.SelectedIndex=3;return;}if(kind!="data"&&kind!="filter"&&kind!="fft"&&kind!="lockin"&&kind!="iq"&&kind!="stats")throw new ArgumentException("不支持此分析类型。");
                string requestedCoupling=SessionIO.NormalizeCoupling(options.Coupling);
                if(kind=="data"&&options.VirtualChannels!=null){var definitions=VirtualChannelProgram.CopyDefinitions(options.VirtualChannels);VirtualChannelProgram.Validate(definitions,PhysicalMask());if(lastSession!=null&&lastSession.ProcessingApplied&&Json.Serialize(definitions)!=Json.Serialize(virtualDefinitions))throw new ArgumentException("已保存处理记录的函数不可更改；请新建采样。");ClearResults();virtualDefinitions.Clear();virtualDefinitions.AddRange(definitions);EnsureChannelModel();SetCaptureMask(PhysicalMask());RefreshFunctionFields();}
                suppress=true;try{
                if(kind=="data"){var settings=Clone(channelSettings);if(options.ChannelSettings!=null)foreach(ChannelProcessingOptions c in options.ChannelSettings){if(c==null||c.Channel<0||c.Channel>=settings.Length)throw new ArgumentException("配置包含不存在的通道。");if(captureMask[c.Channel]){ChannelProcessingOptions updated=Clone(c);if(updated.Alias==null)updated.Alias=settings[c.Channel].Alias;if(updated.Unit==null)updated.Unit=settings[c.Channel].Unit;settings[c.Channel]=updated;if(String.IsNullOrWhiteSpace(settings[c.Channel].Coupling))settings[c.Channel].Coupling=requestedCoupling;}}else foreach(var c in settings)c.Coupling=requestedCoupling;channelSettings=settings;SetNumber(from,options.StartSeconds);SetNumber(to,options.EndSeconds);pageOptions["data"]=options;tabs.SelectedIndex=0;}
                else if(kind=="filter"||kind=="fft"||kind=="stats"){int c=options.Channel;if(c<0||c>=captureMask.Length||!captureMask[c])throw new ArgumentException("该分析通道未开启，不可配置。");ChannelProcessingOptions setting=channelSettings[c];if(kind=="filter"){setting.Filter=options.Filter;setting.Cutoff=options.Cutoff;setting.HighCutoff=options.HighCutoff;setting.NotchQ=options.NotchQ;}setting.FftSize=options.FftSize;setting.Coupling=requestedCoupling;tabs.SelectedIndex=0;editorChannel=c;}
                else if(kind=="lockin"||kind=="iq"){LoadMeasurementConfiguration(kind,options);pageOptions[kind]=options;if(results.ContainsKey(kind))measurementDirty.Add(kind);tabs.SelectedIndex=kind=="lockin"?1:2;}}finally{suppress=false;}
                RestoreAppliedProcessing();RefreshChannelSelectors();if(kind=="data"&&options.CouplingGraph!=null)LoadCouplingConfiguration(options.CouplingGraph);dirty=lastSession!=null||dirty;RequestAutomaticAnalysis();}
        }
        void LoadMeasurementConfiguration(string kind,AnalysisOptions options)
        {
            MeasurementChannelOptions[] settings=kind=="lockin"?lockSettings:iqSettings;
            if(options.MeasurementChannels!=null){bool[] seen=new bool[captureMask.Length];foreach(MeasurementChannelOptions setting in options.MeasurementChannels){if(setting==null)continue;if(setting.Channel<0||setting.Channel>=captureMask.Length||seen[setting.Channel])throw new ArgumentException("解调通道编号必须存在且不重复。");seen[setting.Channel]=true;if(captureMask[setting.Channel])settings[setting.Channel]=Clone(setting);}}
            else{int c=options.Channel;if(c<0||c>=captureMask.Length||!captureMask[c])throw new ArgumentException("该分析通道未开启，不可配置。");settings[c]=new MeasurementChannelOptions{Channel=c,ReferenceMode=options.ReferenceMode,ReferenceChannel=options.ReferenceChannel,Frequency=options.Frequency,Tau=options.Tau,ReferencePhaseDegrees=options.ReferencePhaseDegrees,IqBandwidthHz=options.IqBandwidthHz,IqOutputRateHz=options.IqOutputRateHz,StartSeconds=options.StartSeconds,EndSeconds=options.EndSeconds,SearchFraction=options.SearchFraction};if(kind=="lockin")lockEditor=c;else iqEditor=c;}
        }
        static Dictionary<string,object> AsDictionary(object value){var d=value as Dictionary<string,object>;return d??Json.Deserialize<Dictionary<string,object>>(Json.Serialize(value));}
        static string Value(Dictionary<string,object> values,string key){object value;if(!values.TryGetValue(key,out value)||value==null)return "—";if(value is double||value is float||value is decimal)return Convert.ToDouble(value,Inv).ToString("G7",Inv);return Convert.ToString(value,Inv);}
        string Readable(AnalysisResult result,bool repeating)
        {
            var s=AsDictionary(result.Summary);var b=new System.Text.StringBuilder();if(s.ContainsKey("error"))return "当前窗口无有效结果："+Value(s,"error");b.AppendLine("实际采样率 "+Value(s,"actualSampleRateHz")+" S/s    样本数 "+Value(s,"sampleCount"));b.AppendLine("输入：各通道独立耦合与滤波后的信号；当前配置通道显示两条曲线。");
            object channels;if(s.TryGetValue("channels",out channels))
            {
                foreach(object item in (System.Collections.IEnumerable)channels){var row=AsDictionary(item);int c=Convert.ToInt32(row["channel"],Inv);string prefix="\r\n"+ResultChannelName(row,c)+"  ",unit=" "+ChannelMetadata.UnitText(ResultUnit(row,c));object enabled;if(row.TryGetValue("enabled",out enabled)&&!Convert.ToBoolean(enabled,Inv)){b.AppendLine(prefix+"该项未启用，不计算");continue;}if(row.ContainsKey("error")){b.AppendLine(prefix+"参数无效："+Value(row,"error"));continue;}
                    if(result.Kind=="lockin"){b.AppendLine(prefix+Value(row,"nominalFrequencyHz")+" Hz · "+Value(row,"referenceMode")+" · R（等效有效值） "+Value(row,"RMeanVrms")+unit+" · 相位 "+Value(row,"meanVectorPhaseDegrees")+" °");b.AppendLine("      X "+Value(row,"XMeanVrms")+unit+" · Y "+Value(row,"YMeanVrms")+unit+" · τ "+Value(row,"tauPerPoleSeconds")+" s · 有效 "+Value(row,"validRows")+" / 无效 "+Value(row,"invalidRows"));}
                    else{b.AppendLine(prefix+Value(row,"carrierFrequencyHz")+" Hz · 带宽 "+Value(row,"bandwidth3dBHz")+" Hz · 输出 "+Value(row,"outputRateHz")+" S/s");b.AppendLine("      I "+Value(row,"meanI_V")+unit+" · Q "+Value(row,"meanQ_V")+unit+"（峰值标度） · 峰值包络 "+Value(row,"meanEnvelopeVpeak")+unit+" · 等效有效值 "+Value(row,"meanAmplitudeVrms")+unit+" · 有效 "+Value(row,"validRows")+" / 无效 "+Value(row,"invalidRows"));}
                }
                b.AppendLine(repeating?"\r\n持续模式逐轮刷新并清理磁盘，不可保存。":"\r\n各开启通道独立计算；启用的通道自动计算，保存共用处理后的信号。");return b.ToString();
            }
            int selected=result.Kind=="lockin"?lockEditor:iqEditor;string signalUnit=" "+ChannelMetadata.UnitText(ResultUnit(s,selected));
            if(result.Kind=="lockin"){b.AppendLine("\r\n目标频率 "+Value(s,"nominalFrequencyHz")+" Hz    参考 "+Value(s,"referenceMode"));b.AppendLine("R（等效有效值）均值 "+Value(s,"RMeanVrms")+signalUnit+"    标准差 "+Value(s,"RStdDevVrms")+signalUnit);b.AppendLine("X "+Value(s,"XMeanVrms")+signalUnit+"    Y "+Value(s,"YMeanVrms")+signalUnit+"    相位 "+Value(s,"meanVectorPhaseDegrees")+" °");b.AppendLine("每级 τ "+Value(s,"tauPerPoleSeconds")+" s    总带宽 "+Value(s,"total3dBBandwidthHz")+" Hz    稳定时间约 "+Value(s,"settling99PercentSeconds")+" s");}
            else{b.AppendLine("\r\n载波 "+Value(s,"carrierFrequencyHz")+" Hz    带宽 "+Value(s,"bandwidth3dBHz")+" Hz    输出 "+Value(s,"outputRateHz")+" S/s");b.AppendLine("I 均值 "+Value(s,"meanI_V")+signalUnit+"    Q 均值 "+Value(s,"meanQ_V")+signalUnit+"（峰值标度）");b.AppendLine("峰值包络 "+Value(s,"meanEnvelopeVpeak")+signalUnit+"    载波等效有效值 "+Value(s,"meanAmplitudeVrms")+signalUnit);b.AppendLine("I=2·LPF[x·cosθ]，Q=−2·LPF[x·sinθ]；正相位表示超前参考。");}
            b.AppendLine("有效 "+Value(s,"validRows")+" 点    无效 "+Value(s,"invalidRows")+" 点");b.AppendLine(Value(s,"warning"));b.AppendLine(repeating?"\r\n持续模式逐轮刷新并清理磁盘，不可保存。":"\r\n尚未导出，使用底部统一保存。");return b.ToString();
        }
        static bool Finite(double value){return !Double.IsNaN(value)&&!Double.IsInfinity(value);}
        static void SetNumber(NumericUpDown number,double value){if(Finite(value))number.Value=(decimal)Math.Max((double)number.Minimum,Math.Min((double)number.Maximum,value));}
        void Error(Exception error){MessageBox.Show(this,error.Message,"NI9239",MessageBoxButtons.OK,MessageBoxIcon.Information);}
        protected override bool ProcessCmdKey(ref Message message,Keys keys){if(keys==(Keys.Control|Keys.S)){try{SaveAll();}catch(Exception e){Error(e);}return true;}return base.ProcessCmdKey(ref message,keys);}
        void OnClosing(object sender,FormClosingEventArgs e){if(busy){e.Cancel=true;closing=true;Stop();captureStatus.Text="正在停止并清理磁盘临时数据……";return;}closing=true;timer.Stop();lock(sync){pendingFrame=null;planSnapshot=null;}results.Clear();continuousResults.Clear();displayedData=lastLock=lastIq=null;try{workspace.Dispose();}catch(Exception error){System.Diagnostics.Trace.TraceError(error.ToString());}}
    }
    public static class Gui
    {
        [DllImport("user32.dll")]static extern bool SetProcessDPIAware();
        [STAThread]public static void Main(){SetProcessDPIAware();Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Application.Run(new MainWindow());}
    }
}
