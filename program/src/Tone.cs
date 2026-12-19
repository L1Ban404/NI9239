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

        // Sufficient statistics for [1, cos(phi), sin(phi)]. Merge before solving
        // so a non-integer number of periods does not bias either quadrature.
        sealed class ToneFit
        {
            internal long N;
            double c,s,cc,ss,cs,v,vc,vs;
            internal void Add(double value,double phase)
            {
                double x=Math.Cos(phase), y=Math.Sin(phase);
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

        // Retain complex baseband sums only. For each trial chirp, FFT the
        // dechirped sums, then refine the best peak between frequency bins.
        sealed class ToneSearch
        {
            internal double Offset,Span,Trials=1;
            internal string Warning="";
            double[] x,y,dcCos,dcSin,cos2,sin2;
            long samples;
            double step,duration,limit,drift;
            CancellationToken token;

            double Score(double offset,double span)
            {
                token.ThrowIfCancellationRequested();
                double a=0,b=0,u=0,v=0,q=0,r=0;
                for(int i=0;i<x.Length;i++)
                {
                    double t=(i+.5)*step-duration/2;
                    double p=Turn*t*(offset+.5*span*t/duration),c=Math.Cos(p),s=Math.Sin(p);
                    a+=x[i]*c+y[i]*s;b+=y[i]*c-x[i]*s;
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
                duration=(last-first)/rate;limit=o.SearchHz;drift=o.Method=="linear"?o.DriftHz:0;
                double band=limit+.5*drift;
                if(!(limit>0 && drift>=0 && band<o.Frequency && band+o.Frequency<.45*rate))
                    throw new ArgumentException("请缩小搜索半宽或首尾频差，保持全程频率在有效范围内。");
                long group=Math.Max(1,(long)(rate/(32*Math.Max(band,1/duration))));
                step=group/rate;
                double count=Math.Ceiling((double)(last-first)/group);
                if(count>1048576 || drift*duration>2048)
                    throw new ArgumentException("搜索范围过大，请缩小搜索半宽、首尾频差或分析时段。");
                int size=1;
                while(size<4*count)size*=2;
                x=new double[(int)count];y=new double[x.Length];
                dcCos=new double[x.Length];dcSin=new double[x.Length];
                cos2=new double[x.Length];sin2=new double[x.Length];
                double baseline=0,searchMean=0;
                long n=0;
                foreach(var block in Selected(session,first,last,null,cancel))
                    for(int j=0;j<block.Count;j++,n++)
                    {
                        double value=block.Data[j*block.Stride+o.Channel];
                        if(n==0)baseline=value;
                        searchMean+=value-baseline;
                        double p=Turn*o.Frequency*n/rate;
                        x[n/group]+=(value-baseline)*Math.Cos(p);
                        y[n/group]-=(value-baseline)*Math.Sin(p);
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
                    x[i]-=mean*dcCos[i];y[i]+=mean*dcSin[i];
                }
                int steps=(int)Math.Ceiling(drift*duration*2);
                double df=1/(size*step),best=-1;
                int bins=(int)Math.Floor(limit/df);
                Trials=(1+2*limit*duration)*(1+steps);
                double[] re=new double[size],im=new double[size],peaks=new double[2*bins+1];
                for(int h=0;h<=steps;h++)
                {
                    double span=steps==0?0:drift*(2.0*h/steps-1);
                    Array.Clear(re,0,size);Array.Clear(im,0,size);
                    for(int i=0;i<x.Length;i++)
                    {
                        double t=(i+.5)*step-duration/2,p=Math.PI*span*t*t/duration;
                        double c=Math.Cos(p),s=Math.Sin(p);
                        re[i]=x[i]*c+y[i]*s;im[i]=y[i]*c-x[i]*s;
                    }
                    Welch.Fft(re,im,cancel);
                    for(int k=-bins;k<=bins;k++)
                    {
                        int j=(size+k)%size;
                        double power=re[j]*re[j]+im[j]*im[j];
                        peaks[k+bins]=Math.Max(peaks[k+bins],power);
                        if(power>best){best=power;Offset=k*df;Span=span;}
                    }
                }
                for(int k=-bins;k<=bins;k++)
                    if(Math.Abs(k*df-Offset)>1.5/duration && peaks[k+bins]>=best*.65)Warning="多个候选峰，需复核";
                double ds=steps==0?0:2*drift/steps;
                best=Score(Offset,Span);
                for(int it=0;it<26;it++,df*=.5,ds*=.5)
                {
                    double f=Offset,d=Span;
                    for(int i=-1;i<=1;i++)
                        for(int j=steps==0?0:-1;j<=(steps==0?0:1);j++)
                        {
                            if(i==0 && j==0)continue;
                            double a=Math.Max(-limit,Math.Min(limit,f+i*df));
                            double b=Math.Max(-drift,Math.Min(drift,d+j*ds));
                            double score=Score(a,b);
                            if(score>best){best=score;Offset=a;Span=b;}
                        }
                }
                if(Math.Abs(Offset)>=limit*.9999 || drift>0 && Math.Abs(Span)>=drift*.9999)
                    Warning+=" 搜索触及边界";
            }
        }

        // Independent short reference fits supply the phase only. Never
        // qualify a weak measurement channel using the reference SNR test.
        sealed class ToneAccumulator
        {
            internal List<TonePoint> Points=new List<TonePoint>();
            internal ToneFit Total=new ToneFit();
            ToneFit part=new ToneFit(),left=new ToneFit(),right=new ToneFit();
            internal int Lost;
            internal List<Tuple<double,double,string>> Gaps=new List<Tuple<double,double,string>>();
            internal double WeightedPower,WeightedNoise;
            double hzSum,rate;
            long width,count,start;
            internal ToneAccumulator(double fs,long length,long segment)
            {rate=fs;count=length;width=segment;}
            internal void Push(long index,double value,double phase,double hz)
            {
                long end=Math.Min(count,start+width);
                if(count-end<width/2)end=count;
                if(Finite(phase))
                {
                    if(index<start+(end-start)/2)left.Add(value,phase);
                    else right.Add(value,phase);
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
            if(!(segment>0 && segment*f>=1.999999 && duration/segment<=100000))
                throw new ArgumentException("每段至少覆盖两个周期，总段数不超过 100000。");
            long width=Math.Max(4,(long)Math.Round(segment*fs));
            var acc=new ToneAccumulator(fs,count,width);
            double tracking=o.TrackingSeconds>0?o.TrackingSeconds:Math.Max(.25,4/f);
            if(external && !(tracking*f>=2 && tracking*f<=100 && tracking*fs<=1500000))
                throw new ArgumentException("参考跟踪窗应覆盖 2 至 100 周期，且不超过 150 万点。");
            int window=external?(int)Math.Min(count,Math.Round(tracking*fs)):0;
            var ring=external?new SignalRing(window):null;
            long n=0,head=0;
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
                        double t=n/fs;
                        double phase=Turn*t*(f+.5*search.Span*(t/duration-1));
                        acc.Push(n,v-origin,phase,f+search.Span*(t/duration-.5));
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
                        acc.Push(head+j,ring.Signal(head+j),phase,fit.Frequency);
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

        const string ToneHeader="row,method,start_s,end_s,effective_s,target_Hz,fit_Hz,rms,peak,phase_deg,raw_power,noise_power,net_power,error_rms,cumulative_rms,status,warning,stability,unit,alias";
        static string Cell(double value){return Finite(value)?Number(value):"";}
        static object Optional(double value){return Finite(value)?(object)value:null;}
        static AnalysisResult MeasureTone(SessionInfo s,MeasurementChannelOptions o,AnalysisOptions single,
            string directory,long first,long last,CancellationToken cancel)
        {
            bool external=single.ReferenceMode=="external", incoherent=!external && o.Method=="power";
            string mode=external?"external":o.Method;
            if(!new[]{"fixed","search","linear","external","power"}.Contains(mode))
                throw new ArgumentException("无效的单频测量模式。");
            if(!Finite(o.SegmentSeconds)||o.SegmentSeconds<0 || o.SegmentSeconds>86400 ||
                !Finite(o.TrackingSeconds)||o.TrackingSeconds<0)
                throw new ArgumentException("分段时间或跟踪窗无效。");
            double duration=(last-first)/s.Rate;
            if(duration*o.Frequency<1.999999)throw new ArgumentException("测量时段至少需要两个目标周期。");
            var search=new ToneSearch();
            if(mode=="search" || mode=="linear")search.Locate(s,o,first,last,cancel);
            var acc=IntegrateTone(s,o,single,first,last,search,cancel);
            var points=acc.Points;
            var good=points.Where(v=>v.N>0).ToList();
            int groups=good.Count,noiseGroups=good.Count(v=>Finite(v.Noise));
            double n=acc.Total.N;
            var vector=acc.Total.Solve();
            double raw=vector==null?double.NaN:incoherent?acc.WeightedPower/n:vector.Power;
            double density=noiseGroups>=3?acc.WeightedNoise/noiseGroups:double.NaN;
            double noise=density*(incoherent?groups:1)/n;
            double net=raw-noise;
            double rms=incoherent?Math.Sqrt(net):Math.Sqrt(raw);
            double phase=incoherent||vector==null||raw==0?double.NaN:vector.Phase*360/Turn;
            double actual=external?(groups==0?double.NaN:good.Sum(p=>p.Hz*p.N)/n):o.Frequency+search.Offset;
            double err=!incoherent?Math.Sqrt(noise/2):net>0?
                Math.Sqrt(noise*(noise+2*net)/groups)/(2*rms):double.NaN;

            // Conservative screening under a stationary white-noise model.
            // Include candidate multiplicity, never assign a confidence percentage.
            double log=Math.Log(1000*search.Trials);
            double threshold=noise*(incoherent?1+2*Math.Sqrt(log/groups)+2*log/groups:log);
            string quality=vector==null?"测量无效":!Finite(noise)||noiseGroups<6?"证据不足":
                raw>threshold && raw>0?"检出（估计）":"未可靠检出";
            string warning=search.Warning;
            if(noiseGroups<3 && groups>0)warning+=" 可用分段不足，无法估计噪声";
            if(vector==null)warning+=" 无有效积分样本";
            if(acc.Lost>0)warning+=" 参考失锁或跟踪窗不足 "+acc.Lost+" 窗";
            if(vector!=null && (raw<=threshold || noiseGroups<6))warning+=" 弱信号幅值可能偏高，相位不可靠";
            if(incoherent && !(net>=0))warning+=" 无法估计修正幅值";
            if((acc.Lost>0 || search.Warning!="") && quality=="检出（估计）")quality="需复核";
            string stability=DiagnoseTone(points,density,o.Diagnose,external);
            if(o.Diagnose && mode=="linear" && Math.Abs(search.Span)*duration>1 && quality=="检出（估计）")
                stability="拟合到线性漂移 · "+stability;
            if(o.Diagnose && mode=="search" && Math.Abs(search.Offset)*duration>.1 && quality=="检出（估计）")
                stability="存在频偏 · "+stability;
            double offset=actual-o.Frequency;
            var summary=BaseSummary(s,first,last-first);
            summary["method"]=mode;summary["quality"]=quality;summary["warning"]=warning.Trim();
            summary["nominalFrequencyHz"]=o.Frequency;summary["referenceMode"]=single.ReferenceMode;
            summary["fitHz"]=mode=="fixed"||incoherent?null:Optional(actual);
            summary["offsetHz"]=mode=="fixed"||incoherent?null:Optional(offset);
            if(mode=="linear"){summary["startHz"]=actual-search.Span/2;summary["endHz"]=actual+search.Span/2;}
            summary["driftHzPerSecond"]=mode=="linear"?Optional(search.Span/duration):null;
            summary["rms"]=Optional(rms);summary["peak"]=Optional(Math.Sqrt(2)*rms);
            summary["phaseDegrees"]=Optional(phase);summary["rawPower"]=Optional(raw);
            summary["netPower"]=Optional(net);summary["noisePower"]=Optional(noise);
            summary["noiseRms"]=Optional(Math.Sqrt(noise));summary["errorRms"]=Optional(err);
            summary["effectiveSeconds"]=n/s.Rate;summary["stability"]=stability;
            summary["validRows"]=groups;summary["invalidRows"]=points.Count-groups;
            summary["lostWindows"]=acc.Lost;summary["screeningThresholdPower"]=Optional(threshold);
            summary["noiseModel"]="Independent half-segment differences, stationary noise approximation; drift or correlated noise can bias estimates.";

            var result=new AnalysisResult{Kind="lockin",Summary=summary};
            string file=Path.Combine(directory,"lockin.csv");
            result.OutputFiles=new[]{file};
            string[] names={"累计有效值","分段有效值","频偏","相位"};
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
                    Number(o.Frequency),incoherent||mode=="fixed"?"":Cell(actual),Cell(rms),Cell(Math.Sqrt(2)*rms),Cell(phase),
                    Cell(raw),Cell(noise),Cell(net),Cell(err),Cell(rms),quality,warning,stability})+suffix);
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
                    if(incoherent)p.Cumulative=valid&&used>=3?Math.Sqrt((powerSum-noiseSum*validCount/used)/samples):double.NaN;
                    double angle=power>0?p.Phase*360/Turn:double.NaN;
                    double begin=i==0?0:points[i-1].End;
                    writer.WriteLine(string.Join(",",new[]{"segment",mode,Number(start+begin),Number(start+p.End),Number(p.N/s.Rate),
                        Number(o.Frequency),Cell(p.Hz),Cell(Math.Sqrt(power)),Cell(Math.Sqrt(2*power)),Cell(angle),
                        Cell(power),Cell(p.Noise),Cell(power-p.Noise),"",Cell(p.Cumulative),valid?"有效段":"无效段",p.Reason,""})+suffix);
                    for(int j=0;j<4;j++)series[j].X[i]=start+(j==0?p.End:p.Time);
                    series[0].Y[i]=p.Cumulative;series[1].Y[i]=Math.Sqrt(power);
                    series[2].Y[i]=p.Hz-o.Frequency;series[3].Y[i]=angle;
                }
            }
            result.Series.AddRange(series);
            return result;
        }
    }
}
