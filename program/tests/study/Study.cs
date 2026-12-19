using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
namespace Ni9239 {
public static partial class AnalysisEngine {
    [ThreadStatic] static SampleBlock[] StudyBlocks;
    static readonly int[] Frequencies={1,10,50,100},Times={30,120,600,1800},Levels={0,-10,-15,-20,-25,-30,-35,-40};
    static readonly int[] Intervals={0,1,5,30,120},Spans={0,10,100,1000};
    static double Next(ref uint x) {
        x^=x<<13;x^=x>>17;x^=x<<5;return (x+.5)/4294967296.0;
    }
    // Job file: unique id, grid index, independent trial, sample rate, target present, width override.
    static string RunPair(string line){
        var fields=line.Split(',');
        int code=int.Parse(fields[1]),index=code,rep=int.Parse(fields[2]),rate=int.Parse(fields[3]);
        int f=Frequencies[index%4];index/=4;
        int seconds=Times[index%4];index/=4;
        int db=Levels[index%8];index/=8;
        int interval=Intervals[index%5];index/=5;
        int ppm=Spans[index%4],noise=index/4;
        bool present=fields[4]=="1";
        int n=seconds*rate;
        uint seed=unchecked((uint)(code+7680*rep+1)*2654435761u);
        uint phase=seed,random=seed^0x9e3779b9u;
        if(random==0)random=1234567;
        double span=f*ppm*1e-6*(Next(ref phase)<.5?-1:1);
        double half=double.Parse(fields[5],CultureInfo.InvariantCulture);
        if(half==0)half=Math.Max(.01,.001*f);
        double theta=Next(ref phase)*Turn,other=Next(ref phase)*Turn;
        double next=interval==0?double.PositiveInfinity:-interval*Math.Log(Next(ref phase));
        // AR(1) normalized to the exact fraction of variance below 256 Hz.
        double ar=noise==1?Math.Exp(-Turn*8/rate):0;
        double fraction=rate==512?1:2/Math.PI*Math.Atan((1+ar)/(1-ar)*Math.Tan(Math.PI*256/rate));
        double sigma=.01/Math.Sqrt(fraction),rms=present?.01*Math.Pow(10,db/20.0):0;
        double amp=Math.Sqrt(2)*rms,innovation=sigma*Math.Sqrt(12*(1-ar*ar));
        double filtered=0,energy=0,neighbor=f+.75*half;
        for(int j=0;j<rate/4;j++)filtered=ar*filtered+innovation*(Next(ref random)-.5);
        int jumps=0;
        if(StudyBlocks==null || StudyBlocks[0].Data.Length<n)
            StudyBlocks=new[]{new SampleBlock{Stride=1,Data=new double[n]}};
        var block=StudyBlocks[0];block.Count=n;block.Rate=rate;
        for(int i=0;i<n;i++){
            double t=(double)i/rate;
            while(t>=next){
                jumps++;theta+=Turn*(Next(ref phase)-.5);
                next-=interval*Math.Log(Next(ref phase));
            }
            filtered=ar*filtered+innovation*(Next(ref random)-.5);
            energy+=filtered*filtered;
            double v=filtered+amp*Math.Cos(theta+Turn*t*(f+.5*span*(t/seconds-1)));
            if(noise==2)v+=Math.Sqrt(2)*.005*Math.Pow(10,db/20.0)*Math.Cos(other+Turn*neighbor*t);
            block.Data[i]=v;
        }
        var s=new SessionInfo{Rate=rate,SampleCount=n,EnabledChannels=new[]{true,false,false,false}};
        var cells=new List<object>{line,f,seconds,db,interval,ppm,noise,seed,jumps,half,rms,Math.Sqrt(energy/n),present?10*Math.Log10(rms*rms*n/energy):double.NaN};
        foreach(string mode in new[]{"search","power"}){
            var o=new MeasurementChannelOptions{Method=mode,Frequency=f,Enabled=true,Diagnose=true,SearchHz=half};
            var watch=Stopwatch.StartNew();
            var row=(Dictionary<string,object>)MeasureTone(s,o,new AnalysisOptions{ReferenceMode="internal"},"",0,n,CancellationToken.None).Summary;
            watch.Stop();
            foreach(string key in new[]{"quality","rms","fitHz","rmsStandardUncertainty","localNoisePsd","crossValidation","validRows","warning"})
                cells.Add(row[key]);
            cells.Add(watch.Elapsed.TotalMilliseconds);
        }
        return string.Join(",",cells.Select(x=>Convert.ToString(x,CultureInfo.InvariantCulture)));
    }
    static void Main(string[] args){
        string path=args[1];
        var done=new HashSet<string>();
        if(File.Exists(path))foreach(string line in File.ReadLines(path)){
            if(line.Split(',').Length!=36)throw new InvalidDataException("Incomplete row: "+line);
            done.Add(line.Split(',')[0]);
        }
        string[] jobs=File.ReadAllLines(args[0]).Where(t=>!done.Contains(t.Split(',')[0])).ToArray();
        var timer=Stopwatch.StartNew();int count=0;
        using(var w=new StreamWriter(path,true,new System.Text.UTF8Encoding(false))){
            if(done.Count==0)w.WriteLine("id,grid,rep,rate,present,override,f,seconds,db,interval,ppm,noise,seed,jumps,half,rms,noiseRms,fullDb,"+
                string.Join(",",new[]{"s","p"}.SelectMany(m=>"quality,rms,hz,u,psd,cv,k,warning,ms".Split(',').Select(k=>m+k))));
            Parallel.ForEach(jobs,new ParallelOptions{MaxDegreeOfParallelism=int.Parse(args[2])},job=>{
                string row=RunPair(job);
                lock(w){
                    w.WriteLine(row);
                    if(++count%50==0 || jobs.Length<50){w.Flush();if(count%500==0)Console.WriteLine(count+"/"+jobs.Length+" "+timer.Elapsed);}
                }
            });
        }
        Console.WriteLine("pairs="+count+" time="+timer.Elapsed+" peak="+Process.GetCurrentProcess().PeakWorkingSet64);
    }
}
}
