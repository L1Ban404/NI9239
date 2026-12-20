using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Globalization;
using System.Collections.Generic;

namespace Ni9239
{
    public sealed partial class MainWindow
    {
        readonly FlowLayoutPanel rail=new FlowLayoutPanel{Dock=DockStyle.Left,Width=326,AutoScroll=true,WrapContents=false,FlowDirection=FlowDirection.TopDown,Padding=new Padding(3)};
        readonly Panel canvas=new Panel{Dock=DockStyle.Fill,AutoScroll=true,Padding=new Padding(3)};
        readonly Panel stack=new Panel();
        readonly CheckBox psd=new CheckBox{Text="频谱",AutoSize=true},stats=new CheckBox{Text="统计",AutoSize=true};
        readonly CheckBox logX=new CheckBox{Text="对数频率",AutoSize=true},linearY=new CheckBox{Text="线性功率",AutoSize=true};
        readonly ComboBox method=Combo(146);
        readonly NumericUpDown overlap=Number(50,0,95,1,105);
        readonly Label empty=new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,ForeColor=Color.SlateGray,BackColor=Color.White,Text="仅采集数据\r\n\r\n在左侧选择通道，开启时域、频谱、统计或单频测量。"};
        readonly List<Control> panes=new List<Control>();
        int expanded=-1, mask=-1;
        readonly FlowLayoutPanel spectrumPanel=Bar(),tonePanel=Bar();

        void AddSection(string title,FlowLayoutPanel content,CheckBox toggle=null,params Control[] extras)
        {
            const int width=302;
            content.Dock=DockStyle.None;
            content.Padding=new Padding(7,2,1,2);
            content.Margin=Padding.Empty;
            content.MinimumSize=content.MaximumSize=new Size(width,0);
            var header=new StatusLabel{Text=title,Width=100,Height=24,Margin=Padding.Empty,
                ForeColor=Color.FromArgb(24,66,125),TextAlign=ContentAlignment.MiddleLeft,
                Font=new Font(Font,FontStyle.Bold)};
            var heading=new FlowLayoutPanel{Width=284,Height=25,WrapContents=false,Margin=Padding.Empty};
            heading.Controls.Add(header);
            heading.Controls.AddRange(extras);
            content.Controls.Add(heading);
            content.Controls.SetChildIndex(heading,0);
            content.SetFlowBreak(heading,true);
            if(toggle!=null)
            {
                rail.Controls.Add(new Panel{Width=width,Height=1,Margin=Padding.Empty,
                    BackColor=Color.FromArgb(189,202,219)});
                Action sync=delegate{
                    content.Enabled=toggle.Checked;
                    content.BackColor=toggle.Checked?Color.White:Color.FromArgb(239,241,244);
                };
                toggle.CheckedChanged+=delegate{sync();};
                sync();
            }
            rail.Controls.Add(content);
        }

        void AddSwitches(FlowLayoutPanel input)
        {
            var row=FieldRow(input);
            row.Margin=new Padding(0,2,0,2);
            foreach(var box in new[]{visible,stats,psd,lockVisible})
            {
                box.Margin=new Padding(0,2,5,2);
                row.Controls.Add(box);
                dataControls.Add(box);
            }
            foreach(CheckBox box in new[]{psd,stats})box.CheckedChanged+=delegate{if(!suppress)SaveEditor();};
        }

        void BuildSpectrum()
        {
            var freq=spectrumPanel;
            frequencyMin.Increment=frequencyMax.Increment=.001m;
            method.Items.AddRange(new object[]{"全记录","Welch · 间隔","原采样率 · 点数"});
            method.SelectedIndex=0;
            method.Width=200;
            InlineField(freq,"计算模式",method,82);
            freq.SetFlowBreak(method.Parent,true);
            spectrumRow=FieldRow(freq);
            AutomaticField(spectrumRow,"FFT 点数",fftSize,dataControls);
            AutomaticField(spectrumRow,"间隔 / Hz",resolution,dataControls);
            AutomaticField(spectrumRow,"重叠率 %",overlap,dataControls);
            frequencyMin.Width=frequencyMax.Width=138;
            Field(freq,"频带下限 / Hz",frequencyMin,dataControls);
            Field(freq,"频带上限 / Hz",frequencyMax,dataControls);
            freq.SetFlowBreak(frequencyMax.Parent,true);
            logX.Margin=linearY.Margin=new Padding(0,2,8,0);
            foreach(CheckBox box in new[]{logX,linearY})box.CheckedChanged+=delegate{if(displayedData!=null)RenderData(displayedData,false);};
            method.SelectedIndexChanged+=delegate{if(!suppress){SaveEditor();SyncPanels();}};
            overlap.ValueChanged+=delegate{if(!suppress)SaveEditor();};
            AddSection("频谱",freq,psd,logX,linearY);
        }
        void LoadSpectrum(ChannelProcessingOptions c)
        {
            visible.Checked=c.TimeEnabled;psd.Checked=c.PsdEnabled;stats.Checked=c.StatsEnabled;
            method.SelectedIndex=c.SpectrumMode=="points"?2:c.SpectrumMode=="welch"?1:0;
            ToggleEditor(fftSize,c.AutoFft);ToggleEditor(resolution,c.AutoSpacing);ToggleEditor(overlap,c.AutoOverlap);
            SetNumber(fftSize,c.FftSize);SetNumber(overlap,c.Overlap*100);
            resolution.Text=(c.TargetHz>0?c.TargetHz:.01).ToString("G12",Inv);
            SyncPanels();
        }
        void SaveSpectrum(ChannelProcessingOptions c)
        {
            c.TimeEnabled=visible.Checked;c.PsdEnabled=psd.Checked;c.StatsEnabled=stats.Checked;
            c.SpectrumMode=new[]{"full","welch","points"}[method.SelectedIndex];
            c.AutoFft=automatic[fftSize].Checked;c.AutoSpacing=automatic[resolution].Checked;c.AutoOverlap=automatic[overlap].Checked;
            c.FftSize=(int)fftSize.Value;c.Overlap=(double)overlap.Value/100;
            double hz;
            if(double.TryParse(resolution.Text,NumberStyles.Float,Inv,out hz)&&hz>0&&Finite(hz))c.TargetHz=hz;
            else if(method.SelectedIndex==1){CaptureMessage="目标频率间隔须为正数，仍使用上次有效设置。";resolution.Text=c.TargetHz.ToString("G12",Inv);}
        }
        void ShowBandInfo(Dictionary<string,object> row,int c)
        {
            string text=ResultChannelName(row,c)+"  ·  "+Value(row,"effectiveSeconds")+" s  ·  Δf "+
                Value(row,"resolutionHz")+" Hz  ·  ENBW "+Value(row,"enbwHz")+" Hz  ·  "+
                Value(row,"segments")+" 段  ·  "+Value(row,"effectiveRateHz")+" S/s";
            if(row.ContainsKey("spectrumError"))text=Value(row,"spectrumError")+"  ·  "+text;
            if(c==editorChannel && !analysisPending && !analyzing)
            {
                Actual(fftSize,row,"fftSize","点");Actual(resolution,row,"resolutionHz","Hz");
                Actual(overlap,row,"overlapFraction","%",100);
            }
            string peak=Value(row,"psdPeakValid")=="True"?"  谱峰 "+BriefNumber(row,"peakFrequencyHz")+" Hz":"";
            dataStatus.Text=row.ContainsKey("spectrumError")?Value(row,"spectrumError"):
                ChannelName(c)+peak;
            string points=Value(row,"fftSize");
            string brief=dataStatus.Text;
            help.Bind(dataStatus,()=>dataStatus.Text==brief?text+peak+(points=="—"?"":"  ·  "+points+" 点"):dataStatus.Text);
        }
        void ZoomBand()
        {
            if(!psd.Checked || frequencyPlot.Curves.Count==0)
            {
                CaptureMessage="请选择已显示频谱的通道。";return;
            }
            var view=frequencyPlot.GetViewConfiguration();
            if(!view.ContainsKey("xMinimum"))return;
            double a=(double)view["xMinimum"],b=(double)view["xMaximum"];
            if(frequencyPlot.LogFrequency){a=Math.Pow(10,a);b=Math.Pow(10,b);}
            decimal lo=Math.Max(0,Math.Floor((decimal)a*1000000000m)/1000000000m);
            decimal hi=Math.Min(25000,Math.Ceiling((decimal)b*1000000000m)/1000000000m);
            if(hi<=lo)return;
            suppress=true;
            try{frequencyMin.Value=lo;frequencyMax.Value=hi;method.SelectedIndex=0;}
            finally{suppress=false;}
            channelSettings[editorChannel].ExplicitBand=true;
            SaveEditor();SyncPanels();
            CaptureMessage="已将当前通道的分析与导出范围设为 "+lo+" 至 "+hi+" Hz。";
        }
        readonly DataGridView toneTable=new DataGridView();
        bool showDiagnostics;
        Font resultBold;

        void BuildToneTable(Panel area)
        {
            resultBold=new Font(Font,FontStyle.Bold);
            toneTable.Disposed+=delegate{resultBold.Dispose();};
            toneTable.Dock=DockStyle.Right;
            toneTable.Width=310;
            toneTable.BackgroundColor=Color.White;
            toneTable.BorderStyle=BorderStyle.None;
            toneTable.ReadOnly=true;
            toneTable.AllowUserToAddRows=toneTable.AllowUserToDeleteRows=false;
            toneTable.AllowUserToResizeRows=toneTable.AllowUserToResizeColumns=false;
            toneTable.RowHeadersVisible=toneTable.ColumnHeadersVisible=false;
            toneTable.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
            toneTable.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;
            toneTable.GridColor=Color.FromArgb(230,237,245);
            toneTable.RowTemplate.Height=30;
            toneTable.DefaultCellStyle.Padding=new Padding(6,2,6,2);
            toneTable.DefaultCellStyle.ForeColor=Color.FromArgb(49,65,85);
            toneTable.DefaultCellStyle.SelectionBackColor=Color.FromArgb(224,238,255);
            toneTable.DefaultCellStyle.SelectionForeColor=Color.FromArgb(32,63,120);
            toneTable.Columns.Add("metric","项目");
            toneTable.Columns.Add("value","结果");
            toneTable.Columns[0].FillWeight=40;
            toneTable.Columns[1].FillWeight=60;
            toneTable.Columns[1].DefaultCellStyle.Alignment=DataGridViewContentAlignment.MiddleRight;
            foreach(DataGridViewColumn col in toneTable.Columns)col.SortMode=DataGridViewColumnSortMode.NotSortable;
            area.Controls.Add(toneTable);
            Button details=null;
            details=Button("显示详情",delegate{
                showDiagnostics=!showDiagnostics;
                details.Text=showDiagnostics?"收起详情":"显示详情";
                if(lastLock!=null)RenderToneTable(lastLock);
            });
            details.Name="toneDiagnostics";
            help.Bind(details,()=>showDiagnostics?"收起诊断信息，保留主要测量值。":"展开完整警告、噪声和稳定性等诊断信息。");
            details.Padding=Padding.Empty;
            details.MinimumSize=Size.Empty;
            details.AutoSize=false;
            details.Size=new Size(91,28);

            detailButton=details;
            area.Controls.Add(details);
            details.BringToFront();
            ToneMessage("等待测量");
        }

        void ToneMessage(string message)
        {
            toneTable.Rows.Clear();
            toneValue.Text=message;
            AddResult("测量状态",message);
            toneTable.ClearSelection();
        }

        DataGridViewRow AddResult(string label,string value)
        {
            var row=toneTable.Rows[toneTable.Rows.Add(label,value)];
            return row;
        }

        void RenderToneTable(AnalysisResult result)
        {
            var summary=AsDictionary(result.Summary);
            object channels;
            if(!summary.TryGetValue("channels",out channels))
            {
                ToneMessage(summary.ContainsKey("error")?Value(summary,"error"):"等待测量");
                return;
            }
            int top=toneTable.FirstDisplayedScrollingRowIndex;
            toneTable.SuspendLayout();
            try
            {
                toneTable.Rows.Clear();
                foreach(object item in (System.Collections.IEnumerable)channels)
                {
                    var row=AsDictionary(item);
                    int c=Convert.ToInt32(row["channel"],Inv);
                    if(c<0||c>=lockSettings.Length||!lockSettings[c].Enabled||!Convert.ToBoolean(row["enabled"],Inv))continue;
                    bool error=row.ContainsKey("error");
                    if(c==editorChannel || (!lockSettings[editorChannel].Enabled && c==Array.FindIndex(lockSettings,cfg=>cfg.Enabled && captureMask[cfg.Channel])))
                    {
                        if(c==editorChannel && !analysisPending && !analyzing)
                        {
                            Actual(segmentTime,row,"segmentSeconds","s");Actual(tracking,row,"trackingSeconds","s");
                        }
                        toneValue.Text=error?"测量无效":ChannelName(c)+"  "+BriefNumber(row,"peak")+(ResultUnit(row,c)=="1"?"":" "+ResultUnit(row,c))+"  "+Value(row,"quality").Replace("检出（估计）","估计");
                    }
                    string state=error?"测量无效":Value(row,"quality");
                    bool detected=state=="检出（估计）";
                    var heading=AddResult(ResultChannelName(row,c),state);
                    heading.DefaultCellStyle.BackColor=Color.FromArgb(239,245,252);
                    heading.DefaultCellStyle.Font=resultBold;
                    heading.Cells[1].Style.ForeColor=detected?Color.FromArgb(0,115,88):
                        state=="测量无效"?Color.Firebrick:Color.FromArgb(152,84,0);
                    if(error)
                    {
                        heading.Tag=Value(row,"error");
                        var reason=AddResult("原因",Value(row,"error"));
                        reason.Cells[1].Style.WrapMode=DataGridViewTriState.True;
                        reason.Height=reason.GetPreferredHeight(reason.Index,DataGridViewAutoSizeRowMode.AllCells,true);
                        continue;
                    }
                    string mode=Value(row,"method"),unit=ChannelMetadata.UnitText(ResultUnit(row,c));
                    bool hasFit=mode=="power"||mode=="search"||mode=="external";
                    Action<string,string,string> add=delegate(string label,string key,string suffix){
                        string v=key=="fitHz"||key=="nominalFrequencyHz"?Value(row,key):BriefNumber(row,key);
                        var metric=AddResult(label,v=="—"?v:v+" "+suffix);
                        if(v!="—")metric.Cells[1].Tag=(FullValue(row[key])+" "+suffix).TrimEnd();
                    };
                    add("交流等效峰值","peak",unit);
                    var primary=toneTable.Rows[toneTable.Rows.Count-1].Cells[1];
                    primary.Style.Font=resultBold;
                    primary.Style.ForeColor=Color.FromArgb(29,78,190);
                    object estimate;
                    string u=row.TryGetValue("peakStandardUncertainty",out estimate)&&estimate!=null?
                        Convert.ToDouble(estimate,Inv).ToString("G2",Inv):"—";
                    var uncertainty=AddResult("标准不确定度",u=="—"?u:"± "+u+" "+unit);
                    string hint=u=="—"?"需要至少六个有效噪声估计段和正的等效峰值。":
                        "交流等效峰值的随机标准不确定度（k=1），不含仪器校准、时钟偏差及选错峰的影响。";
                    if(!detected)hint+=" 当前结果仅供参考。";
                    uncertainty.Tag=hint;
                    if(u!="—")uncertainty.Cells[1].Tag="± "+FullValue(estimate)+" "+unit;
                    add(hasFit?(detected?"拟合频率":"候选频率"):"目标频率",hasFit?"fitHz":"nominalFrequencyHz","Hz");
                    if(mode!="power")add("相位","phaseDegrees","°");
                    string warning=Value(row,"warning");
                    if(!String.IsNullOrWhiteSpace(warning)&&warning!="—")
                        heading.Tag=(showDiagnostics?"完整警告见下方提示行。":"点击“显示详情”查看完整警告。")+warning;
                    if(!showDiagnostics)continue;
                    if(!String.IsNullOrWhiteSpace(warning)&&warning!="—")
                    {
                        var note=AddResult("提示",warning);
                        note.Cells[1].Style.WrapMode=DataGridViewTriState.True;
                        note.Height=note.GetPreferredHeight(note.Index,DataGridViewAutoSizeRowMode.AllCells,true);
                    }
                    int m=Array.IndexOf(toneModes,mode);
                    if(m>=0)AddResult("测量模式",toneLabels[m]);
                    add("相对不确定度","rmsRelativeUncertaintyPct","%");
                    add("噪声模型误差","peakModelError",unit);
                    add("噪声等效峰值","noiseEquivalentPeak",unit);
                    if(hasFit){add("目标频率","nominalFrequencyHz","Hz");add("频偏","offsetHz","Hz");}
                    if(mode=="search"||mode=="power")
                    {
                        add("相对频偏","offsetPpm","ppm");
                        AddResult("交叉验证",Value(row,"crossValidation"));
                        if(mode=="power")add("分段时长","segmentSeconds","s");
                        else
                        {
                            add("两段相位差","phaseErrorDegrees","°");
                            add("相位相干性","phaseCoherence","");
                        }
                        add("局部噪声底","localNoisePsd",unit+"²/Hz");
                    }
                    if(mode=="power"){add("原始功率","rawPower",unit+"²");add("净功率","netPower",unit+"²");}
                    add("有效积分","effectiveSeconds","s");
                    AddResult("有效段数",Value(row,"validRows"));
                    AddResult("稳定性",Value(row,"stability"));
                }
                if(toneTable.Rows.Count==0)ToneMessage("等待测量");
                toneTable.ClearSelection();
                if(top>0 && top<toneTable.Rows.Count && continuous)toneTable.FirstDisplayedScrollingRowIndex=top;
            }
            finally{toneTable.ResumeLayout();}
        }

        readonly Label toneValue=LabelText();
        readonly List<int> order=new List<int>();
        readonly Button[] zoomButtons=new Button[4];
        readonly Label[] titles=new Label[4];
        Button detailButton,refine,moreColumns;
        bool detailedStats,placing;
        int mainPlot=-1;
        SignalPlot Plot(int index){return index==0?timePlot:index==1?frequencyPlot:lockPlot;}

        void BuildWorkbench()
        {
            ConfigureStatistics();statistics.Dock=DockStyle.Fill;statisticsPanel.Controls.Add(statistics);
            var timeArea=new Panel();
            timeArea.Controls.Add(timePlot);
            var frequencyArea=new Panel();
            refine=Button("精算视野",ZoomBand);dataControls.Add(refine);
            help.Bind(refine,()=>!psd.Checked || frequencyPlot.Curves.Count==0?"先启用本通道的频谱并取得数据。":
                "切换到全记录模式，按图中可见频带重新计算和导出。");
            frequencyArea.Controls.Add(frequencyPlot);frequencyArea.Controls.Add(dataStatus);frequencyArea.Controls.Add(refine);
            var lockArea=new Panel();
            lockArea.Controls.Add(lockPlot);BuildToneTable(lockArea);lockArea.Controls.Add(toneValue);
            help.Bind(toneValue,()=>toneValue.Text.Replace("  估计","  检出（估计）")+" · 选中通道的单频交流等效峰值，点击小图查看测量状态。");
            foreach(var info in new[]{toneValue,dataStatus})
            {
                info.AutoSize=false;info.TextAlign=ContentAlignment.MiddleLeft;
                info.TextChanged+=delegate{SizeStack();};
                info.Cursor=Cursors.Hand;
                info.Click+=delegate{Promote(info==dataStatus?1:2);};
                info.Font=resultBold;info.ForeColor=Color.FromArgb(27,88,174);
            }
            moreColumns=Button("展开指标",delegate{detailedStats=!detailedStats;SetColumns();SizeStack();});
            help.Bind(moreColumns,()=>detailedStats?"只显示核心读数。":"展开周期数、极值和峰峰值。");
            statisticsPanel.Controls.Add(moreColumns);
            SetColumns();
            panes.AddRange(new Control[]{timeArea,frequencyArea,lockArea,statisticsPanel});
            for(int i=0;i<panes.Count;i++)
            {
                int index=i;var pane=panes[i];
                pane.Dock=DockStyle.None;pane.BackColor=Color.White;
                var zoom=zoomButtons[i]=Button("放大",delegate{expanded=expanded==index?-1:index;SyncPanels();});
                pane.Controls.Add(zoom);zoom.BringToFront();
                help.Bind(zoom,()=>expanded==index?"恢复多图布局。":"单独放大此面板，再点还原可恢复布局。");
                var title=titles[i]=new Label{Text=new[]{"时域","频谱","单频","统计"}[i],AutoSize=false,
                    TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(30,64,120),Font=resultBold};
                pane.Controls.Add(title);
                if(i<3)
                {
                    var plot=Plot(i);
                    var key=plot.HeaderKey=new Panel{Cursor=Cursors.Hand};
                    key.Resize+=delegate{key.Invalidate();};
                    pane.Controls.Add(key);
                    key.Paint+=(sender,e)=>plot.PaintKey(e.Graphics,index==0);
                    help.Bind(key,()=>"纵轴 "+plot.YLabel+"  ·  横轴 "+plot.XLabel+"    "+plot.AxisSummary+"    "+
                        String.Join("  ",plot.Curves.Select(c=>c.Name)));
                    title.Cursor=Cursors.Hand;
                    title.Click+=delegate{Promote(index);};
                    key.Click+=delegate{Promote(index);};
                    help.Bind(title,()=>mainPlot==index?"当前主图。":"单击设为主图，并保留缩放范围。");
                    plot.Promote+=delegate{Promote(index);};
                }
                stack.Controls.Add(pane);
            }
            foreach(var button in zoomButtons.Concat(new[]{moreColumns,detailButton,refine}))
            {
                button.Padding=Padding.Empty;button.MinimumSize=Size.Empty;button.AutoSize=false;
                button.BringToFront();
            }
            stack.Controls.Add(empty);
            canvas.AutoScroll=false;stack.Dock=DockStyle.Fill;canvas.Controls.Add(stack);
            stack.Resize+=delegate{SizeStack();};
            workbench.Controls.Add(canvas);workbench.Controls.Add(rail);
        }
        void SetColumns()
        {
            bool regular=channelSettings.Any(c=>captureMask[c.Channel] && c.StatsEnabled);
            bool tone=lockSettings.Any(m=>captureMask[m.Channel] && m.Enabled);
            foreach(int col in new[]{1,6,7,8})statistics.Columns[col].Visible=regular && detailedStats;
            foreach(int col in new[]{2,3,4,9,11})statistics.Columns[col].Visible=regular;
            foreach(int col in toneColumns)statistics.Columns[col].Visible=tone;
            moreColumns.Text=detailedStats?"精简指标":"展开指标";
        }
        void FitStatistics(int available)
        {
            var columns=statistics.Columns.Cast<DataGridViewColumn>().Where(c=>c.Visible).OrderBy(c=>c.DisplayIndex).ToArray();
            int weight=columns.Sum(c=>c.MinimumWidth);
            int room=Math.Max(weight,available-2);
            foreach(var col in columns)
            {
                int width=(int)Math.Round((double)room*col.MinimumWidth/weight);
                if(col.Width!=width)col.Width=width;
                room-=width;weight-=col.MinimumWidth;
            }
        }
        void Promote(int index)
        {
            int pos=order.IndexOf(index);
            if(pos<=0 || expanded>=0)return;
            order[pos]=order[0];order[0]=index;
            foreach(int k in order)Plot(k).ClearPointer();
            SizeStack();
        }
        void SizeStack()
        {
            if(placing || panes.Count<4 || stack.Width<=0 || stack.Height<=0)return;
            placing=true;
            try
            {
                int w=stack.ClientSize.Width,h=stack.ClientSize.Height,gap=5;
                int bar=Font.Height+10,buttonWidth=Font.Height*3;
                bool table=(mask&8)!=0 && (expanded<0||expanded==3);
                int rows=statistics.Rows.GetRowCount(DataGridViewElementStates.Visible);
                bool regular=statistics.Columns[2].Visible;
                if(table)FitStatistics(w-(rows>4?SystemInformation.VerticalScrollBarWidth:0));
                int tableHeight=bar+statistics.ColumnHeadersHeight+Math.Min(4,rows)*statistics.RowTemplate.Height+3;
                if((detailedStats && regular) || statistics.Columns.Cast<DataGridViewColumn>().Where(c=>c.Visible).Sum(c=>c.MinimumWidth)>w-2)
                    tableHeight+=SystemInformation.HorizontalScrollBarHeight;
                int count=expanded<0?order.Count:expanded==3?0:1;
                if(count==0)tableHeight=h;
                else tableHeight=Math.Min(tableHeight,Math.Max(bar*3,h*2/5));
                int space=Math.Max(0,h-(table?tableHeight+gap:0));
                int large=count<2?space:Math.Max(0,space-Math.Min(space/2,Math.Max(bar*5,space/3))-gap);
                mainPlot=count==0?-1:expanded>=0?expanded:order[0];
                empty.Visible=mask==0;
                for(int i=0;i<4;i++)
                {
                    var pane=panes[i];
                    int pos=i==3?-1:order.IndexOf(i);
                    bool show=i==3?table:pos>=0 && (expanded<0||expanded==i);
                    if(!show){pane.Visible=false;continue;}
                    bool mini=i!=3 && mainPlot!=i;
                    if(i<3)Plot(i).Thumbnail=mini;
                    if(i==3)pane.SetBounds(0,h-tableHeight,w,tableHeight);
                    else if(!mini)pane.SetBounds(0,0,w,large);
                    else
                    {
                        int split=count==3?(w-gap)/2:w;
                        int left=pos==1?0:split+gap;
                        pane.SetBounds(left,large+gap,pos==1?split:w-left,Math.Max(1,space-large-gap));
                    }
                    pane.Visible=true;
                    pane.Padding=new Padding(0,bar,0,0);
                    var zoom=zoomButtons[i];zoom.Text=expanded==i?"还原":"放大";
                    zoom.SetBounds(pane.Width-buttonWidth-3,2,buttonWidth,bar-4);
                    titles[i].SetBounds(8,0,LabelWidth(titles[i])+5,bar);
                    int end=zoom.Left-5;
                    if(i!=0)
                    {
                        var action=i==1?refine:i==2?detailButton:moreColumns;
                        action.SetBounds(zoom.Left-bar*3-4,2,bar*3,bar-4);
                        action.Visible=!mini && (i!=3 || regular);
                        if(!mini)end=action.Left-5;
                    }
                    if(i==2)
                    {
                        toneTable.Width=Math.Min(320*Font.Height/18,pane.Width*2/5);
                        toneTable.Visible=!mini;
                    }
                    if(i==3)continue;
                    int keyLeft=titles[i].Right;
                    if(i!=0)
                    {
                        var info=i==1?dataStatus:toneValue;
                        int width=Math.Min(Math.Max(0,end-keyLeft),LabelWidth(info)+4);
                        info.SetBounds(keyLeft,0,width,bar);
                        keyLeft+=width;
                    }
                    Plot(i).HeaderKey.SetBounds(keyLeft,0,Math.Max(0,end-keyLeft),bar);
                }
            }
            finally{placing=false;}
        }

        void SyncPanels()
        {
            if(panes.Count==0)return;
            bool edit=!busy||continuous||analyzing;
            bool welch=method.SelectedIndex==1,points=method.SelectedIndex==2;
            resolution.Parent.Visible=welch;
            spectrumRow.Visible=welch||points;
            fftSize.Parent.Visible=points;
            resolution.Enabled=edit&&welch;
            overlap.Enabled=edit&&(welch||points);
            fftSize.Enabled=edit&&points;
            SetColumns();
            foreach(DataGridViewRow row in statistics.Rows)
            {
                int channelIndex=row.Index;
                bool shown=channelIndex<captureMask.Length && captureMask[channelIndex]&&(channelSettings[channelIndex].StatsEnabled || lockSettings[channelIndex].Enabled);
                if(shown)
                {
                    row.Cells[0].Style.ForeColor=ChannelColor(channelIndex);
                    row.Cells[0].Value=ChannelLabel(channelIndex);
                    row.Cells[10].Value=ChannelMetadata.UnitText(ChannelMetadata.Unit(channelSettings,channelIndex));
                }
                if(row.Visible==shown)continue;
                if(!shown && statistics.CurrentRow==row)statistics.CurrentCell=null;
                row.Visible=shown;
            }
            int next=0;
            for(int i=0;i<channelSettings.Length;i++)if(i<captureMask.Length&&captureMask[i]){
                var c=channelSettings[i];next|=(c.TimeEnabled?1:0)|(c.PsdEnabled?2:0)|(lockSettings[i].Enabled?4:0)|(c.StatsEnabled||lockSettings[i].Enabled?8:0);
            }
            if(expanded>=0 && (next&(1<<expanded))==0)expanded=-1;
            order.RemoveAll(i=>(next&(1<<i))==0);
            for(int i=0;i<3;i++)if((next&(1<<i))!=0 && !order.Contains(i))order.Add(i);
            mask=next;
            stack.SuspendLayout();
            SizeStack();
            stack.ResumeLayout(true);
        }
    }
}
