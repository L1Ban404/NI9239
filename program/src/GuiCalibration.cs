using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;

namespace Ni9239
{
    public sealed partial class MainWindow
    {
        bool calibrating;
        // A null record snapshot means uncalibrated even when this run has a calibration.
        CalibrationProfile appliedCalibration;
        CalibrationProfile ActiveCalibration(){return currentShort==null?calibration:appliedCalibration;}

        void OpenCalibration()
        {
            if(busy || calibrating)return;
            calibrating=true;
            try
            {
                using(var dialog=new CalibrationEditor(calibration))
                {
                    if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                    ApplyCalibration(dialog.Result);
                }
            }
            finally{calibrating=false;}
        }

        void ApplyCalibration(CalibrationProfile value)
        {
            if(value!=null)value.Validate();
            calibration=appliedCalibration=value;
            dirty|=lastSession!=null;
            ClearResults();
            dataConfiguration=ComputationalDataConfiguration();
            RequestAutomaticAnalysis();
            CaptureMessage=value==null?"已恢复默认校准。":"校准已应用，保存记录时会一并保存参数。";
        }
    }

    internal sealed class LossChart : Control
    {
        readonly List<double[]> batches=new List<double[]>();
        internal LossChart()
        {
            DoubleBuffered=true; Dock=DockStyle.Fill; BackColor=Color.FromArgb(247,250,254);
            AccessibleName="每次采集的拟合损失";Margin=new Padding(3,6,3,6);
        }
        internal void Clear(){batches.Clear();Invalidate();}
        internal void Append(double[] series){batches.Add(series);Invalidate();}
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            int h=Font.Height, left=h*3, right=Width-h, top=2*h, bottom=Height-h*2;
            if(right<=left || bottom<=top)return;
            Color ink=Color.FromArgb(56,78,108);
            TextRenderer.DrawText(g,"拟合损失   ·   每条曲线对应一次采集，圆点表示最终误差",Font,new Point(h/2,h/3),ink);
            if(batches.Count==0)
            {
                TextRenderer.DrawText(g,"等待采集标准正弦信号",Font,ClientRectangle,Color.SlateGray,
                    TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
                return;
            }
            double floor=-6;
            foreach(var batch in batches)
                foreach(double v in batch)if(v<1e-6)floor=Math.Min(floor,3*Math.Floor(Math.Log10(Math.Max(1e-15,v))/3));
            using(var grid=new Pen(Color.FromArgb(216,227,241)))
            using(var line=new Pen(Color.FromArgb(34,99,222),Math.Max(1.6f,h*.11f)))
            {
                Func<double,float> ordinate=log=>top+(float)(log/floor)*(bottom-top);
                for(int power=0;power>=floor;power-=3)
                {
                    int y=(int)ordinate(power);
                    g.DrawLine(grid,left,y,right,y);
                    string label=power==0?"1":(power==floor?"≤":"")+"1e"+power;
                    TextRenderer.DrawText(g,label,Font,new Rectangle(0,y-h/2,left,h+2),ink,TextFormatFlags.Right|TextFormatFlags.NoPadding);
                }
                g.SmoothingMode=SmoothingMode.AntiAlias;
                float step=(right-left)/(float)batches.Count;
                for(int j=0;j<batches.Count;j++)
                {
                    var data=batches[j];
                    var points=new PointF[data.Length];
                    for(int i=0;i<data.Length;i++)
                        points[i]=new PointF(left+step*(j+.06f+.88f*i/(data.Length-1)),ordinate(Math.Log10(Math.Max(1e-15,data[i]))));
                    g.DrawLines(line,points);
                    var end=points[points.Length-1];
                    g.FillEllipse(Brushes.Teal,end.X-3,end.Y-3,6,6);
                    TextRenderer.DrawText(g,"#"+(j+1),Font,new Rectangle(left+(int)(step*j),bottom+5,(int)step,h+3),ink,TextFormatFlags.HorizontalCenter);
                }
            }
        }
    }

    internal sealed class CalibrationEditor : Form
    {
        readonly ComboBox device=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
        readonly ComboBox input=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
        readonly TextBox hz=new TextBox{Text="1000"},peak=new TextBox{Text="1"};
        readonly Label result=new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,ForeColor=Color.FromArgb(29,78,160)};
        readonly Button fit=ActionButton("开始校准"),apply=ActionButton("应用"),reset=ActionButton("恢复本通道"),
            clear=ActionButton("全部恢复"),refresh=ActionButton("刷新"),close=ActionButton("关闭");
        readonly LossChart chart=new LossChart();
        readonly CalibrationProfile profile;
        readonly HoverHelp help=new HoverHelp();
        CancellationTokenSource stop;
        bool closePending;
        SineReference measured;
        internal CalibrationProfile Result;
        internal Func<CaptureOptions,CancellationToken,SessionInfo> Acquire=(options,token)=>Acquisition.Run(options,token,null,null);
        int Channel {get{return input.SelectedIndex;}}
        static Button ActionButton(string text)
        {
            var b=new Button{Text=text,AutoSize=true,MinimumSize=new Size(68,32),FlatStyle=FlatStyle.Flat,BackColor=Color.White};
            b.FlatAppearance.BorderColor=Color.FromArgb(198,211,229);
            return b;
        }
        internal CalibrationEditor(CalibrationProfile existing)
        {
            profile=existing??new CalibrationProfile();
            Text="正弦校准";StartPosition=FormStartPosition.CenterParent;
            Font=new Font("Microsoft YaHei UI",9.5F);BackColor=Color.White;
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            ClientSize=new Size(736,500);MinimumSize=new Size(700,470);
            Padding=new Padding(14,10,14,4);
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=5,RowCount=6};
            foreach(float w in new[]{34,14,24,28})layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,w));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            foreach(int h in new[]{30,23,40,0,64,44})
                layout.RowStyles.Add(h==0?new RowStyle(SizeType.Percent,100):new RowStyle(SizeType.Absolute,h));
            Controls.Add(layout);help.Attach(this);
            var intro=new Label{Dock=DockStyle.Fill,Text="将标准正弦信号接入所选通道。校准独立采集，验证通过后点击“应用”。"};
            layout.Controls.Add(intro,0,0);layout.SetColumnSpan(intro,5);
            Control[] fields={device,input,hz,peak};
            string[] titles={"采集设备","通道","标准频率 / Hz","标准峰值 / V"};
            for(int i=0;i<fields.Length;i++)
            {
                var label=new Label{Text=titles[i],AutoSize=true};
                layout.Controls.Add(label,i,1);layout.Controls.Add(fields[i],i,2);
                fields[i].Dock=DockStyle.Top;fields[i].AccessibleName=titles[i];help.BindLabel(label,fields[i]);
            }
            layout.Controls.Add(refresh,4,2);
            layout.Controls.Add(chart,0,3);layout.SetColumnSpan(chart,5);
            layout.Controls.Add(result,0,4);layout.SetColumnSpan(result,5);
            var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false};
            layout.Controls.Add(bar,0,5);layout.SetColumnSpan(bar,5);
            bar.Controls.AddRange(new Control[]{close,apply,fit,reset,clear});
            fit.BackColor=Color.FromArgb(37,99,235);fit.ForeColor=Color.White;
            CancelButton=close;
            help.SetStatus("仅本次运行生效   ·   校准参数随测量记录保存   ·   不写入采集卡");
            help.Bind(device,"校准使用独立采集任务，不改变主窗口的设备和采样设置。");
            help.Bind(refresh,"连接后重新查找 NI 9239。");
            help.Bind(input,"只采集接入标准信号的物理通道。");
            help.Bind(hz,"填写已知的正弦频率，低频信号会自动延长采样时间。");
            help.Bind(peak,"输入正弦交流分量的峰值，即峰峰值的一半。");
            help.Bind(chart,"从左到右反复调整同一段波形的拟合参数。曲线越低，拟合的正弦波越接近实测波形。");
            help.Bind(fit,()=>stop==null?"自动采样、拟合并用新数据独立验证。":"停止采集并丢弃本次校准结果。");
            help.Bind(apply,"重算已打开的数据并用于本次运行的后续采样。按 Ctrl+S 保存记录时一并保存校准参数。");
            help.Bind(reset,"恢复当前通道的增益，若它提供时基则改用其他已校准通道或默认时基。");
            help.Bind(clear,"恢复全部通道增益和时基，并重新处理已打开的数据。");
            help.Bind(close,"放弃本次校准，保留原有系数。");
            input.Items.AddRange(new object[]{"ai0","ai1","ai2","ai3"});
            input.SelectedIndexChanged+=delegate{
                var previous=profile.Inputs[Channel];
                hz.Text=previous==null?"1000":previous.KnownHz.ToString("R");
                peak.Text=previous==null?"1":previous.KnownPeakV.ToString("R");
                InvalidatePreview();
            };
            hz.TextChanged+=delegate{InvalidatePreview();};peak.TextChanged+=delegate{InvalidatePreview();};
            device.SelectedIndexChanged+=delegate{InvalidatePreview();};
            refresh.Click+=delegate{RefreshDevices();};
            fit.Click+=async delegate{if(stop!=null)CancelRun();else await Measure();};
            apply.Click+=delegate{if(measured!=null)Finish(profile.With(Channel,measured));};
            reset.Click+=delegate{Finish(profile.With(Channel,null));};
            clear.Click+=delegate{Finish(null);};
            close.Click+=delegate{Close();};
            input.SelectedIndex=0;
            RefreshDevices();
            FormClosing+=delegate(object sender,FormClosingEventArgs e){
                if(stop!=null){e.Cancel=true;closePending=true;CancelRun();}
            };
        }

        void RefreshDevices()
        {
            string old=device.Text;
            device.Items.Clear();
            InvalidatePreview();
            try
            {
                foreach(var info in Acquisition.ListDevices())
                    if(info.Product.Contains("9239") && info.Channels.Length>=4)device.Items.Add(info.Name);
                if(device.Items.Count>0)device.SelectedIndex=Math.Max(0,device.Items.IndexOf(old));
                else result.Text="未发现 NI 9239。连接采集卡后点击“刷新”。";
            }
            catch(Exception e){result.Text="无法读取采集卡，请检查 NI-DAQmx。\r\n"+e.Message;}
        }
        void Finish(CalibrationProfile updated){Result=updated;DialogResult=DialogResult.OK;}
        void UpdateButtons()
        {
            bool idle=stop==null;
            refresh.Enabled=device.Enabled=input.Enabled=hz.Enabled=peak.Enabled=idle;
            fit.Text=idle?"开始校准":"停止校准";
            fit.Enabled=idle?device.SelectedIndex>=0:!stop.IsCancellationRequested;
            apply.Enabled=idle && measured!=null;
            clear.Enabled=idle && profile.ClockChannel>=0;
            reset.Enabled=clear.Enabled && profile.Inputs[Channel]!=null;
        }
        void InvalidatePreview()
        {
            measured=null;chart.Clear();UpdateButtons();
            result.Text=profile.ClockChannel<0?"本次运行尚未校准。":String.Format("本次运行    ai{0} 增益 ×{1:G10}    共用时基 ×{2:G12}",Channel,
                profile.Inputs[Channel]!=null?profile.Inputs[Channel].Gain:1,profile.RateFactor);
            if(device.SelectedIndex<0)result.Text+="\r\n连接 NI 9239 后点击“刷新”。";
        }
        void CancelRun()
        {
            stop.Cancel();fit.Enabled=false;result.Text="正在停止并释放采集卡…";
        }
        async Task Measure()
        {
            int channel=Channel;
            double f,p;
            CaptureOptions plan;
            InvalidatePreview();
            try
            {
                if(!Double.TryParse(hz.Text,out f) || !Double.TryParse(peak.Text,out p))
                    throw new ArgumentException("请填写有效的标准频率和峰值。");
                plan=CalibrationRun.Plan(device.Text,channel,f,p);
            }
            catch(ArgumentException e){result.Text=e.Message;return;}
            var owner=stop=new CancellationTokenSource();
            var token=owner.Token;
            var run=new CalibrationRun();
            UpdateButtons();
            try
            {
                Action<int,string,double[]> update=(batch,state,losses)=>{
                    Invoke(new Action(delegate{
                        if(stop!=owner || token.IsCancellationRequested)return;
                        if(losses!=null)chart.Append(losses);
                        result.Text=state;
                    }));
                };
                var r=await Task.Run(()=>run.Run(plan,channel,f,p,token,Acquire,update),token);
                token.ThrowIfCancellationRequested();
                profile.With(channel,r);
                measured=r;
                result.Text=String.Format("验证通过    实测 {0:G9} Hz    {1:G8} V    验证偏差 {2:F2} ppm / {3:F4}%\r\nai{4} 增益 ×{5:G10}    共用时基 ×{6:G10}    等待应用",
                    r.MeasuredHz,r.MeasuredPeakV,run.ClockError*1e6,run.GainError*100,channel,r.Gain,r.RateFactor);
            }
            catch(OperationCanceledException){result.Text="已停止，原有校准保持不变。";}
            catch(Exception e){result.Text=e.Message;}
            finally
            {
                stop=null;owner.Dispose();UpdateButtons();
                if(closePending)Close();
            }
        }
    }
}
