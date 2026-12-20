using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace Ni9239
{
    // Values refer to the unprocessed input, never to an earlier correction.
    public sealed class SineReference
    {
        public double KnownHz, KnownPeakV, MeasuredHz, MeasuredPeakV, FitFraction;
        public int Samples;
        public double Gain { get { return KnownPeakV / MeasuredPeakV; } }
        public double RateFactor { get { return KnownHz / MeasuredHz; } }
    }

    public sealed class CalibrationProfile
    {
        public string DeviceKey;
        public SineReference[] Inputs=new SineReference[4];
        public int ClockChannel=-1;
        public static string Key(SessionInfo s)
        {
            return !String.IsNullOrWhiteSpace(s.Serial) && s.Serial!="00000000"?"serial:"+s.Serial:"name:"+s.Device;
        }
        public bool Matches(SessionInfo s)
        {
            return s!=null && !s.ProcessingApplied && String.Equals(Key(s),DeviceKey,StringComparison.OrdinalIgnoreCase);
        }
        public void Validate()
        {
            if(String.IsNullOrWhiteSpace(DeviceKey) || DeviceKey=="name:" || Inputs==null || Inputs.Length!=4 ||
                ClockChannel<0 || ClockChannel>=4 || Inputs[ClockChannel]==null)
                throw new ArgumentException("正弦校准配置不完整。");
            foreach(var r in Inputs)if(r!=null && (!(r.KnownPeakV>0 && r.MeasuredPeakV>0 && r.KnownHz>0 && r.MeasuredHz>0) ||
                !(r.Gain>0 && AnalysisEngine.Finite(r.Gain)) || !(Math.Abs(r.RateFactor-1)<=.02) || !(r.FitFraction>=.99 && r.FitFraction<=1)))
                throw new ArgumentException("校准系数或拟合质量无效。");
        }
        public double RateFactor { get { return ClockChannel<0?1:Inputs[ClockChannel].RateFactor; } }
        public CalibrationProfile With(int channel,SineReference value)
        {
            var copy=new CalibrationProfile{DeviceKey=DeviceKey,Inputs=(SineReference[])Inputs.Clone(),ClockChannel=ClockChannel};
            copy.Inputs[channel]=value;
            if(value!=null)copy.ClockChannel=channel;
            else if(channel==ClockChannel)copy.ClockChannel=Array.FindIndex(copy.Inputs,x=>x!=null);
            if(copy.ClockChannel<0)return null;
            copy.Validate();
            return copy;
        }
    }

    public static partial class AnalysisEngine
    {
        // Fit a sinusoid with a free DC term. The rising-edge regression only
        // initializes frequency. Refine it against all samples, including partial periods.
        internal static SineReference CalibrateSine(SessionInfo raw,int channel,double begin,double end,
            double knownHz,double knownPeak,double currentRate,CancellationToken cancel)
        {
            if(raw==null || raw.ProcessingApplied || channel<0 || channel>=4 || !SessionIO.IsChannelEnabled(raw,channel))
                throw new ArgumentException("请先对校准通道进行单次采样，使用未处理记录。");
            if(String.IsNullOrWhiteSpace(raw.Device) && CalibrationProfile.Key(raw)=="name:")throw new ArgumentException("记录缺少设备标识，无法保存校准。");
            if(!(knownPeak>0 && knownPeak<=10 && knownHz>0 && knownHz<raw.Rate*.45))
                throw new ArgumentException("请输入正的峰值（不超过 10 V）和低于采样率 45% 的正频率。");
            long first=checked((long)SessionIO.ScanCeiling(begin*currentRate));
            long last=end>0?Math.Min(raw.SampleCount,checked((long)SessionIO.ScanCeiling(end*currentRate))):raw.SampleCount;
            int n=(int)Math.Min(500000L,Math.Max(0L,last-first));
            if(n<32 || n*knownHz/raw.Rate<4.99)throw new ArgumentException("请在分析区间内至少保留 5 个正弦周期和 32 个采样点。");
            var x=new double[n];int used=0;
            foreach(var block in SessionIO.Read(raw,cancel))
            {
                long skip=first-(block.StartIndex-raw.FirstSampleIndex);
                if(skip>=block.Count)continue;
                for(int i=(int)Math.Max(0,skip);i<block.Count && used<n;i++)
                {
                    double v=block.Data[i*block.Stride+channel];
                    if(!Finite(v) || Math.Abs(v)>=10)throw new ArgumentException("输入削顶或数据异常，不能校准。");
                    x[used++]=v;
                }
                if(used==n)break;
            }
            if(used!=n)throw new InvalidDataException("校准区间缺少样本。");
            double mid=(x.Max()+x.Min())*.5,band=(x.Max()-x.Min())*.12,mean=x.Average(),energy=0;
            bool armed=false;
            var edges=new EdgeTimes();
            for(int i=0;i<n;i++)
            {
                double v=x[i];
                if(v<mid-band)armed=true;
                if(armed && v>=mid && i>0)
                {
                    edges.Add(i-1+(mid-x[i-1])/(v-x[i-1]));
                    armed=false;
                }
                energy+=(v-mean)*(v-mean);
            }
            double period=edges.Weight>0?edges.Covariance/edges.Weight:0;
            if(edges.Count<3 || !(period>2) || !edges.Consistent(period) || !(energy>0))
                throw new ArgumentException("无法识别稳定正弦波，请检查信号或分析区间。");
            for(int i=0;i<n;i++)x[i]-=mean;
            double peak=0;
            Func<double,double> score=turns=>{
                cancel.ThrowIfCancellationRequested();
                var fit=new ToneFit();var osc=new Oscillator(Turn*turns/n);
                double c=0,s=0;
                for(int i=0;i<n;i++)
                {
                    osc.Step(i,0);
                    fit.Add(x[i],osc.C,osc.S);
                    c+=x[i]*osc.C;s+=x[i]*osc.S;
                }
                var p=fit.Solve();
                if(p==null)return 0;
                peak=Math.Sqrt(2*p.Power);
                return Math.Sqrt(2)*(p.X*c-p.Y*s)/energy;
            };
            double lo=n/period-.4,hi=n/period+.4;
            const double ratio=.6180339887498949;
            double a=hi-ratio*(hi-lo),b=lo+ratio*(hi-lo),left=score(a),right=score(b);
            for(int k=0;k<40;k++)
                if(left>right){hi=b;b=a;right=left;a=hi-ratio*(hi-lo);left=score(a);}
                else{lo=a;a=b;left=right;b=lo+ratio*(hi-lo);right=score(b);}
            double best=left>right?a:b;
            double fraction=Math.Min(1,score(best)),measured=best*raw.Rate/n;
            if(!(fraction>=.99 && peak>0 && Finite(peak)))throw new ArgumentException("正弦拟合不足 99%，请检查噪声、失真或频率漂移。");
            if(!(Math.Abs(knownHz/measured-1)<=.02))throw new ArgumentException("实测频率 "+measured.ToString("G9",Inv)+" Hz 与标准频率偏差超过 2%，请核对输入。");
            return new SineReference{KnownHz=knownHz,KnownPeakV=knownPeak,MeasuredHz=measured,MeasuredPeakV=peak,FitFraction=fraction,Samples=n};
        }
    }
}
