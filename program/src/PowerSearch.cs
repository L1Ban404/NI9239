using System;
using System.Collections.Generic;

namespace Ni9239
{
    public static partial class AnalysisEngine
    {
        sealed partial class ToneSearch
        {
            internal long PowerWidth;
            internal double PowerPsd=double.NaN;
            double[] sums;
            long stride;
            double rate,center;

            long PowerGrouping(MeasurementChannelOptions o,double fs,long group)
            {
                rate=fs;center=o.Frequency;
                double seconds=o.SegmentSeconds;
                if(seconds>0 && (seconds*center<1.999999 || duration/seconds>100000))
                    throw new ArgumentException("每段至少覆盖两个周期，总段数不超过 100000。");
                // Keep enough baseband points for the windowed side bands.
                double shortest=seconds>0?seconds:Math.Max(Math.Min(12/center,duration/8),duration/256);
                stride=Math.Max(1,Math.Min(group,(long)(fs*shortest/96)));
                return stride;
            }

            sealed class Band
            {
                internal int Start,Length;
                internal double Mean;
            }

            // Omit partial groups only in the pilot. The final fit uses every sample.
            List<Band> Bands(long width,long begin,long end)
            {
                var result=new List<Band>();
                for(long pos=begin;pos<end;pos+=width)
                {
                    int first=(int)((pos+stride-1)/stride),last=(int)(Math.Min(pos+width,end)/stride);
                    if(last-first<4 || (last-first)*stride<.5*Math.Min(width,samples))continue;
                    double sum=0;
                    for(int i=first;i<last;i++)sum+=sums[i];
                    result.Add(new Band{Start=first,Length=last-first,Mean=sum/((last-first)*stride)});
                }
                return result;
            }

            double Joint(List<Band> bands,double offset)
            {
                double total=0,n=0;
                foreach(var b in bands)
                {
                    long count=b.Length*stride;
                    total+=Score(offset,b.Length,count,b.Mean,b.Start);
                    n+=count;
                }
                return total/n;
            }

            double Peak(List<Band> bands,bool warn)
            {
                int size=1;
                foreach(var b in bands)while(size<4*b.Length)size*=2;
                double df=1/(size*step);
                int bins=(int)Math.Floor(limit/df);
                var sum=new double[2*bins+1];
                var re=new double[size];var im=new double[size];
                foreach(var b in bands)
                {
                    Array.Clear(re,0,size);Array.Clear(im,0,size);
                    for(int i=0;i<b.Length;i++)
                    {
                        int j=i+b.Start;
                        re[i]=x[j]-b.Mean*dcCos[j];
                        im[i]=y[j]+b.Mean*dcSin[j];
                    }
                    Welch.Fft(re,im,token);
                    for(int k=-bins;k<=bins;k++)
                    {
                        int j=(size+k)%size;
                        sum[k+bins]+=(re[j]*re[j]+im[j]*im[j])/b.Length;
                    }
                }
                int peak=bins;
                for(int i=0;i<sum.Length;i++)if(sum[i]>sum[peak])peak=i;
                if(warn && sum[peak]>0)
                    for(int i=0;i<sum.Length;i++)
                        if(Math.Abs(i-peak)*df*PowerWidth/rate>1.5 && sum[i]>=.65*sum[peak])
                        {Warning+=" 多个候选峰";break;}
                double offset=(peak-bins)*df,best=Joint(bands,offset);
                for(int it=0;it<(warn?23:10);it++,df*=.5)
                {
                    double f=offset;
                    for(int sign=-1;sign<=1;sign+=2)
                    {
                        double trial=Math.Max(-limit,Math.Min(limit,f+sign*df));
                        double score=Joint(bands,trial);
                        if(score>best){best=score;offset=trial;}
                    }
                }
                return offset;
            }

            // Median of individual one-sided Hann periodograms, not of averaged
            // powers. Normalize by the actual sample rate and window energy.
            double FloorPsd(List<Band> bands,double offset)
            {
                var powers=new List<double>();
                foreach(var b in bands)
                {
                    token.ThrowIfCancellationRequested();
                    double seconds=b.Length*step;
                    double margin=Math.Min(center+offset,rate*.5-center-offset)*seconds;
                    int radius=(int)Math.Min(14,.45*margin);
                    if(radius<4)continue;
                    var window=new double[b.Length];
                    for(int i=0;i<b.Length;i++)window[i]=.5-.5*Math.Cos(Turn*(i+.5)/b.Length);
                    for(int k=-radius;k<=radius;k++)
                    {
                        double delta=offset+k/seconds,hz=center+delta;
                        if(Math.Abs(k)<4 || hz*seconds<2 || (rate*.5-hz)*seconds<2 ||
                            Math.Abs(delta)*step>.45)continue;
                        double a=0,d=0;
                        double angle=Turn*step*delta;
                        var osc=new Oscillator(angle);
                        for(int i=0;i<b.Length;i++)
                        {
                            int j=b.Start+i;
                            double w=window[i];
                            osc.Step(i,.5*angle);
                            double c=osc.C,s=osc.S;
                            double u=x[j]-b.Mean*dcCos[j],v=y[j]+b.Mean*dcSin[j];
                            a+=w*(u*c+v*s);d+=w*(v*c-u*s);
                        }
                        powers.Add(2*(a*a+d*d)/(.375*b.Length*stride*rate));
                    }
                }
                if(powers.Count<12)return double.NaN;
                powers.Sort();
                return (powers[(powers.Count-1)/2]+powers[powers.Count/2])/(2*Math.Log(2));
            }

            static double Merit(double raw,double floor,int count)
            {
                double net=raw-floor;
                return net-2*floor/Math.Sqrt(count)-3*Math.Sqrt(floor*(floor+2*Math.Max(0,net))/count);
            }

            void LocatePower(MeasurementChannelOptions o,double fs)
            {
                Split=0; // no coherent phase validation for this mode
                long manual=(long)Math.Round(o.SegmentSeconds*fs);
                long min=Math.Max((long)Math.Ceiling(4*fs/center),Math.Min((long)Math.Ceiling(12*fs/center),samples/8));
                long chosen=manual>0?manual:Math.Min(samples,Math.Max(min,samples/8));
                double best=double.NegativeInfinity,longPower=0,selectedPower=0;
                int tested=0;
                // The training interval ends at the last complete segment before
                // the midpoint. Selection never sees the second half.
                for(int count=8;count<=256;count*=2)
                {
                    long width=manual>0?manual:Math.Max(min,samples/count);
                    if(width>samples/2)break;
                    var train=Bands(width,0,samples/2/width*width);
                    if(train.Count==0)break;
                    tested++;
                    double offset=Peak(train,false);
                    double floor=FloorPsd(train,offset)*rate/width;
                    if(!Finite(floor))break;
                    double raw=Joint(train,offset);
                    if(count==8)longPower=raw-floor;
                    // Prefer recovered signal power with a penalty for the much
                    // higher variance of short segments near the noise floor.
                    double merit=Merit(raw,floor,train.Count);
                    if(merit>best+.01*raw)
                    {
                        best=merit;chosen=width;selectedPower=raw-floor;
                    }
                    if(manual>0 || width==min)break;
                }
                // Extend the shortest scale only after substantial coherent loss.
                // A small rise can be leakage from a nearby stable interferer.
                if(manual==0 && chosen==samples/256 && chosen>min && selectedPower>0 && longPower<.65*selectedPower)
                {
                    var training=Bands(chosen,0,samples/2/chosen*chosen);
                    double f=Peak(training,false);
                    for(long width=chosen/2;width>=min && width>=stride*24;width/=2)
                    {
                        tested++;
                        var pieces=Bands(width,0,samples/2/width*width);
                        double floor=FloorPsd(pieces,f)*rate/width;
                        if(!Finite(floor))break;
                        double raw=Joint(pieces,f);
                        double merit=Merit(raw,floor,pieces.Count);
                        if(merit>best+.01*raw){best=merit;chosen=width;}
                    }
                }
                PowerWidth=chosen;
                Trials=Math.Max(1,tested)*(1+2*limit*chosen/rate);
                var all=Bands(chosen,0,samples);
                TrainHz=double.NaN;
                if(all.Count==0){Warning="分段样本不足";return;}
                long split=samples/2/chosen*chosen;
                var a=Bands(chosen,0,split);
                // Keep the original segment grid: shifting it at an odd midpoint
                // can put every phase reversal inside a validation segment.
                long validationStart=((samples+1)/2+chosen-1)/chosen*chosen;
                var b=Bands(chosen,validationStart,samples/chosen*chosen);
                if(a.Count>0 && b.Count>0)
                {
                    double candidate=Peak(a,false);
                    TrainHz=center+candidate;
                    double left=Joint(a,candidate),right=Joint(b,candidate);
                    double na=FloorPsd(a,candidate)*rate/chosen,nb=FloorPsd(b,candidate)*rate/chosen;
                    if(a.Count>=3 && b.Count>=3 && Finite(na) && Finite(nb))
                    {
                        if(Math.Abs(candidate)>=limit*.9999 && limit*chosen/rate>.1)Validation="训练频率触及边界";
                        else if(left<=na*(1+3/Math.Sqrt(a.Count)) || right<=nb*(1+3/Math.Sqrt(b.Count)))
                            Validation="半段证据不足";
                        else if(Math.Min(left-na,right-nb)<.0625*Math.Max(left-na,right-nb))
                            Validation="功率不一致";
                        else Validation="通过";
                    }
                }
                Offset=Peak(all,true);
                if(Validation=="通过" && Math.Abs(center+Offset-TrainHz)*chosen/rate>.5)
                    Validation="候选频率不一致";
                PowerPsd=FloorPsd(all,Offset);
                if(Math.Abs(Offset)>=limit*.9999)Warning+=" 搜索触及边界";
            }
        }
    }
}
