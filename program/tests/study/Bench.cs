using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Collections.Generic;
using Ni9239;

class Bench {
    static readonly CancellationToken token=CancellationToken.None;
    static void Run(string root,int rep){
        int n=512*600+137;
        var s=new SessionInfo{Directory=root,Source="hardware",Device="synthetic-test-fixture",Rate=512,RateRequested=512,Format="bin",State="completed"};
        var watch=Stopwatch.StartNew();
        using(var writer=new SessionWriter(s)){
            for(int start=0;start<n;start+=2048){
                int len=Math.Min(n-start,2048);
                var v=new double[len*4];
                for(int i=0;i<len;i++){
                    double p=2*Math.PI*10*(start+i)/512;
                    v[i*4]=.01*Math.Cos(p+.3);v[i*4+1]=Math.Cos(p);
                    v[i*4+2]=.25;v[i*4+3]=start+i==n-1?2:0;
                }
                writer.Write(new SampleBlock{Stride=4,Data=v,Count=len,StartIndex=start,Rate=512});
            }
        }
        Log(rep,"write",watch,n);
        var opt=new AnalysisOptions{Kind="data",VirtualChannels=new[]{new VirtualChannelDefinition{Enabled=true,Expression="ai0+ai2"}},
            ChannelSettings=new[]{new ChannelProcessingOptions{Enabled=true,Channel=1,Filter="lowpass",Cutoff=10},
            new ChannelProcessingOptions{Enabled=true,Channel=4,Coupling="ac"}}};
        watch.Restart();
        var input=SignalProcessing.Prepare(s,opt,Path.Combine(root,"prep"),token);
        Log(rep,"filter-function-AC",watch,input.SampleCount);
        if(input.SampleCount!=n)throw new Exception("sample count");
        int read=0;double sum=0,energy=0;
        foreach(var b in SessionIO.Read(input,token))for(int i=0;i<b.Count;i++){
            int off=i*b.Stride;
            sum+=b.Data[off+4];
            if(read>=512)energy+=b.Data[off+1]*b.Data[off+1];
            if(b.Data[off+3]!=(read==n-1?2:0))throw new Exception("roundtrip");
            read++;
        }
        if(read!=n || Math.Abs(sum/n)>1e-12 || Math.Abs(energy/(n-512)-.25)>.0001)throw new Exception("AC or filter");
        ReadBytes=0; // exclude independent fixture checks
        foreach(string kind in new[]{"stats","full","welch","fixed","external","search","power"}){
            var o=new AnalysisOptions{Kind="data",ChannelSettings=new[]{
                new ChannelProcessingOptions{Channel=0,StatsEnabled=true,TimeEnabled=true,PsdEnabled=kind!="stats",SpectrumMode=kind,FrequencyMaximum=15,TargetHz=.5},
                new ChannelProcessingOptions{Channel=3,TimeEnabled=true}}};
            if(kind!="full"&&kind!="stats"&&kind!="welch")o=new AnalysisOptions{Kind="lockin",MeasurementChannels=new[]{
                new MeasurementChannelOptions{Enabled=true,Channel=0,Method=kind,Frequency=10,Diagnose=true}}};
            watch.Restart();
            var r=AnalysisEngine.Run(input,o,Path.Combine(root,kind),token);
            watch.Stop();
            var row=(Dictionary<string,object>)((List<object>)((Dictionary<string,object>)r.Summary)["channels"])[0];
            if(o.Kind=="data"){
                if((long)row["count"]!=n || r.Series.First(z=>z.Channel==3).Y.Max()!=2)throw new Exception("tail");
                if(kind!="stats" && Math.Abs((double)row["peakFrequencyHz"]-10)>.002)throw new Exception("peak");
                Log(rep,kind,watch,kind=="stats"?n:Convert.ToInt64(row["spectralCoveredSamples"]));
            }else{
                if(Math.Abs((double)row["peak"]-.01)>1e-5)throw new Exception(kind+" amplitude");
                Log(rep,kind,watch,(double)row["effectiveSeconds"]*512);
            }
        }
    }
    static void Log(int rep,string task,Stopwatch timer,double count){
        Console.WriteLine("{0},{1},{2},{3},{4},{5}",rep,task,timer.Elapsed.TotalMilliseconds,count,Process.GetCurrentProcess().PeakWorkingSet64,ReadBytes);
        ReadBytes=0;
    }
    public static long ReadBytes;
    static void Main(){
        Console.WriteLine("rep,task,ms,samples,processPeak,logicalPayloadBytes");
        for(int rep=0;rep<6;rep++){
            string path=Path.Combine(Path.GetTempPath(),"ni-study-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            try{Run(path,rep);}finally{Directory.Delete(path,true);}
        }
    }
}
