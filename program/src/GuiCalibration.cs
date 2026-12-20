using System;
using System.Drawing;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;

namespace Ni9239
{
    public sealed partial class MainWindow
    {
        CalibrationProfile appliedCalibration;
        CalibrationProfile ActiveCalibration()
        {
            if(currentShort!=null)
            {
                if(currentShort.ProcessingApplied)return appliedCalibration;
                return calibration!=null && calibration.Matches(currentShort)?calibration:null;
            }
            if(calibration==null || devices.SelectedIndex<0)return null;
            return devices.SelectedIndex<deviceKeys.Count && String.Equals(calibration.DeviceKey,deviceKeys[devices.SelectedIndex],StringComparison.OrdinalIgnoreCase)?calibration:null;
        }

        void OpenCalibration()
        {
            if(busy)return;
            bool raw=currentShort!=null && !currentShort.ProcessingApplied && currentShort.SampleCount>0;
            var profile=raw && (calibration==null || !calibration.Matches(currentShort))?
                new CalibrationProfile{DeviceKey=CalibrationProfile.Key(currentShort)}:calibration;
            if(currentShort!=null && currentShort.ProcessingApplied)profile=appliedCalibration;
            using(var dialog=new CalibrationEditor(currentShort,profile,editorChannel,(double)from.Value,(double)to.Value))
            {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                calibration=dialog.Result;
            }
            dirty|=lastSession!=null;
            dataConfiguration=ComputationalDataConfiguration();
            RequestAutomaticAnalysis();
            CaptureMessage=calibration==null?"已恢复默认校准。":"已应用软件校准。保存配置后可用 Ctrl+L 重新加载。";
        }
    }

    internal sealed class CalibrationEditor : Form
    {
        readonly ComboBox input=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=135};
        readonly TextBox hz=new TextBox{Text="1000",Width=143},peak=new TextBox{Text="1",Width=143};
        readonly Label result=new Label{Dock=DockStyle.Fill,ForeColor=Color.FromArgb(29,78,160)};
        readonly Button fit=ActionButton("测量"),apply=ActionButton("应用"),reset=ActionButton("恢复本通道"),clear=ActionButton("全部恢复");
        readonly CancellationTokenSource stop=new CancellationTokenSource();
        readonly SessionInfo raw;
        readonly CalibrationProfile profile;
        readonly double begin,end;
        SineReference measured;
        internal CalibrationProfile Result;
        int Channel { get { return input.SelectedIndex; } }
        static Button ActionButton(string text)
        {
            var b=new Button{Text=text,AutoSize=true,MinimumSize=new Size(68,32),FlatStyle=FlatStyle.Flat,BackColor=Color.White};
            b.FlatAppearance.BorderColor=Color.FromArgb(198,211,229);
            return b;
        }
        internal CalibrationEditor(SessionInfo session,CalibrationProfile existing,int selected,double start,double finish)
        {
            raw=session;profile=existing;begin=start;end=finish;
            if(profile==null && raw!=null && !raw.ProcessingApplied)
                profile=new CalibrationProfile{DeviceKey=CalibrationProfile.Key(raw)};
            Text="正弦校准";StartPosition=FormStartPosition.CenterParent;
            Font=new Font("Microsoft YaHei UI",9.5F);BackColor=Color.White;
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=MinimizeBox=false;
            ClientSize=new Size(578,350);Padding=new Padding(15,14,15,4);
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=6};
            for(int i=0;i<3;i++)layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));
            foreach(int h in new[]{47,24,38,42,91,41})layout.RowStyles.Add(new RowStyle(SizeType.Absolute,h));
            Controls.Add(layout);
            var help=new HoverHelp();help.Attach(this);
            var intro=new Label{Dock=DockStyle.Fill,Text=raw!=null && raw.ProcessingApplied?
                "已保存记录的校准参数仅供查看。重新校准请采集新的正弦波。":raw==null?
                "请先用已知正弦波完成一次单次采样。已处理记录不能再次校准。":
                "选取至少 5 个稳定周期。输入正弦峰值（峰峰值的一半）。\r\n测量使用当前分析区间的原始电压。"};
            layout.Controls.Add(intro,0,0);layout.SetColumnSpan(intro,3);
            Control[] fields={input,hz,peak};
            string[] titles={"物理通道","标准频率 / Hz","标准峰值 / V"};
            for(int i=0;i<3;i++)
            {
                var label=new Label{Text=titles[i],AutoSize=true};
                layout.Controls.Add(label,i,1);layout.Controls.Add(fields[i],i,2);fields[i].AccessibleName=titles[i];
                help.BindLabel(label,fields[i]);
            }
            input.Items.AddRange(new object[]{"ai0","ai1","ai2","ai3"});
            var note=new Label{Dock=DockStyle.Fill,ForeColor=Color.SlateGray,
                Text="增益只修正所选通道。频率修正共用时基，影响同一设备的所有通道。软件校准随配置保存，不写入硬件。"};
            layout.Controls.Add(note,0,3);layout.SetColumnSpan(note,3);
            layout.Controls.Add(result,0,4);layout.SetColumnSpan(result,3);
            var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false};
            layout.Controls.Add(bar,0,5);layout.SetColumnSpan(bar,3);
            var cancel=ActionButton("取消");cancel.DialogResult=DialogResult.Cancel;CancelButton=cancel;
            bar.Controls.AddRange(new Control[]{cancel,apply,fit,reset,clear});
            help.Bind(input,"选择校准信号接入的物理通道。");
            help.Bind(hz,"输入已知正弦频率。应用后更新所有通道的采样时基。");
            help.Bind(peak,"输入正弦交流分量的峰值，等于有效值乘 √2。");
            help.Bind(fit,"对原始电压拟合频率、正弦分量与直流偏置，最多取区间前 50 万点。");
            help.Bind(apply,"采用上方预览系数，重新处理当前记录。");
            help.Bind(reset,"移除此通道的增益。若它提供时基，改用其余已校准通道或恢复默认。");
            help.Bind(clear,"清除本次运行中的全部校准系数。");
            help.Bind(cancel,"放弃更改。");
            input.SelectedIndexChanged+=delegate{
                var previous=profile==null?null:profile.Inputs[Channel];
                hz.Text=previous==null?"1000":previous.KnownHz.ToString("R");
                peak.Text=previous==null?"1":previous.KnownPeakV.ToString("R");
                InvalidatePreview();
            };
            hz.TextChanged+=delegate{InvalidatePreview();};peak.TextChanged+=delegate{InvalidatePreview();};
            fit.Click+=async delegate{await Measure();};
            apply.Click+=delegate{if(measured!=null)Finish(profile.With(Channel,measured));};
            reset.Click+=delegate{Finish(profile.With(Channel,null));};
            clear.Click+=delegate{Finish(null);};
            input.SelectedIndex=selected>=0 && selected<4?selected:0;
            FormClosing+=delegate{stop.Cancel();};
            Disposed+=delegate{stop.Dispose();};
        }
        void Finish(CalibrationProfile updated){Result=updated;DialogResult=DialogResult.OK;}
        void InvalidatePreview()
        {
            measured=null;apply.Enabled=false;
            bool readOnly=raw!=null && raw.ProcessingApplied;
            bool enabled=raw!=null && raw.SampleCount>0 && !readOnly && SessionIO.IsChannelEnabled(raw,Channel);
            hz.Enabled=peak.Enabled=fit.Enabled=enabled;
            bool active=profile!=null && profile.ClockChannel>=0;
            clear.Enabled=active && !readOnly;
            reset.Enabled=clear.Enabled && profile.Inputs[Channel]!=null;
            result.Text=active?String.Format("当前设备 {0}    ai{1} 增益 ×{2:G10}\r\n共用时基 ×{3:G12}（来自 ai{4}）",
                profile.DeviceKey,Channel,profile.Inputs[Channel]!=null?profile.Inputs[Channel].Gain:1,profile.RateFactor,profile.ClockChannel):"当前使用原始采样率和电压。";
            if(!readOnly && !enabled && raw!=null)result.Text+="\r\n所选通道没有采样数据。";
        }
        async Task Measure()
        {
            double f,p;
            if(!Double.TryParse(hz.Text,out f) || !Double.TryParse(peak.Text,out p))
            {result.Text="请填写有效的标准频率和峰值。";return;}
            int channel=Channel;
            double rate=raw.Rate*profile.RateFactor;
            var token=stop.Token;
            input.Enabled=hz.Enabled=peak.Enabled=fit.Enabled=reset.Enabled=clear.Enabled=apply.Enabled=false;
            result.Text="正在拟合原始正弦信号…";
            try
            {
                var r=await Task.Run(()=>AnalysisEngine.CalibrateSine(raw,channel,begin,end,f,p,rate,token),token);
                if(token.IsCancellationRequested)return;
                InvalidatePreview();
                profile.With(channel,r);
                measured=r;apply.Enabled=true;
                result.Text=String.Format("实测 {0:G9} Hz    峰值 {1:G8} V    拟合度 {2:P3}\r\nai{3} 增益 ×{4:G10}    共用时基 ×{5:G10}\r\n修正后采样率 {6:G10} S/s    使用 {7:N0} 点",
                    r.MeasuredHz,r.MeasuredPeakV,r.FitFraction,channel,r.Gain,r.RateFactor,raw.Rate*r.RateFactor,r.Samples);
            }
            catch(Exception e){if(!token.IsCancellationRequested){InvalidatePreview();result.Text=e.Message;}}
            finally{if(!token.IsCancellationRequested)input.Enabled=true;}
        }
    }
}
