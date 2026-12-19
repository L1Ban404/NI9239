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
        readonly FlowLayoutPanel rail=new FlowLayoutPanel{Dock=DockStyle.Left,Width=346,AutoScroll=true,WrapContents=false,FlowDirection=FlowDirection.TopDown,Padding=new Padding(6)};
        readonly Panel canvas=new Panel{Dock=DockStyle.Fill,AutoScroll=true,Padding=new Padding(6)};
        readonly Panel stack=new Panel();
        readonly CheckBox psd=new CheckBox{Text="频谱",AutoSize=true},stats=new CheckBox{Text="统计",AutoSize=true};
        readonly CheckBox logX=new CheckBox{Text="对数频率",AutoSize=true},linearY=new CheckBox{Text="线性功率",AutoSize=true};
        readonly ComboBox method=Combo(146);
        readonly NumericUpDown overlap=Number(50,0,95,1,105);
        readonly Label empty=new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,ForeColor=Color.SlateGray,BackColor=Color.White,Text="仅采集数据\r\n\r\n在左侧选择通道，开启时域、频谱、统计或单频测量。"};
        readonly List<Control> panes=new List<Control>();
        int expanded=-1, mask=-1;
        Button toneDetails,rangeDetails;
        bool showToneDetails,showRangeDetails;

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
            content.Dock=DockStyle.None; content.Padding=new Padding(8);
            content.MinimumSize=new Size(302,0);content.MaximumSize=new Size(302,0);
            content.Visible=open;
            Button header=Button("",delegate{content.Visible=!content.Visible;});
            header.Margin=new Padding(3,6,3,1);header.AutoSize=false;header.Width=302;header.Height=35;header.TextAlign=ContentAlignment.MiddleLeft;
            header.Text=(open?"−  ":"＋  ")+title;
            content.VisibleChanged+=delegate{header.Text=(content.Visible?"−  ":"＋  ")+title;};
            rail.Controls.Add(header);rail.Controls.Add(content);
        }
        void AddSwitches(FlowLayoutPanel input,FlowLayoutPanel freq)
        {
            input.Controls.RemoveAt(0);freq.Controls.RemoveAt(0);
            visible.Text="时域";visible.Margin=psd.Margin=stats.Margin=new Padding(4,8,10,8);
            input.Controls.Add(psd);input.Controls.Add(stats);
            input.Controls.SetChildIndex(psd,2);input.Controls.SetChildIndex(stats,3);
            input.SetFlowBreak(input.Controls[0],true);input.SetFlowBreak(stats,true);
            frequencyMin.Increment=frequencyMax.Increment=.001m;
            method.Items.AddRange(new object[]{"全记录 · 高分辨率","Welch · 目标间隔","原采样率 · 点数"});
            method.SelectedIndex=0;
            Field(freq,"计算模式",method,dataControls);Field(freq,"重叠率 %",overlap,dataControls);
            freq.Controls.SetChildIndex(method.Parent,0);freq.Controls.SetChildIndex(overlap.Parent,1);
            freq.SetFlowBreak(frequencyMax.Parent,true);
            freq.Controls.Add(logX);freq.Controls.Add(linearY);
            foreach(CheckBox box in new[]{psd,stats}){dataControls.Add(box);box.CheckedChanged+=delegate{if(!suppress)SaveEditor();};}
            foreach(CheckBox box in new[]{logX,linearY})box.CheckedChanged+=delegate{if(displayedData!=null)RenderData(displayedData,false);};
            method.SelectedIndexChanged+=delegate{if(!suppress){SaveEditor();SyncPanels();}};
            overlap.ValueChanged+=delegate{if(!suppress)SaveEditor();};
        }
        void LoadSpectrum(ChannelProcessingOptions c)
        {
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
            var lockArea=new Panel();lockSummary.Dock=DockStyle.Right;lockSummary.Width=310;
            lockArea.Controls.Add(lockPlot);lockArea.Controls.Add(lockSummary);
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
        void SizeStack(){int h=expanded>=0?0:panes.Where((p,i)=>(mask&(1<<i))!=0).Sum(p=>p==statisticsPanel?162:228);stack.Size=new Size(Math.Max(1,canvas.ClientSize.Width-18),Math.Max(h,canvas.ClientSize.Height-14));}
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
            int next=0;
            for(int i=0;i<channelSettings.Length;i++)if(i<captureMask.Length&&captureMask[i]){
                var c=channelSettings[i];next|=(c.TimeEnabled?1:0)|(c.PsdEnabled?2:0)|(lockSettings[i].Enabled?4:0)|(c.StatsEnabled?8:0);
            }
            if(mask==next)return;mask=next;
            if(expanded>=0&&(mask&(1<<expanded))==0)expanded=-1;
            canvas.AutoScrollPosition=Point.Empty;stack.SuspendLayout();SizeStack();
            foreach(var split in stack.Controls.OfType<Splitter>().ToArray())split.Dispose();
            stack.Controls.Clear();
            if(mask==0)stack.Controls.Add(empty);
            bool first=true;
            for(int i=0;i<4;i++)if((mask&(1<<i))!=0&&(expanded<0||expanded==i))
            {
                Control pane=panes[i];pane.Dock=first?DockStyle.Fill:DockStyle.Bottom;
                pane.MinimumSize=new Size(0,i==3?105:185);
                if(!first)pane.Height=i==3?155:220;
                foreach(Button button in pane.Controls.OfType<Button>())if((string)button.Tag=="zoom")button.Text=expanded<0?"放大":"还原";
                if(!first)stack.Controls.Add(new Splitter{Dock=DockStyle.Bottom,Height=7,MinSize=120,MinExtra=185});
                stack.Controls.Add(pane);first=false;
            }
            stack.ResumeLayout(true);
        }
    }
}
