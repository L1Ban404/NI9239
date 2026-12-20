using System;
using System.Collections.Generic;
using System.Threading;

namespace Ni9239
{
    // Each 2:1 stage rejects the folding band before discarding samples.
    // A symmetric 63-tap Blackman FIR, cutoff 0.20 Fs; final passband <= 0.125 Fs.
    internal sealed class Spectrum
    {
        sealed class HalfRate
        {
            static readonly double[] taps = MakeTaps();
            readonly double[] ring = new double[64];
            int p;
            long seen;
            static double[] MakeTaps()
            {
                double[] h=new double[63]; double sum=0;
                for(int i=0;i<63;i++)
                {
                    int k=i-31; double a=Math.PI*i/31;
                    h[i]=(k==0?.4:Math.Sin(.4*Math.PI*k)/(Math.PI*k))*(.42-.5*Math.Cos(a)+.08*Math.Cos(2*a));
                    sum+=h[i];
                }
                for(int i=0;i<h.Length;i++) h[i]/=sum;
                return h;
            }
            internal bool Push(ref double x)
            {
                ring[p]=x; p=(p+1)&63;
                if(++seen<63 || (seen&1)==0) return false;
                double y=taps[31]*ring[(p-32)&63];
                for(int i=0;i<31;i++) y+=taps[i]*(ring[(p-1-i)&63]+ring[(p-63+i)&63]);
                x=y; return true;
            }
        }
        readonly List<HalfRate> stages=new List<HalfRate>();
        readonly StreamingWelch welch;
        readonly double rate, target, overlap;
        readonly long samples;
        readonly int factor;
        internal readonly int Size;
        internal double Minimum=double.PositiveInfinity,Maximum=double.NegativeInfinity;
        internal Spectrum(double fs,long count,ChannelProcessingOptions option,int channels)
        {
            rate=fs; samples=count; factor=1; target=option.SpectrumMode=="welch"?option.TargetHz:0;
            overlap=option.SpectrumMode=="full"?0:option.AutoOverlap ? 0.5 : option.Overlap;
            bool automatic=option.SpectrumMode=="points"?option.AutoFft:
                option.SpectrumMode=="welch" && option.AutoSpacing;
            if(automatic)target=0;
            if(!automatic && option.SpectrumMode=="welch" && !(target>0))throw new ArgumentException("Welch 目标频率间隔必须大于零。");
            if(!(option.FrequencyMaximum>option.FrequencyMinimum && option.FrequencyMinimum>=0)
                || !(target>=0 && target<double.PositiveInfinity) || !(overlap>=0 && overlap<=.95))
                throw new ArgumentException("频段或目标间隔无效，重叠率须为 0–95%。");
            if(!automatic && option.SpectrumMode=="points" && option.FftSize>count)target=rate/option.FftSize;
            if(option.SpectrumMode!="full" && option.SpectrumMode!="welch" && option.SpectrumMode!="points")
                throw new ArgumentException("频谱模式须为 full、welch 或 points。");
            // Retain short records at native rate. Limit total edge loss to 1%.
            while(option.SpectrumMode!="points" && rate>=8*option.FrequencyMaximum && samples>=12500)
            {
                stages.Add(new HalfRate()); samples=(samples-61)/2; rate/=2; factor*=2;
            }
            double wanted=option.SpectrumMode=="full"?samples:
                option.SpectrumMode=="points"?option.FftSize:target>0?Math.Ceiling(rate/target):samples;
            if(automatic)
            {
                // Aim for eight Hann windows. Keep enough samples per segment
                // for at least one positive frequency in the requested band.
                double bins=Math.Ceiling(rate/(option.FrequencyMaximum-option.FrequencyMinimum));
                double requested=Math.Floor(samples/(1+7*(1-overlap)));
                wanted=Math.Min(samples,Math.Max(64,Math.Max(bins,requested)));
                if(wanted>64 && wanted<samples)
                {
                    double radix=Math.Pow(2,Math.Round(Math.Log(wanted,2)));
                    if(radix>=bins && radix<=samples)wanted=radix;
                }
            }
            // Include output arrays for concurrent channels and transient Bluestein scratch.
            long budget=BandSpectrum.Budget;
            long limit=Math.Min(1L<<26,budget/256);
            if(automatic)wanted=Math.Min(wanted,limit);
            if(limit<64 || Math.Min(samples,Math.Max(64,wanted))>limit)
                throw new ArgumentException("频谱内存预算不足。请缩小频段或选择 Welch，目标间隔至少 "+(rate/Math.Max(1,limit)).ToString("G6")+" Hz。");
            Size=(int)Math.Min(samples,Math.Max(64,wanted));
            welch=new StreamingWelch(rate,Size,overlap);
        }
        internal void Add(double value,CancellationToken token)
        {
            if(value<Minimum)Minimum=value;if(value>Maximum)Maximum=value;
            for(int i=0;i<stages.Count;i++) if(!stages[i].Push(ref value))return;
            welch.Add(value,token);
        }
        internal WelchResult Finish(){return welch.Finish();}
        internal long Covered(int segments){return factor*(Size+(segments-1L)*Math.Max(1,(int)Math.Round(Size*(1-overlap))));}
        internal void Describe(Dictionary<string,object> info)
        {
            info["effectiveRateHz"]=rate; info["effectiveSeconds"]=samples/rate;
            info["decimation"]=factor; info["resolutionHz"]=rate/Size;
            info["requestedResolutionHz"]=target; info["overlapFraction"]=overlap;
            info["minimumSpacingHz"]=rate/samples;
            if(target>0 && rate/Size>target*(1+1e-12)) info["spectrumError"]="记录不足，最细间隔 "+(rate/samples).ToString("G8")+" Hz";
        }

        // Bluestein evaluates the exact N-point DFT through a radix-2 convolution.
        internal static void Transform(double[] re,double[] im,CancellationToken token)
        {
            int n=re.Length;
            if((n&(n-1))==0){Welch.Fft(re,im,token);return;}
            int m=1; while(m<2*n-1)m*=2;
            double[] a=new double[m],b=new double[m],c=new double[m],d=new double[m];
            for(int j=0;j<n;j++)
            {
                if((j&65535)==0)token.ThrowIfCancellationRequested();
                double phase=Math.PI*((long)j*j%(2L*n))/n;
                double x=Math.Cos(phase),y=Math.Sin(phase);
                a[j]=re[j]*x; b[j]=-re[j]*y;
                re[j]=c[j]=x; im[j]=d[j]=y;
                if(j>0){c[m-j]=x;d[m-j]=y;}
            }
            Welch.Fft(a,b,token); Welch.Fft(c,d,token);
            for(int j=0;j<m;j++)
            {
                double t=a[j]*c[j]-b[j]*d[j];
                b[j]=-a[j]*d[j]-b[j]*c[j]; a[j]=t;
            }
            Welch.Fft(a,b,token);
            for(int j=0;j<n;j++)
            {
                double x=re[j],y=im[j];
                re[j]=(a[j]*x-b[j]*y)/m; im[j]=(-b[j]*x-a[j]*y)/m;
            }
        }
    }
}
