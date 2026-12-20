using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Ni9239
{
    public sealed partial class MainWindow
    {
        // Keep the manual editor's value intact while showing the effective
        // result. UI refreshes must not feed computed values back into inputs.
        readonly Dictionary<Control,CheckBox> automatic=new Dictionary<Control,CheckBox>();
        readonly Dictionary<Control,Label> effective=new Dictionary<Control,Label>();
        void AutomaticField(FlowLayoutPanel bar,string title,Control editor,List<Control> group)
        {
            editor.Width=138;
            Field(bar,title,editor,group);
            var parent=editor.Parent;
            var toggle=new CheckBox{Text="自动",AutoSize=true,Checked=true,ForeColor=Color.FromArgb(32,91,183)};
            toggle.Location=new Point(parent.Width-toggle.PreferredSize.Width,0);
            parent.Controls[0].Width=toggle.Left;
            parent.Controls.Add(toggle);
            var value=new StatusLabel{Bounds=editor.Bounds,TextAlign=ContentAlignment.MiddleLeft,Text="等待计算",
                BackColor=Color.FromArgb(238,245,255),ForeColor=Color.FromArgb(29,78,160)};
            value.EnabledChanged+=delegate{
                value.BackColor=value.Enabled?Color.FromArgb(238,245,255):SystemColors.Control;
            };
            parent.Controls.Add(value);
            automatic.Add(editor,toggle);effective.Add(editor,value);
            group.Add(toggle);
            help.Bind(toggle,()=>toggle.Checked?"取消自动，恢复上次手动值。":"自动计算此参数，保留手动值。");
            help.Bind(value,()=>title+" · 自动 · "+value.Text+"。取消自动可手动输入。");
            toggle.CheckedChanged+=delegate{
                ToggleEditor(editor,toggle.Checked);
                if(suppress)return;
                if(group==measurementControls)SaveMeasurementEditor("lockin");
                else SaveEditor();
            };
            ToggleEditor(editor,true);
        }
        void ToggleEditor(Control editor,bool auto)
        {
            automatic[editor].Checked=auto;
            editor.Visible=!auto;
            effective[editor].Visible=auto;
            effective[editor].Text="等待计算";
        }
        void Actual(Control editor,Dictionary<string,object> row,string key,string unit,double factor=1)
        {
            object number;
            effective[editor].Text=row.TryGetValue(key,out number) && number!=null?
                (Convert.ToDouble(number,Inv)*factor).ToString("G7",Inv)+" "+unit:"暂无结果";
        }
        void ResetActual()
        {
            foreach(var value in effective.Values)value.Text="等待计算";
        }
        string RecommendSampling(out double suggested,out double proposed)
        {
            double top=0,minRate=0;
            bool band=false;
            var messages=new List<string>();
            foreach(var c in channelSettings.Where(c=>captureMask[c.Channel]))
            {
                if(c.PsdEnabled && c.ExplicitBand){band=true;top=Math.Max(top,c.FrequencyMaximum);}
                if(c.Enabled)minRate=Math.Max(minRate,2*Math.Max(c.Cutoff,c.Filter=="bandpass"?c.HighCutoff:0));
            }
            foreach(var m in lockSettings.Where(m=>m.Enabled && m.ExplicitFrequency && captureMask[m.Channel]))
            {
                double f=m.Frequency+((m.Method=="search"||m.Method=="power")?m.HalfWidthHz():0);
                top=Math.Max(top,f);minRate=Math.Max(minRate,f/.45);band=true;
            }
            // NI 9239 internal timebase, 12.8 MHz / (256*n), n=1..31.
            // https://download.ni.com/support/manuals/375939b_02.pdf pp. 6-8
            suggested=0;
            bool needCycles=channelSettings.Any(c=>captureMask[c.Channel] && c.StatsEnabled);
            for(int n=31;band && n>=1;n--)
            {
                double fs=50000.0/n;
                if(fs*.453>=top && fs>minRate && (!needCycles || fs>=6*top)){suggested=fs;break;}
            }
            if(!band)messages.Add("未明确目标带宽。请设置频谱上限或单频目标，采样率保持不变。");
            else if(suggested==0)messages.Add("当前设备没有同时满足带宽、滤波和整周期测频点数要求的建议档，请检查参数。");
            else messages.Add("覆盖 "+top.ToString("G7",Inv)+" Hz 的最低建议档为 "+suggested.ToString("G9",Inv)+" S/s。仅考虑已指定频带，观察谐波请预留带宽。实际采样率以设备回读为准。");
            double durationNeeded=0,fsUse=suggested>0?suggested:RequestedRate();
            Action<double,double,double> require=(begin,end,duration)=>{
                double finish=begin+duration;
                if(end>0 && finish>end)messages.Add("固定终点限制了有效时长，请将分析终点扩大到至少 "+finish.ToString("G6",Inv)+" s。");
                else durationNeeded=Math.Max(durationNeeded,finish);
            };
            foreach(var c in channelSettings.Where(c=>captureMask[c.Channel] && c.PsdEnabled &&
                (c.ExplicitBand || (c.SpectrumMode=="welch" && !c.AutoSpacing) || (c.SpectrumMode=="points" && !c.AutoFft))))
            {
                double span=64/fsUse;
                if(c.SpectrumMode=="welch" && !c.AutoSpacing && c.TargetHz>0)span=Math.Max(span,1.05/c.TargetHz);
                if(c.SpectrumMode=="points" && !c.AutoFft)span=Math.Max(span,c.FftSize/fsUse);
                if(c.ExplicitBand && c.FrequencyMaximum>0)span=Math.Max(span,1/(c.FrequencyMaximum-c.FrequencyMinimum));
                require((double)from.Value,(double)to.Value,span);
            }
            foreach(var m in lockSettings.Where(m=>m.Enabled && m.ExplicitFrequency && captureMask[m.Channel]))
            {
                double end=(double)to.Value;
                if(m.EndSeconds>0 && (end==0 || end>m.EndSeconds))end=m.EndSeconds;
                require(Math.Max((double)from.Value,m.StartSeconds),end,
                    Math.Max(32/m.Frequency,Math.Max(8*m.SegmentSeconds,m.Method=="external"?m.TrackingSeconds:0)));
            }
            proposed=Math.Ceiling(durationNeeded*1000)/1000;
            bool extend=proposed>(double)seconds.Value && proposed<=(double)seconds.Maximum;
            if(proposed>0)messages.Add("按有效区间估算采样至少 "+proposed.ToString("G10",Inv)+" s。"+(extend?"建议延长采样。":proposed>(double)seconds.Maximum?"超出可设时长。":"当前时长已覆盖。"));
            else messages.Add("暂无时长建议。指定目标频率或频谱间隔可估算时长。");
            return string.Join("\r\n\r\n",messages.Distinct());
        }

        void SamplingAdvice()
        {
            CommitEditor();SaveMeasurementEditor("lockin");
            double suggested,proposed;
            string note=RecommendSampling(out suggested,out proposed);
            bool extend=proposed>(double)seconds.Value && proposed<=(double)seconds.Maximum;
            bool change=(suggested>0 && Math.Abs(suggested-RequestedRate())>.00001)||extend;
            if(!change){MessageBox.Show(this,note,"采样建议",MessageBoxButtons.OK,MessageBoxIcon.Information);return;}
            note+="\r\n\r\n应用到后续采样？  "+(suggested>0?suggested.ToString("G9",Inv):rate.Text)+" S/s  ·  "+
                (extend?proposed:(double)seconds.Value).ToString("G10",Inv)+" s";
            if(MessageBox.Show(this,note,"采样建议",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(suggested>0)rate.Text=suggested.ToString("G12",Inv);
            if(extend)seconds.Value=(decimal)proposed;
            PublishPlan();
        }
    }
}
