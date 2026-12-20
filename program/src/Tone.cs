using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;

namespace Ni9239
{
    public static partial class AnalysisEngine
    {
        const double Turn = 2*Math.PI;

        // Advance uniformly spaced sinusoids in quadrature. Anchor every 256
        // points to bound roundoff independently of the record length.
        internal struct Oscillator
        {
            readonly double angle,dc,ds;
            internal double C,S;
            internal Oscillator(double step)
            {
                angle=step;dc=Math.Cos(step);ds=Math.Sin(step);C=S=0;
            }
            internal void Step(long i,double origin)
            {
                if((i&255)==0)
                {
                    double p=origin+angle*i;
                    C=Math.Cos(p);S=Math.Sin(p);
                }
                else
                {
                    double next=C*dc-S*ds;
                    S=S*dc+C*ds;C=next;
                }
            }
        }

        // Sufficient statistics for [1, cos(phi), sin(phi)]. Merge before solving
        // so a non-integer number of periods does not bias either quadrature.
        sealed class ToneFit
        {
            internal long N;
            double c,s,cc,ss,cs,v,vc,vs;
            internal void Add(double value,double x,double y)
            {
                N++; c+=x; s+=y; cc+=x*x; ss+=y*y; cs+=x*y;
                v+=value; vc+=value*x; vs+=value*y;
            }
            internal void Merge(ToneFit f)
            {
                N+=f.N;c+=f.c;s+=f.s;cc+=f.cc;ss+=f.ss;cs+=f.cs;
                v+=f.v;vc+=f.vc;vs+=f.vs;
            }
            internal TonePoint Solve()
            {
                double a=cc-c*c/N, b=ss-s*s/N, d=cs-c*s/N;
                double det=a*b-d*d;
                if(N<4 || !(det>1e-10*N*N))return null;
                double u=vc-c*v/N,w=vs-s*v/N;
                return new TonePoint{N=N,X=(b*u-d*w)/det/Math.Sqrt(2),Y=(d*u-a*w)/det/Math.Sqrt(2)};
            }
        }

        sealed class TonePoint
        {
            internal long N;
            internal double X,Y,Time,End,Hz=double.NaN,Cumulative=double.NaN,Noise=double.NaN;
            internal double Power {get{return X*X+Y*Y;}}
            internal double Phase {get{return Math.Atan2(Y,X);}}
            internal string Reason="";
        }

        // FFT the complex baseband sums, then refine between frequency bins.
        sealed partial class ToneSearch
        {
            internal double Offset,Trials=1;
            internal string Warning="";
            double[] x,y,dcCos,dcSin,cos2,sin2;
            long samples;
            double step,duration,limit;
            CancellationToken token;

            double Score(double offset,int length,long samples,double mean,int start=0)
            {
                token.ThrowIfCancellationRequested();
                double a=0,b=0,u=0,v=0,q=0,r=0;
                var osc=new Oscillator(Turn*step*offset);
                double origin=Turn*((start+.5)*step-duration/2)*offset;
                for(int i=start;i<start+length;i++)
                {
                    osc.Step(i-start,origin);
                    double c=osc.C,s=osc.S;
                    double real=x[i]-mean*dcCos[i],imag=y[i]+mean*dcSin[i];
                    a+=real*c+imag*s;b+=imag*c-real*s;
                    u+=dcCos[i]*c-dcSin[i]*s;v+=dcSin[i]*c+dcCos[i]*s;
                    double c2=c*c-s*s,s2=2*c*s;
                    q+=cos2[i]*c2-sin2[i]*s2;r+=sin2[i]*c2+cos2[i]*s2;
                }
                // Profile out the intercept and both quadratures at every trial.
                // b is the projection on negative sine.
                double cc=(samples+q)*.5-u*u/samples,ss=(samples-q)*.5-v*v/samples;
                double cs=r*.5-u*v/samples;
                return (a*a*ss+b*b*cc+2*a*b*cs)/(cc*ss-cs*cs);
            }

            internal void Locate(SessionInfo session,MeasurementChannelOptions o,long first,long last,CancellationToken cancel)
            {
                token=cancel;
                double rate=session.Rate;
                duration=(last-first)/rate;limit=o.HalfWidthHz();
                if(!(limit>0 && limit<o.Frequency && limit+o.Frequency<.45*rate))
                    throw new ArgumentException("请缩小搜索半宽，保持全程频率在有效范围内。");
                long group=Math.Max(1,(long)(rate/(32*Math.Max(limit,16/duration))));
                bool power=o.Method=="power";
                if(power)group=PowerGrouping(o,rate,group);
                step=group/rate;
                double count=Math.Ceiling((double)(last-first)/group);
                if(count>1048576)
                    throw new ArgumentException("搜索范围过大，请缩小搜索半宽或分析时段。");
                Split=((last-first)/2/group)*group;
                x=new double[(int)count];y=new double[x.Length];
                dcCos=new double[x.Length];dcSin=new double[x.Length];
                cos2=new double[x.Length];sin2=new double[x.Length];
                if(power)sums=new double[x.Length];
                double baseline=0,searchMean=0,trainMean=0;
                long n=0;
                var mixer=new Oscillator(Turn*o.Frequency/rate);
                foreach(var block in Selected(session,first,last,null,cancel))
                    for(int j=0;j<block.Count;j++,n++)
                    {
                        double value=block.Data[j*block.Stride+o.Channel];
                        if(n==0)baseline=value;
                        if(power)sums[n/group]+=value-baseline;
                        searchMean+=value-baseline;
                        if(n<Split)trainMean+=value-baseline;
                        mixer.Step(n,0);
                        x[n/group]+=(value-baseline)*mixer.C;
                        y[n/group]-=(value-baseline)*mixer.S;
                    }
                if(n!=last-first)throw new InvalidDataException("单频搜索记录不完整。");
                samples=n;
                // The first sample is only a numerical origin. Its projection
                // would otherwise dominate searches in very short noisy records.
                double mean=searchMean/n;
                double w=Turn*o.Frequency/rate;
                for(int i=0;i<x.Length;i++)
                {
                    long length=Math.Min(group,n-i*group);
                    double p=w*(i*group+(length-1)*.5);
                    double gain=Math.Sin(w*length*.5)/Math.Sin(w*.5);
                    dcCos[i]=gain*Math.Cos(p);dcSin[i]=gain*Math.Sin(p);
                    double twice=Math.Sin(w*length)/Math.Sin(w);
                    cos2[i]=twice*Math.Cos(2*p);sin2[i]=twice*Math.Sin(2*p);
                }

                if(power){LocatePower(o,rate);return;}
                Trials=1+2*limit*duration;
                TrainHz=o.Frequency+FindPeak((int)(Split/group),Split,trainMean/Split,false);
                Offset=FindPeak(x.Length,n,mean,true);
                LocalNoise=EstimateLocalNoise(mean,o.Frequency+Offset,rate);
                if(Math.Abs(Offset)>=limit*.9999)Warning+=" 搜索触及边界";
            }

            // Train on complete groups only. The mean subtraction, FFT and
            // refinement for this fit must not see the validation interval.
            double FindPeak(int length,long n,double mean,bool full)
            {
                int size=1;
                while(size<4*length)size*=2;
                double df=1/(size*step),best=-1,offset=0;
                int bins=(int)Math.Floor(limit/df);
                var re=new double[size];var im=new double[size];
                for(int i=0;i<length;i++)
                {
                    re[i]=x[i]-mean*dcCos[i];
                    im[i]=y[i]+mean*dcSin[i];
                }
                Welch.Fft(re,im,token);
                for(int k=-bins;k<=bins;k++)
                {
                    int j=(size+k)%size;
                    double power=re[j]*re[j]+im[j]*im[j];
                    if(power>best){best=power;offset=k*df;}
                }
                if(full && best>0)
                    for(int k=-bins;k<=bins;k++)
                    {
                        int j=(size+k)%size;
                        if(Math.Abs(k*df-offset)>1.5/duration && re[j]*re[j]+im[j]*im[j]>=best*.65)
                            Warning="多个候选峰，需复核";
                    }
                best=Score(offset,length,n,mean);
                for(int it=0;it<26;it++,df*=.5)
                {
                    double f=offset;
                    for(int i=-1;i<=1;i+=2)
                    {
                        double a=Math.Max(-limit,Math.Min(limit,f+i*df));
                        double score=Score(a,length,n,mean);
                        if(score>best){best=score;offset=a;}
                    }
                }
                return offset;
            }

            // Equivalent noise power of a rectangular full-length tone fit.
            // Hann sidelobes are guarded by three bins on both sides. Use
            // the exponential median correction and Hann ENBW normalization.
            double EstimateLocalNoise(double mean,double frequency,double fs)
            {
                var powers=new List<double>();
                for(int k=-20;k<=20;k++)
                {
                    token.ThrowIfCancellationRequested();
                    double hz=frequency+k/duration;
                    if(Math.Abs(k)<4 || hz<3/duration || hz>=fs/2-3/duration)continue;
                    double a=0,b=0;
                    double angle=Turn*step*(Offset+k/duration);
                    var osc=new Oscillator(angle);
                    for(int i=0;i<x.Length;i++)
                    {
                        double t=(i+.5)*step;
                        double w=.5-.5*Math.Cos(Turn*t/duration);
                        osc.Step(i,.5*angle);
                        double c=osc.C,s=osc.S;
                        double u=x[i]-mean*dcCos[i],v=y[i]+mean*dcSin[i];
                        a+=w*(u*c+v*s);b+=w*(v*c-u*s);
                    }
                    powers.Add(2*(a*a+b*b)/(.375*samples*samples));
                }
                if(powers.Count<12)return double.NaN;
                powers.Sort();
                return (powers[(powers.Count-1)/2]+powers[powers.Count/2])/(2*Math.Log(2));
            }

            internal long Split;
            internal double TrainHz,LocalNoise,Coherence=double.NaN,PhaseError=double.NaN;
            internal string Validation="证据不足";
            readonly ToneFit train=new ToneFit(),holdout=new ToneFit();
            readonly ToneFit[] parts=Enumerable.Range(0,8).Select(i=>new ToneFit()).ToArray();

            internal void Observe(long index,double value,Oscillator trainOsc,Oscillator fitOsc)
            {
                (index<Split?train:holdout).Add(value,trainOsc.C,trainOsc.S);
                parts[(int)(index*parts.Length/samples)].Add(value,fitOsc.C,fitOsc.S);
            }

            internal void ValidatePeak(double frequency,double noise)
            {
                double xsum=0,ysum=0,total=0;
                if(frequency*duration>=16)
                {
                    foreach(var part in parts)
                    {
                        var z=part.Solve();
                        if(z==null)return;
                        xsum+=z.N*z.X;ysum+=z.N*z.Y;total+=z.N*Math.Sqrt(z.Power);
                    }
                    if(total>0)Coherence=Math.Min(1,Math.Sqrt(xsum*xsum+ysum*ysum)/total);
                }
                var a=train.Solve();var b=holdout.Solve();
                if(a==null || b==null || frequency*duration<8 || !Finite(noise))return;
                PhaseError=Math.Abs(Wrapped(a.Phase-b.Phase))*360/Turn;
                if(Math.Abs(TrainHz-frequency)*duration>.75)Validation="候选频率不一致";
                else if(a.Power<=2*noise*samples/a.N || b.Power<=2*noise*samples/b.N)Validation="半段证据不足";
                else if(PhaseError>75)Validation="相位不一致";
                else if(Math.Min(a.Power,b.Power)<.0625*Math.Max(a.Power,b.Power))Validation="幅值不一致";
                else Validation="通过";
            }
        }

        // Independent short reference fits supply the phase only. Never
        // qualify a weak measurement channel using the reference SNR test.
        sealed class ToneAccumulator
        {
            internal List<TonePoint> Points=new List<TonePoint>();
            internal ToneFit Total=new ToneFit();
            ToneFit part=new ToneFit(),left=new ToneFit(),right=new ToneFit();
            internal int Lost,TrackingPoints;
            internal long SegmentPoints;
            internal List<Tuple<double,double,string>> Gaps=new List<Tuple<double,double,string>>();
            internal double WeightedPower,WeightedNoise;
            double hzSum,rate;
            long width,count,start;
            internal ToneAccumulator(double fs,long length,long segment)
            {rate=fs;count=length;width=segment;}
            internal void Push(long index,double value,double x,double y,double hz)
            {
                long end=Math.Min(count,start+width);
                if(count-end<width/2)end=count;
                if(Finite(x))
                {
                    if(index<start+(end-start)/2)left.Add(value,x,y);
                    else right.Add(value,x,y);
                    hzSum+=hz;
                }
                if(index+1!=end)return;
                part.Merge(left);part.Merge(right);
                TonePoint point=part.Solve(),a=left.Solve(),b=right.Solve();
                if(point==null)point=new TonePoint{Reason="无有效参考或有效样本不足"};
                else
                {
                    Total.Merge(part);
                    point.Hz=hzSum/part.N;
                    if(part.N<end-start)point.Reason="部分参考失锁";
                    // For stationary noise, Var(segment) follows from the
                    // difference between independent half-segment estimates.
                    if(a!=null && b!=null)
                    {
                        double dx=a.X-b.X,dy=a.Y-b.Y;
                        point.Noise=(dx*dx+dy*dy)*((double)a.N/part.N)*((double)b.N/part.N);
                        WeightedNoise+=point.Noise*part.N;
                    }
                    WeightedPower+=point.Power*part.N;
                    point.Cumulative=Math.Sqrt(Total.Solve().Power);
                }
                point.Time=(start+(end-start)*.5)/rate;point.End=end/rate;
                Points.Add(point);
                start=end;hzSum=0;left=new ToneFit();right=new ToneFit();part=new ToneFit();
            }
        }

        static ToneAccumulator IntegrateTone(SessionInfo s,MeasurementChannelOptions o,AnalysisOptions single,
            long first,long last,ToneSearch search,CancellationToken cancel)
        {
            long count=last-first;
            double fs=s.Rate,duration=count/fs,f=o.Frequency+search.Offset;
            bool external=single.ReferenceMode=="external";
            double segment=o.SegmentSeconds>0?o.SegmentSeconds:Math.Max(4/f,duration/32);
            if(!(segment>0 && segment*(search.PowerWidth>0?o.Frequency:f)>=1.999999 && duration/segment<=100000))
                throw new ArgumentException("每段至少覆盖两个周期，总段数不超过 100000。");
            long width=search.PowerWidth>0?search.PowerWidth:Math.Max(4,(long)Math.Round(segment*fs));
            var acc=new ToneAccumulator(fs,count,width);
            acc.SegmentPoints=Math.Min(count,width);
            int window=0;
            if(external)
            {
                long lo=(long)Math.Ceiling(2*fs/f-1e-9);
                long hi=Math.Min(Math.Min(count,1500000L),(long)Math.Floor(100*fs/f+1e-9));
                if(hi<lo)throw new ArgumentException("参考跟踪窗不足两个周期，请延长有效分析区间。");
                double requested=Math.Round(o.TrackingSeconds*fs);
                if(o.TrackingSeconds>0 && (requested<lo || requested>hi))
                    throw new ArgumentException("参考跟踪窗需在 "+(lo/fs).ToString("G8",Inv)+" 至 "+(hi/fs).ToString("G8",Inv)+" 秒之间。");
                window=(int)(o.TrackingSeconds>0?requested:Math.Max(lo,Math.Min(hi,Math.Round(Math.Max(.25,4/f)*fs))));
                acc.TrackingPoints=window;
            }
            var ring=external?new SignalRing(window):null;
            long n=0,head=0;
            var fitOsc=new Oscillator(Turn*f/fs);
            var trainOsc=new Oscillator(Turn*search.TrainHz/fs);
            double origin=0;
            foreach(var block in Selected(s,first,last,null,cancel))
            {
                for(int i=0;i<block.Count;i++,n++)
                {
                    int k=i*block.Stride+o.Channel,r=i*block.Stride+o.ReferenceChannel;
                    double v=block.Data[k];
                    if(n==0)origin=v;
                    if(block.Clipped==null?o.Channel<4 && Math.Abs(v)>=10:block.Clipped[k])
                        throw new InvalidOperationException("测量无效：输入削顶");
                    if(!external)
                    {
                        fitOsc.Step(n,0);
                        if(search.Split>0)
                        {
                            trainOsc.Step(n,0);
                            search.Observe(n,v-origin,trainOsc,fitOsc);
                        }
                        acc.Push(n,v-origin,fitOsc.C,fitOsc.S,f);
                        continue;
                    }
                    ring.Add(n,v-origin,block.Data[r],false,block.Clipped==null?
                        o.ReferenceChannel<4 && Math.Abs(block.Data[r])>=10:block.Clipped[r]);
                    if(n+1-head<window && n+1<count)continue;
                    int len=(int)(n+1-head);
                    ReferenceEstimate fit=len*f/fs>=1.99 ?
                        ReferenceEstimator.Estimate(ring,head,len,fs,single,null):new ReferenceEstimate();
                    if(!fit.Valid)
                    {
                        acc.Lost++;
                        var gaps=acc.Gaps;
                        string reason=len*f/fs<1.99?"short_reference_window":fit.Reason;
                        if(gaps.Count>0 && gaps.Last().Item2==head/fs && gaps.Last().Item3==reason)
                            gaps[gaps.Count-1]=Tuple.Create(gaps.Last().Item1,(n+1)/fs,reason);
                        else gaps.Add(Tuple.Create(head/fs,(n+1)/fs,reason));
                    }
                    for(int j=0;j<len;j++)
                    {
                        if((j&8191)==0)cancel.ThrowIfCancellationRequested();
                        double phase=fit.Valid?fit.Phase+Turn*fit.Frequency*(j-.5*len)/fs+
                            o.ReferencePhaseDegrees*Math.PI/180:double.NaN;
                        acc.Push(head+j,ring.Signal(head+j),Math.Cos(phase),Math.Sin(phase),fit.Frequency);
                    }
                    head=n+1;
                }
            }
            if(n!=count)throw new InvalidDataException("单频积分记录不完整。");
            return acc;
        }

        static double Wrapped(double angle){return Math.Atan2(Math.Sin(angle),Math.Cos(angle));}
        static string DiagnoseTone(List<TonePoint> points,double noisePerSample,bool enabled,bool external)
        {
            var offsets=new List<double>();
            TonePoint previous=null;
            foreach(var p in points)
            {
                bool reliable=p.N>0 && p.Power>6*noisePerSample/p.N;
                if(previous!=null && reliable)
                {
                    double dt=p.Time-previous.Time;
                    double slope=Wrapped(p.Phase-previous.Phase)/(Turn*dt);
                    if(!external)p.Hz+=slope;
                    offsets.Add(slope*dt);
                }
                else if(!external)p.Hz=double.NaN;
                previous=reliable?p:null;
            }
            if(!enabled)return "未启用";
            if(offsets.Count<4 || offsets.Count<points.Count/2)return "无法判断稳定性";
            int half=offsets.Count/2;
            double mean=offsets.Average(),delta=offsets.Skip(half).Average()-offsets.Take(half).Average();
            double scatter=Math.Sqrt(offsets.Average(v=>(v-mean)*(v-mean)));
            string prefix=external?"相对参考":"相对拟合";
            if(Math.Abs(delta)>.04 && Math.Abs(delta)>1.3*scatter)return prefix+"可能缓慢漂移";
            if(scatter>.08)return prefix+"相位波动，建议缩短分段";
            if(Math.Abs(mean)>.015)return prefix+"可能有固定频偏";
            return prefix+"较稳定";
        }

        // Weighted scatter of block contributions to the full-record estimate.
        // Project onto the fitted direction before averaging, avoiding magnitude
        // bias in low-SNR blocks. For corrected power use first-order propagation.
        static double ToneUncertainty(List<TonePoint> blocks,TonePoint vector,bool power,
            double rms,double modelError,int noiseGroups)
        {
            if(vector==null || noiseGroups<6 || !(rms>0) || !Finite(modelError))return double.NaN;
            double sum=0,mean=0,scatter=0;
            int count=0;
            foreach(var p in blocks)
            {
                double value=power?p.Power-p.Noise:(p.X*vector.X+p.Y*vector.Y)/rms;
                if(!Finite(value))continue;
                double delta=value-mean;
                sum+=p.N;
                mean+=delta*p.N/sum;
                scatter+=p.N*delta*(value-mean);
                count++;
            }
            if(count<6)return double.NaN;
            double u=Math.Sqrt(Math.Max(0,scatter)/(sum*(count-1)));
            if(power)u/=2*rms;
            return Math.Max(modelError,u);
        }

        const string ToneHeader="row,method,start_s,end_s,effective_s,target_Hz,fit_Hz,rms,peak,phase_deg,raw_power,noise_power,net_power,error_rms,cumulative_rms,status,warning,stability,unit,alias,half_width_Hz,half_width_ppm,offset_ppm,training_Hz,cross_validation,phase_error_deg,phase_coherence,local_noise_psd,local_noise_rms,rms_standard_uncertainty,rms_relative_uncertainty_pct,cumulative_peak,peak_standard_uncertainty";
        static string Cell(double value){return Finite(value)?Number(value):"";}
        static object Optional(double value){return Finite(value)?(object)value:null;}
        static AnalysisResult MeasureTone(SessionInfo s,MeasurementChannelOptions o,AnalysisOptions single,
            string directory,long first,long last,CancellationToken cancel)
        {
            bool external=single.ReferenceMode=="external", incoherent=!external && o.Method=="power";
            string mode=external?"external":o.Method;
            if(!new[]{"fixed","search","external","power"}.Contains(mode))
                throw new ArgumentException("无效的单频测量模式。");
            if(!Finite(o.SegmentSeconds)||o.SegmentSeconds<0 || o.SegmentSeconds>86400 ||
                !Finite(o.TrackingSeconds)||o.TrackingSeconds<0)
                throw new ArgumentException("分段时间或跟踪窗无效。");
            double duration=(last-first)/s.Rate;
            if(duration*o.Frequency<1.999999)throw new ArgumentException("测量时段至少需要两个目标周期。");
            var search=new ToneSearch();
            if(mode=="search" || incoherent)search.Locate(s,o,first,last,cancel);
            var acc=IntegrateTone(s,o,single,first,last,search,cancel);
            var points=acc.Points;
            var good=points.Where(v=>v.N>0).ToList();
            int groups=good.Count,noiseGroups=good.Count(v=>Finite(v.Noise));
            double n=acc.Total.N;
            var vector=acc.Total.Solve();
            double raw=vector==null?double.NaN:incoherent?acc.WeightedPower/n:vector.Power;
            double density=noiseGroups>=3?acc.WeightedNoise/noiseGroups:double.NaN;
            if(incoherent && Finite(search.PowerPsd) && n>0)
            {
                density=search.PowerPsd*s.Rate;
                noiseGroups=groups;
                foreach(var p in good)p.Noise=density/p.N;
            }
            double noise=density*(incoherent?groups:1)/n;
            bool searching=mode=="search" || incoherent;
            if(incoherent)search.LocalNoise=Finite(search.PowerPsd)?noise:double.NaN;
            if(mode=="search")
            {
                if(Finite(search.LocalNoise))noise=Finite(noise)?Math.Max(noise,search.LocalNoise):search.LocalNoise;
                search.ValidatePeak(o.Frequency+search.Offset,noise);
            }
            double net=raw-noise;
            double rms=incoherent?Math.Sqrt(net):Math.Sqrt(raw);
            double phase=incoherent||vector==null||raw==0?double.NaN:vector.Phase*360/Turn;
            double actual=external?(groups==0?double.NaN:good.Sum(p=>p.Hz*p.N)/n):o.Frequency+search.Offset;
            double err=!incoherent?Math.Sqrt(noise/2):net>0?
                Math.Sqrt(noise*(noise+2*net)/groups)/(2*rms):double.NaN;

            double uncertainty=ToneUncertainty(good,vector,incoherent,rms,err,noiseGroups);
            double relative=100*(uncertainty/rms);

            // Conservative screening under a stationary white-noise model.
            // Include candidate multiplicity, never assign a confidence percentage.
            double log=Math.Log(1000*search.Trials);
            double threshold=noise*(incoherent?1+2*Math.Sqrt(log/groups)+2*log/groups:log);
            string quality=vector==null?"测量无效":!Finite(noise)||noiseGroups<6?"证据不足":
                raw>threshold && raw>0?"检出（估计）":"未可靠检出";
            string warning=search.Warning;
            if(searching)
            {
                if(search.Validation!="通过")warning+=" 交叉验证"+search.Validation;
                if(!incoherent && !Finite(search.Coherence))warning+=" 相干性样本不足";
                else if(!incoherent && search.Coherence<.55)warning+=" 分段相位相干性低";
                if(!Finite(search.LocalNoise))warning+=" 邻频样本不足";
                if(quality=="检出（估计）" && warning!="")quality="需复核";
            }
            if(!Finite(noise) && groups>0)warning+=" 可用分段不足，无法估计噪声";
            if(vector==null)warning+=" 无有效积分样本";
            if(acc.Lost>0)warning+=" 参考失锁或跟踪窗不足 "+acc.Lost+" 窗";
            if(vector!=null && (raw<=threshold || noiseGroups<6))warning+=incoherent?" 弱信号幅值仅供参考":" 弱信号幅值可能偏高，相位不可靠";
            if(incoherent && !(net>=0))warning+=" 无法估计修正幅值";
            if((acc.Lost>0 || search.Warning!="") && quality=="检出（估计）")quality="需复核";
            string stability=DiagnoseTone(points,density,o.Diagnose,external);
            if(o.Diagnose && mode=="search" && Math.Abs(search.Offset)*duration>.1 && quality=="检出（估计）")
                stability="存在频偏 · "+stability;
            double offset=actual-o.Frequency;
            var summary=BaseSummary(s,first,last-first);
            summary["method"]=mode;summary["quality"]=quality;summary["warning"]=warning.Trim();
            summary["nominalFrequencyHz"]=o.Frequency;summary["referenceMode"]=single.ReferenceMode;
            summary["fitHz"]=mode=="fixed"?null:Optional(actual);
            summary["offsetHz"]=mode=="fixed"?null:Optional(offset);
            summary["rms"]=Optional(rms);summary["peak"]=Optional(Math.Sqrt(2)*rms);
            summary["phaseDegrees"]=Optional(phase);summary["rawPower"]=Optional(raw);
            summary["netPower"]=Optional(net);summary["noisePower"]=Optional(noise);
            summary["noiseRms"]=Optional(Math.Sqrt(noise));summary["errorRms"]=Optional(err);
            summary["rmsStandardUncertainty"]=Optional(uncertainty);
            summary["peakStandardUncertainty"]=Optional(Math.Sqrt(2)*uncertainty);
            summary["peakModelError"]=Optional(Math.Sqrt(2)*err);
            summary["noiseEquivalentPeak"]=Optional(Math.Sqrt(2*noise));
            summary["rmsRelativeUncertaintyPct"]=Optional(relative);
            summary["effectiveSeconds"]=n/s.Rate;summary["stability"]=stability;
            summary["validRows"]=groups;summary["invalidRows"]=points.Count-groups;
            summary["lostWindows"]=acc.Lost;summary["screeningThresholdPower"]=Optional(threshold);
            if(searching)
            {
                summary["searchUnit"]=o.SearchUnit;summary["halfWidthHz"]=o.HalfWidthHz();
                summary["halfWidthPpm"]=o.HalfWidthHz()*1e6/o.Frequency;
                summary["offsetPpm"]=offset*1e6/o.Frequency;
                summary["crossValidation"]=search.Validation;summary["trainingHz"]=Optional(search.TrainHz);
                summary["phaseErrorDegrees"]=Optional(search.PhaseError);
                summary["phaseCoherence"]=Optional(search.Coherence);
                summary["localNoisePsd"]=Optional(incoherent?search.PowerPsd:search.LocalNoise*duration);
                summary["localNoiseRms"]=Optional(Math.Sqrt(search.LocalNoise));
            }
            summary["segmentSeconds"]=acc.SegmentPoints/s.Rate;
            if(external)summary["trackingSeconds"]=acc.TrackingPoints/s.Rate;
            summary["noiseModel"]=incoherent && Finite(search.PowerPsd)?"Segment Hann local median PSD, stationary noise approximation.":mode=="search"?"Maximum of segment differences and local Hann median, stationary noise approximation.":"Independent half-segment differences, stationary noise approximation; drift or correlated noise can bias estimates.";

            var result=new AnalysisResult{Kind="lockin",Summary=summary};
            string file=Path.Combine(directory,"lockin.csv");
            result.OutputFiles=new[]{file};
            string[] names={"累计交流等效峰值","分段交流等效峰值","频偏","相位"};
            string[] keys={"convergence","segment","drift","phase"};
            var series=Enumerable.Range(0,4).Select(i=>new AnalysisSeries{Name=names[i],Quantity=keys[i],
                X=new double[points.Count],Y=new double[points.Count]}).ToArray();
            double powerSum=0,noiseSum=0,samples=0;
            int used=0,validCount=0;
            using(var writer=Csv(file))
            {
                writer.WriteLine(ToneHeader);
                string suffix=","+ChannelMetadata.CsvText(ChannelMetadata.Unit(s,o.Channel))+","+ChannelMetadata.CsvText(ChannelMetadata.Name(s,o.Channel));
                double start=(first-s.FirstSampleIndex)/s.Rate;
                writer.WriteLine(string.Join(",",new[]{"summary",mode,Number(start),Number(start+duration),Number(n/s.Rate),
                    Number(o.Frequency),mode=="fixed"?"":Cell(actual),Cell(rms),Cell(Math.Sqrt(2)*rms),Cell(phase),
                    Cell(raw),Cell(noise),Cell(net),Cell(err),Cell(rms),quality,warning,stability})+suffix+
                    (searching?","+string.Join(",",new[]{Cell(o.HalfWidthHz()),Cell(o.HalfWidthHz()*1e6/o.Frequency),
                        Cell(offset*1e6/o.Frequency),Cell(search.TrainHz),search.Validation,Cell(search.PhaseError),
                        Cell(search.Coherence),Cell(incoherent?search.PowerPsd:search.LocalNoise*duration),Cell(Math.Sqrt(search.LocalNoise))}):new string(',',9))+","+Cell(uncertainty)+","+Cell(relative)+","+Cell(Math.Sqrt(2)*rms)+","+Cell(Math.Sqrt(2)*uncertainty));
                foreach(var gap in acc.Gaps)
                {
                    var cells=new string[ToneHeader.Split(',').Length];
                    cells[0]="reference_gap";cells[1]=mode;
                    cells[2]=Number(start+gap.Item1);cells[3]=Number(start+gap.Item2);
                    cells[4]="0";cells[5]=Number(o.Frequency);cells[15]="无效段";cells[16]=gap.Item3;
                    cells[18]=ChannelMetadata.CsvText(ChannelMetadata.Unit(s,o.Channel));
                    cells[19]=ChannelMetadata.CsvText(ChannelMetadata.Name(s,o.Channel));
                    writer.WriteLine(String.Join(",",cells));
                }
                for(int i=0;i<points.Count;i++)
                {
                    TonePoint p=points[i];
                    bool valid=p.N>0;
                    double power=valid?p.Power:double.NaN;
                    if(valid)
                    {
                        powerSum+=p.Power*p.N;samples+=p.N;validCount++;
                        if(Finite(p.Noise)){noiseSum+=p.Noise*p.N;used++;}
                    }
                    if(incoherent)p.Cumulative=valid&&used>=(Finite(search.PowerPsd)?1:3)?Math.Sqrt((powerSum-noiseSum*validCount/used)/samples):double.NaN;
                    double angle=power>0?p.Phase*360/Turn:double.NaN;
                    double begin=i==0?0:points[i-1].End;
                    writer.WriteLine(string.Join(",",new[]{"segment",mode,Number(start+begin),Number(start+p.End),Number(p.N/s.Rate),
                        Number(o.Frequency),Cell(p.Hz),Cell(Math.Sqrt(power)),Cell(Math.Sqrt(2*power)),Cell(angle),
                        Cell(power),Cell(p.Noise),Cell(power-p.Noise),"",Cell(p.Cumulative),valid?"有效段":"无效段",p.Reason,""})+suffix+new string(',',12)+Cell(Math.Sqrt(2)*p.Cumulative)+",");
                    for(int j=0;j<4;j++)series[j].X[i]=start+(j==0?p.End:p.Time);
                    series[0].Y[i]=Math.Sqrt(2)*p.Cumulative;series[1].Y[i]=Math.Sqrt(2*power);
                    series[2].Y[i]=p.Hz-o.Frequency;series[3].Y[i]=angle;
                }
            }
            result.Series.AddRange(series);
            return result;
        }
    }
}
