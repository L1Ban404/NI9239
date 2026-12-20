using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Ni9239
{
    public static partial class AnalysisEngine
    {
        // Regress crossing time on edge number. Separate intercepts for each
        // polarity prevent duty cycle and DC offset from biasing the slope.
        sealed class EdgeTimes
        {
            internal long Count;
            double previous, mean, shortest=double.PositiveInfinity, longest;
            internal double Covariance, Weight;

            internal void Add(double time)
            {
                if(Count>0)
                {
                    double dt=time-previous;
                    shortest=Math.Min(shortest,dt);
                    longest=Math.Max(longest,dt);
                }
                previous=time;
                double delta=time-mean;
                mean+=delta/(Count+1);
                Covariance+=0.5*Count*delta;
                Weight+=0.25*Count*(Count+1);
                Count++;
            }

            internal bool Consistent(double period)
            {
                double tolerance=Math.Max(1.1,0.15*period);
                return Count<2 || (shortest>=period-tolerance && longest<=period+tolerance);
            }
        }

        internal sealed class CycleStatistics
        {
            readonly EdgeTimes rising=new EdgeTimes(),falling=new EdgeTimes();
            readonly double middle,low,high;
            readonly long length,stride;
            readonly double[] preview;
            int state,used;
            double blockSum;
            long nextBoundary;
            double prior,crossing=double.NaN;
            internal long Cycles;
            internal double Start,End,Frequency;
            internal string Method="",Reason="";
            internal double Mean,Min=double.PositiveInfinity,Max=double.NegativeInfinity;
            double weight,m2;
            internal double Deviation {get{return Math.Sqrt(Math.Max(0,m2/weight));}}
            // Weighted population deviation is RMS after subtracting the cycle mean.
            internal double AcEquivalentPeak {get{return Math.Sqrt(2)*Deviation;}}
            internal double Rms {get{return Math.Sqrt(Math.Max(0,m2/weight+Mean*Mean));}}

            internal CycleStatistics(long n,double min,double max)
            {
                length=n;
                middle=0.5*min+0.5*max;
                low=middle-0.12*(max-min);
                high=middle+0.12*(max-min);
                stride=1+(n-1)/4096;
                preview=new double[n/stride];
                nextBoundary=stride;
                if(n<8)Reason="样本过少，无法可靠测量周期。";
                else if(!(max>min))Reason="恒定信号没有可测周期。";
            }

            internal void Observe(long index,double value)
            {
                // Average adjacent samples before reducing the fit input. A partial
                // tail would shift the last sample off the uniform fit grid.
                if(nextBoundary>0)
                {
                    blockSum+=value-middle;
                    if(index+1==nextBoundary)
                    {
                        preview[used++]=blockSum/stride;
                        nextBoundary=(rising.Count>34 || falling.Count>34)?0:nextBoundary+stride;
                        blockSum=0;
                    }
                }
                if(index==0){state=value<=middle?-1:1;prior=value;return;}
                // Interpolate at 50%, then require passage through the outer
                // threshold to confirm an edge. Carry state across file blocks.
                if(state<0)
                {
                    if(prior<=middle && value>middle)crossing=index-1+(middle-prior)/(value-prior);
                    if(value>=high && !double.IsNaN(crossing))
                    {rising.Add(crossing);state=1;crossing=double.NaN;}
                }
                else
                {
                    if(prior>=middle && value<middle)crossing=index-1+(middle-prior)/(value-prior);
                    if(value<=low && !double.IsNaN(crossing))
                    {falling.Add(crossing);state=-1;crossing=double.NaN;}
                }
                prior=value;
            }

            // Least-squares fit of DC + cos + sin. Only the period is refined;
            // all displayed statistics still come from the actual waveform.
            double Explained(double turns,double center)
            {
                var fit=new ToneFit();
                var oscillator=new Oscillator(Turn*turns*stride/length);
                double c=0,s=0;
                for(int i=0;i<used;i++)
                {
                    oscillator.Step(i,0);
                    double v=preview[i]-center;
                    fit.Add(v,oscillator.C,oscillator.S);
                    c+=v*oscillator.C;s+=v*oscillator.S;
                }
                // ToneFit uses the negative sine quadrature for its phase convention.
                var point=fit.Solve();
                return point==null ? 0 : Math.Sqrt(2)*(point.X*c-point.Y*s);
            }

            bool Refine(ref double turns,CancellationToken cancel)
            {
                if(used!=preview.Length || used<16 || turns>32 || turns>used/6.0)return false;
                double center=preview.Average(),energy=0;
                foreach(double value in preview)energy+=(value-center)*(value-center);
                if(!(energy>0))return false;
                double a=turns>0?Math.Max(0.65,turns-0.35):0.65;
                double b=turns>0?turns+0.35:2.1;
                const double ratio=0.6180339887498949;
                double x=b-ratio*(b-a),y=a+ratio*(b-a);
                double left=Explained(x,center),right=Explained(y,center);
                for(int i=0;i<42;i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(left>right){b=y;y=x;right=left;x=b-ratio*(b-a);left=Explained(x,center);}
                    else{a=x;x=y;left=right;y=a+ratio*(b-a);right=Explained(y,center);}
                }
                if(Math.Max(left,right)<0.99*energy)return false;
                turns=left>right?x:y;
                return true;
            }

            internal void SelectWindow(double rate,CancellationToken cancel)
            {
                SelectCore(rate,cancel);
                if(Cycles!=0 || stride!=1 || used!=length || used<16)return;
                // Retry only when a large isolated excursion obscured the edges.
                // This copy affects period detection only, never the measured RMS.
                var clean=(double[])preview.Clone();
                var sorted=(double[])preview.Clone();
                Array.Sort(sorted);
                double span=sorted[used-2]-sorted[1];
                if(!(span>0) || sorted[used-1]-sorted[0]<span*1.4)return;
                int removed=0;
                for(int i=1;i<used-1;i++)
                {
                    double a=preview[i-1],b=preview[i+1];
                    if(Math.Abs(a-b)<.15*span && Math.Abs(preview[i]-(a+b)/2)>.7*span)
                    {clean[i]=(a+b)/2;removed++;}
                }
                if(removed!=1)return;
                var retry=new CycleStatistics(length,clean.Min(),clean.Max());
                for(int i=0;i<used;i++)retry.Observe(i,clean[i]);
                retry.SelectCore(rate,cancel);
                if(retry.Cycles==0 || retry.Method!="sine_fit")return;
                Cycles=retry.Cycles;Start=retry.Start;End=retry.End;
                Frequency=retry.Frequency;Method=retry.Method;Reason="";
            }

            void SelectCore(double rate,CancellationToken cancel)
            {
                if(Reason.Length!=0)return;
                double denom=rising.Weight+falling.Weight;
                double period=denom>0?(rising.Covariance+falling.Covariance)/denom:0;
                double turns=period>0?length/period:0;
                if(period>0 && (!rising.Consistent(period)||!falling.Consistent(period)||
                    Math.Abs(turns-rising.Count)>1.1||Math.Abs(turns-falling.Count)>1.1))
                {Reason="边沿间隔不稳定，无法确认周期。";return;}
                bool sine=Refine(ref turns,cancel);
                if(!(turns>0)){Reason="未找到足够的同向边沿，无法确认完整周期。";return;}
                if(turns>length/6.0+1e-6){Reason="每周期采样点不足 6 个。";return;}
                // Snap only numerical roundoff near an integer number of turns.
                if(Math.Abs(turns-Math.Round(turns))<1e-6)turns=Math.Round(turns);
                Cycles=(long)Math.Floor(turns);
                if(Cycles<1){Reason="分析区间内不足一个完整周期。";return;}
                Method=sine?"sine_fit":"edge_regression";
                Frequency=rate*turns/length;
                Start=Math.Max(0,(length-length*(Cycles/turns))*0.5);
                End=length-Start;
            }

            // Each sample represents one sample interval. Split the two
            // boundary weights rather than rounding the period to samples.
            internal void Accumulate(long i,double value)
            {
                if(i+1<=Start||i>=End)return;
                double w=Math.Min(i+1.0,End)-Math.Max((double)i,Start);
                double delta=value-Mean;
                weight+=w;
                Mean+=delta*(w/weight);
                m2+=w*delta*(value-Mean);
                Min=Math.Min(Min,value);Max=Math.Max(Max,value);
            }

            internal void UseWholeInterval(RunningStats range)
            {
                Mean=range.Mean;Min=range.Min;Max=range.Max;
                weight=range.Count;m2=range.M2;
            }

            internal void Report(Dictionary<string,object> row)
            {
                bool ok=Cycles>0;
                row["cycleCount"]=Cycles;
                row["frequencyValid"]=ok;
                row["frequencyStatus"]=ok?"valid":"no_reliable_period";
                row["frequencyReason"]=Reason;
                row["frequencyMethod"]=Method;
                row["frequencyHz"]=ok?(object)Frequency:null;
                row["cycleStartOffsetSamples"]=ok?(object)Start:null;
                row["cycleEndOffsetSamples"]=ok?(object)End:null;
                row["meanV"]=ok?(object)Mean:null;
                row["rmsV"]=ok?(object)Rms:null;
                row["cycleStdDev"]=ok?(object)Deviation:null;
                row.Remove("sampleStdDevV");
                row["minV"]=ok?(object)Min:null;
                row["maxV"]=ok?(object)Max:null;
                row["peakToPeakV"]=ok?(object)(Max-Min):null;
                row["acEquivalentPeak"]=ok?(object)AcEquivalentPeak:null;
            }
        }

        // Process every enabled channel in the same two scans. Short records
        // share the PSD cache; long records use bounded, sequential reads.
        static CycleStatistics[] MeasureCycles(SessionInfo session,long first,long last,
            RunningStats[] ranges,double[][] cache,CancellationToken cancel)
        {
            long n=last-first;
            var cycles=new CycleStatistics[ranges.Length];
            for(int c=0;c<ranges.Length;c++)
                if(ranges[c].Count>0)cycles[c]=new CycleStatistics(n,ranges[c].Min,ranges[c].Max);
            for(int pass=0;pass<2;pass++)
            {
                var active=Enumerable.Range(0,cycles.Length).Where(c=>cycles[c]!=null && cycles[c].Reason.Length==0 && (pass==0 || cycles[c].Start>0)).ToArray();
                if(active.Length==0)break;
                bool detect=pass==0;
                if(active.All(c=>cache[c]!=null))
                {
                    foreach(int c in active)
                        for(int i=0;i<n;i++)
                        {
                            if((i&8191)==0)cancel.ThrowIfCancellationRequested();
                            if(detect)cycles[c].Observe(i,cache[c][i]);
                            else cycles[c].Accumulate(i,cache[c][i]);
                        }
                }
                else
                {
                    long offset=0;
                    foreach(var block in Selected(session,first,last,null,cancel))
                    {
                        cancel.ThrowIfCancellationRequested();
                        for(int i=0;i<block.Count;i++,offset++)
                            foreach(int c in active)
                            {
                                double value=block.Data[i*block.Stride+c];
                                if(detect)cycles[c].Observe(offset,value);
                                else cycles[c].Accumulate(offset,value);
                            }
                    }
                    if(offset!=n)throw new InvalidDataException("周期统计选段不完整。");
                }
                if(detect)foreach(int c in active)
                {
                    cycles[c].SelectWindow(session.Rate,cancel);
                    if(cycles[c].Cycles>0 && cycles[c].Start==0)cycles[c].UseWholeInterval(ranges[c]);
                }
            }
            return cycles;
        }
    }
}
