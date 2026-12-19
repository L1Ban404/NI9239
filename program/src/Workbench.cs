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
        readonly FlowLayoutPanel rail=new FlowLayoutPanel{Dock=DockStyle.Left,Width=334,AutoScroll=true,WrapContents=false,FlowDirection=FlowDirection.TopDown,Padding=new Padding(3)};
        readonly Panel canvas=new Panel{Dock=DockStyle.Fill,AutoScroll=true,Padding=new Padding(3)};
        readonly Panel stack=new Panel();
        readonly CheckBox psd=new CheckBox{Text="频谱",AutoSize=true},stats=new CheckBox{Text="统计",AutoSize=true};
        readonly CheckBox logX=new CheckBox{Text="对数频率",AutoSize=true},linearY=new CheckBox{Text="线性功率",AutoSize=true};
        readonly ComboBox method=Combo(146);
        readonly NumericUpDown overlap=Number(50,0,95,1,105);
        readonly Label empty=new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,ForeColor=Color.SlateGray,BackColor=Color.White,Text="仅采集数据\r\n\r\n在左侧选择通道，开启时域、频谱、统计或单频测量。"};
        readonly List<Control> panes=new List<Control>();
        int expanded=-1, mask=-1;
        Button rangeDetails;
        bool showRangeDetails;

        Button AddDetails(FlowLayoutPanel bar,Action toggle)
        {
            var button=Button("",toggle);
            button.AutoSize=false;
            button.Size=new Size(265,34);
            button.TextAlign=ContentAlignment.MiddleLeft;
            button.Margin=new Padding(0,5,0,6);
            bar.SetFlowBreak(bar.Controls[bar.Controls.Count-1],true);
            bar.Controls.Add(button);
            bar.SetFlowBreak(button,true);
            return button;
        }

        static string IntervalText(decimal start,decimal end)
        {
            if(start==0 && end==0)return "完整记录";
            return start.ToString("0.####",Inv)+" s – "+(end==0?"末尾":end.ToString("0.####",Inv)+" s");
        }

        void UpdateRangeFields()
        {
            from.Parent.Visible=to.Parent.Visible=showRangeDetails;
            rangeDetails.Text=(showRangeDetails?"−  ":"＋  ")+"分析区间 · "+IntervalText(from.Value,to.Value);
        }

        void AddSection(string title, FlowLayoutPanel content,bool open)
        {
            content.Dock=DockStyle.None; content.Padding=new Padding(6,3,4,3);content.Margin=new Padding(3,0,3,1);
            content.MinimumSize=new Size(302,0);content.MaximumSize=new Size(302,0);
            content.Visible=open;
            Button header=Button("",delegate{content.Visible=!content.Visible;});
            header.Margin=new Padding(3,3,3,1);header.AutoSize=false;header.Width=302;header.Height=32;header.MinimumSize=Size.Empty;header.Padding=new Padding(8,0,0,0);header.TextAlign=ContentAlignment.MiddleLeft;
            header.Text=(open?"−  ":"＋  ")+title;
            content.VisibleChanged+=delegate{header.Text=(content.Visible?"−  ":"＋  ")+title;};
            rail.Controls.Add(header);rail.Controls.Add(content);
        }
        void AddSwitches(FlowLayoutPanel input,FlowLayoutPanel freq)
        {
            input.Controls.RemoveAt(0);freq.Controls.RemoveAt(0);
            visible.Text="时域";visible.Margin=psd.Margin=stats.Margin=new Padding(4,8,10,8);
            input.Controls.Add(stats);input.Controls.SetChildIndex(stats,2);
            visible.Margin=stats.Margin=new Padding(3,23,9,0);
            input.SetFlowBreak(stats,true);
            freq.Controls.Add(psd);
            psd.Margin=new Padding(3,4,8,4);
            tips.SetToolTip(psd,"在通道与输入中选择要设置的通道。");
            frequencyMin.Increment=frequencyMax.Increment=.001m;
            method.Items.AddRange(new object[]{"全记录 · 高分辨率","Welch · 目标间隔","原采样率 · 点数"});
            method.SelectedIndex=0;
            Field(freq,"计算模式",method,dataControls);Field(freq,"重叠率 %",overlap,dataControls);
            freq.Controls.SetChildIndex(method.Parent,0);freq.Controls.SetChildIndex(overlap.Parent,1);
            freq.SetFlowBreak(frequencyMax.Parent,true);
            freq.Controls.Add(logX);freq.Controls.Add(linearY);
            freq.Controls.SetChildIndex(psd,0);
            freq.Controls.SetChildIndex(logX,1);
            freq.Controls.SetChildIndex(linearY,2);
            freq.SetFlowBreak(linearY,true);
            foreach(CheckBox box in new[]{psd,stats}){dataControls.Add(box);box.CheckedChanged+=delegate{if(!suppress)SaveEditor();};}
            foreach(CheckBox box in new[]{logX,linearY})box.CheckedChanged+=delegate{if(displayedData!=null)RenderData(displayedData,false);};
            method.SelectedIndexChanged+=delegate{if(!suppress){SaveEditor();SyncPanels();}};
            overlap.ValueChanged+=delegate{if(!suppress)SaveEditor();};
        }
        void LoadSpectrum(ChannelProcessingOptions c)
        {
            psd.Text="启用 "+(editorChannel<4?"ai"+editorChannel:"f"+(editorChannel-3));
            visible.Checked=c.TimeEnabled;psd.Checked=c.PsdEnabled;stats.Checked=c.StatsEnabled;
            method.SelectedIndex=c.SpectrumMode=="points"?2:c.SpectrumMode=="welch"?1:0;
            SetNumber(fftSize,c.FftSize);SetNumber(overlap,c.Overlap*100);
            resolution.Text=(c.TargetHz>0?c.TargetHz:.01).ToString("G12",Inv);
            SyncPanels();
        }
        void SaveSpectrum(ChannelProcessingOptions c)
        {
            c.TimeEnabled=visible.Checked;c.PsdEnabled=psd.Checked;c.StatsEnabled=stats.Checked;
            c.SpectrumMode=new[]{"full","welch","points"}[method.SelectedIndex];
            c.FftSize=(int)fftSize.Value;c.Overlap=(double)overlap.Value/100;
            double hz;
            if(double.TryParse(resolution.Text,NumberStyles.Float,Inv,out hz)&&hz>0&&Finite(hz))c.TargetHz=hz;
            else if(method.SelectedIndex==1){captureStatus.Text="目标频率间隔须为正数，仍使用上次有效设置。";resolution.Text=c.TargetHz.ToString("G12",Inv);}
        }
        void ShowBandInfo(Dictionary<string,object> row,int c)
        {
            string text=ResultChannelName(row,c)+"  ·  "+Value(row,"effectiveSeconds")+" s  ·  Δf "+
                Value(row,"resolutionHz")+" Hz  ·  ENBW "+Value(row,"enbwHz")+" Hz  ·  "+
                Value(row,"segments")+" 段  ·  "+Value(row,"effectiveRateHz")+" S/s";
            if(row.ContainsKey("spectrumError"))text=Value(row,"spectrumError")+"  ·  "+text;
            dataStatus.Text=text;
            tips.SetToolTip(dataStatus,text+"  ·  "+Value(row,"fftSize")+" 点");
        }
        void ZoomBand()
        {
            if(!psd.Checked || frequencyPlot.Curves.Count==0)
            {
                captureStatus.Text="请选择已显示频谱的通道。";return;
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
            SaveEditor();SyncPanels();
            captureStatus.Text="已将当前通道的分析与导出范围设为 "+lo+" 至 "+hi+" Hz。";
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
            details.Padding=Padding.Empty;
            details.MinimumSize=Size.Empty;
            details.AutoSize=false;
            details.Size=new Size(91,28);
            area.Resize+=delegate{details.Location=new Point(Math.Max(116,area.ClientSize.Width-170),1);};
            details.Location=new Point(Math.Max(116,area.ClientSize.Width-170),1);
            area.Controls.Add(details);
            details.BringToFront();
            ToneMessage("等待测量");
        }

        void ToneMessage(string message)
        {
            toneTable.Rows.Clear();
            AddResult("测量状态",message);
            toneTable.ClearSelection();
        }

        DataGridViewRow AddResult(string label,string value)
        {
            var row=toneTable.Rows[toneTable.Rows.Add(label,value)];
            row.Cells[0].ToolTipText=label;
            row.Cells[1].ToolTipText=value;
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
                    string state=error?"测量无效":Value(row,"quality");
                    bool detected=state=="检出（估计）";
                    var heading=AddResult(ResultChannelName(row,c),state);
                    heading.DefaultCellStyle.BackColor=Color.FromArgb(239,245,252);
                    heading.DefaultCellStyle.Font=resultBold;
                    heading.Cells[1].Style.ForeColor=detected?Color.FromArgb(0,115,88):
                        state=="测量无效"?Color.Firebrick:Color.FromArgb(152,84,0);
                    if(error)
                    {
                        var reason=AddResult("原因",Value(row,"error"));
                        reason.Cells[1].Style.WrapMode=DataGridViewTriState.True;
                        reason.Height=reason.GetPreferredHeight(reason.Index,DataGridViewAutoSizeRowMode.AllCells,true);
                        continue;
                    }
                    string mode=Value(row,"method"),unit=ChannelMetadata.UnitText(ResultUnit(row,c));
                    bool hasFit=mode=="power"||mode=="search"||mode=="external";
                    Action<string,string,string> add=delegate(string label,string key,string suffix){
                        string v=key=="fitHz"||key=="nominalFrequencyHz"?Value(row,key):BriefNumber(row,key);
                        AddResult(label,v=="—"?v:v+" "+suffix);
                    };
                    add("有效值 RMS","rms",unit);
                    var primary=toneTable.Rows[toneTable.Rows.Count-1].Cells[1];
                    primary.Style.Font=resultBold;
                    primary.Style.ForeColor=Color.FromArgb(29,78,190);
                    object estimate;
                    string u=row.TryGetValue("rmsStandardUncertainty",out estimate)&&estimate!=null?
                        Convert.ToDouble(estimate,Inv).ToString("G2",Inv):"—";
                    var uncertainty=AddResult("标准不确定度",u=="—"?u:"± "+u+" "+unit);
                    string hint=u=="—"?"需要至少六个有效噪声估计段和正的有效值。":
                        "有效值的随机标准不确定度（k=1），不含仪器校准、时钟偏差及选错峰的影响。";
                    if(!detected)hint+=" 当前结果仅供参考。";
                    uncertainty.Cells[0].ToolTipText=hint;
                    uncertainty.Cells[1].ToolTipText=uncertainty.Cells[1].Value+" · "+hint;
                    add(hasFit?(detected?"拟合频率":"候选频率"):"目标频率",hasFit?"fitHz":"nominalFrequencyHz","Hz");
                    if(mode!="power")add("相位","phaseDegrees","°");
                    string warning=Value(row,"warning");
                    if(!String.IsNullOrWhiteSpace(warning)&&warning!="—")heading.Cells[1].ToolTipText=warning;
                    if(!showDiagnostics)continue;
                    if(!String.IsNullOrWhiteSpace(warning)&&warning!="—")
                    {
                        var note=AddResult("提示",warning);
                        note.Cells[1].Style.WrapMode=DataGridViewTriState.True;
                        note.Height=note.GetPreferredHeight(note.Index,DataGridViewAutoSizeRowMode.AllCells,true);
                    }
                    int m=Array.IndexOf(toneModes,mode);
                    if(m>=0)AddResult("测量模式",toneLabels[m]);
                    add("峰值","peak",unit);
                    add("相对不确定度","rmsRelativeUncertaintyPct","%");
                    add("噪声模型误差","errorRms",unit);
                    add("噪声","noiseRms",unit);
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

        void BuildWorkbench()
        {
            ConfigureStatistics(); statistics.Dock=DockStyle.Fill;statisticsPanel.Controls.Add(statistics);
            dataStatus.Dock=DockStyle.Top;dataStatus.AutoSize=false;dataStatus.Height=29;dataStatus.AutoEllipsis=true;
            var frequencyArea=new Panel();
            var refine=Button("精算当前视野",ZoomBand);refine.AutoSize=false;refine.MinimumSize=Size.Empty;
            refine.Padding=Padding.Empty;refine.Size=new Size(132,28);refine.Location=new Point(120,1);
            frequencyArea.Controls.Add(refine);dataControls.Add(refine);
            frequencyArea.Resize+=delegate{refine.Left=Math.Max(120,frequencyArea.ClientSize.Width-214);};
            refine.Left=120;refine.BringToFront();
            tips.SetToolTip(refine,"框选后，将当前通道切换到全记录模式，并按可视频带计算和导出。");
            frequencyArea.Controls.Add(frequencyPlot);frequencyArea.Controls.Add(dataStatus);
            var lockArea=new Panel();
            lockArea.Controls.Add(lockPlot);BuildToneTable(lockArea);
            panes.AddRange(new Control[]{timePlot,frequencyArea,lockArea,statisticsPanel});
            for(int i=0;i<panes.Count;i++)
            {
                int index=i;var pane=panes[i];pane.Height=i==3?155:245;
                var zoom=Button("放大",delegate{expanded=expanded==index?-1:index;mask=-1;SyncPanels();});
                zoom.Padding=Padding.Empty;zoom.MinimumSize=Size.Empty;zoom.AutoSize=false;zoom.Size=new Size(66,28);zoom.Anchor=AnchorStyles.Right|AnchorStyles.Top;
                pane.Padding=new Padding(0,30,0,0);pane.BackColor=Color.White;pane.Controls.Add(zoom);zoom.Location=new Point(pane.ClientSize.Width-72,1);zoom.BringToFront();
                zoom.Tag="zoom";
                if(i!=0){var title=new Label{Text=new[]{"时域波形","功率谱密度","精密单频测量","数学统计"}[i],AutoSize=true,Location=new Point(9,6),ForeColor=Color.FromArgb(30,64,120),Font=new Font(Font,FontStyle.Bold)};pane.Controls.Add(title);title.BringToFront();}
            }
            canvas.Controls.Add(stack); canvas.Resize+=delegate{SizeStack();};workbench.Controls.Add(canvas);workbench.Controls.Add(rail);
        }
        int StatisticsHeight(){return Math.Max(105,Math.Min(155,32+26*statistics.Rows.GetRowCount(DataGridViewElementStates.Visible)));}
        void SizeStack()
        {
            var plots=panes.Take(3).Where(p=>p.Parent==stack).ToArray();
            int minHeight=expanded>=0?0:panes.Where((p,i)=>(mask&(1<<i))!=0).Sum(p=>p==statisticsPanel?StatisticsHeight()+7:228);
            int height=Math.Max(minHeight,canvas.ClientSize.Height-6);
            // Preserve splitter proportions when resizing the window.
            if(plots.Length>1 && height!=stack.Height && expanded<0)
            {
                int fixedHeight=stack.Controls.OfType<Splitter>().Sum(s=>s.Height);
                if(statisticsPanel.Parent==stack)fixedHeight+=statisticsPanel.Height;
                int oldSpace=Math.Max(1,plots.Sum(p=>p.Height-185));
                int newSpace=Math.Max(0,height-fixedHeight-185*plots.Length);
                foreach(var plot in plots.Skip(1))
                    plot.Height=185+(int)((long)(plot.Height-185)*newSpace/oldSpace);
            }
            stack.Size=new Size(Math.Max(1,canvas.ClientSize.Width-6),height);
        }
        void SyncPanels()
        {
            if(panes.Count==0)return;
            bool edit=!busy||continuous||analyzing;
            bool welch=method.SelectedIndex==1,points=method.SelectedIndex==2;
            resolution.Parent.Visible=welch;
            overlap.Parent.Visible=welch||points;
            fftSize.Parent.Visible=points;
            resolution.Enabled=edit&&welch;
            overlap.Enabled=edit&&(welch||points);
            fftSize.Enabled=edit&&points;
            UpdateRangeFields();
            foreach(DataGridViewRow row in statistics.Rows)
            {
                int channelIndex=row.Index;
                bool shown=channelIndex<captureMask.Length && captureMask[channelIndex] && channelSettings[channelIndex].StatsEnabled;
                if(row.Visible==shown)continue;
                if(!shown && statistics.CurrentRow==row)statistics.CurrentCell=null;
                row.Visible=shown;
            }
            int next=0;
            for(int i=0;i<channelSettings.Length;i++)if(i<captureMask.Length&&captureMask[i]){
                var c=channelSettings[i];next|=(c.TimeEnabled?1:0)|(c.PsdEnabled?2:0)|(lockSettings[i].Enabled?4:0)|(c.StatsEnabled?8:0);
            }
            if(mask==next)return;mask=next;
            if(expanded>=0&&(mask&(1<<expanded))==0)expanded=-1;
            canvas.AutoScrollPosition=Point.Empty;stack.SuspendLayout();
            foreach(var split in stack.Controls.OfType<Splitter>().ToArray())split.Dispose();
            stack.Controls.Clear();SizeStack();
            if(mask==0)stack.Controls.Add(empty);
            int plots=Enumerable.Range(0,3).Count(i=>(mask&(1<<i))!=0);
            int statsHeight=StatisticsHeight();
            int plotHeight=(stack.Height-((mask&8)!=0?statsHeight+7:0)+7)/Math.Max(1,plots)-7;
            bool first=true;
            for(int i=0;i<4;i++)if((mask&(1<<i))!=0&&(expanded<0||expanded==i))
            {
                Control pane=panes[i];pane.Dock=first?DockStyle.Fill:DockStyle.Bottom;
                pane.MinimumSize=new Size(0,i==3?105:185);
                if(!first)pane.Height=i==3?statsHeight:plotHeight;
                foreach(Button button in pane.Controls.OfType<Button>())if((string)button.Tag=="zoom")button.Text=expanded<0?"放大":"还原";
                if(!first)stack.Controls.Add(new Splitter{Dock=DockStyle.Bottom,Height=7,MinSize=120,MinExtra=185});
                stack.Controls.Add(pane);first=false;
            }
            stack.ResumeLayout(true);
        }
    }
}
