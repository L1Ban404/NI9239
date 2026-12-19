using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using Ni9239;

class Regression
{
    static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
    static void Main(string[] args)
    {
        var token=CancellationToken.None;
        var opt=new ChannelProcessingOptions{FrequencyMinimum=0,FrequencyMaximum=100};
        Check(!opt.HasAnalysis && !new MeasurementChannelOptions().Enabled,"default off");
        var psd=new Spectrum(50000,50000000,opt,1);
        var info=new Dictionary<string,object>();psd.Describe(info);
        double df=(double)info["resolutionHz"];
        Console.WriteLine("df="+df);
        Check(df>=.001 && df<.001001,"1000 s spacing");
        double w=2*Math.PI/50000;
        double[] pattern=Enumerable.Range(0,50000).Select(i=>Math.Sin(13*w*i)+.5*Math.Cos(17*w*i)+Math.Sin(6250*w*i+41*w*i)).ToArray();
        for(int n=0;n<1000;n++)foreach(double x in pattern)psd.Add(x,token);
        var result=psd.Finish();int peak=Array.IndexOf(result.Pxx,result.Pxx.Max());
        Check(Math.Abs(result.Frequency[peak]-13)<df,"dominant tone");
        Check(Math.Abs(result.Pxx.Sum()*df-.625)<.0005,"integrated power and alias rejection");
        Check(result.Pxx[(int)Math.Round(41/df)]<result.Pxx[peak]*1e-9,"folding band");
        var rand=new Random(42);var noise=Enumerable.Range(0,1001).Select(i=>rand.NextDouble()-.5).ToArray();
        var welch=new StreamingWelch(1000,301,.5);
        foreach(double x in noise)welch.Add(x,token);
        var spectrum=welch.Finish();
        Check(spectrum.Segments==5,"Welch overlap");
        double[] win=Enumerable.Range(0,301).Select(i=>.5-.5*Math.Cos(2*Math.PI*i/301)).ToArray();
        for(int k=0;k<=150;k++)
        {
            double expected=0;
            for(int j=0;j<5;j++)
            {
                double mean=noise.Skip(j*150).Take(301).Average(),re=0,im=0;
                for(int i=0;i<301;i++){
                    double t=2*Math.PI*i*k/301,v=win[i]*(noise[j*150+i]-mean);
                    re+=v*Math.Cos(t);im-=v*Math.Sin(t);
                }
                expected+=(re*re+im*im)*(k==0?1:2)/(5000*win.Sum(v=>v*v));
            }
            if(Math.Abs(expected-spectrum.Pxx[k])>1e-11)throw new Exception("DFT "+k);
        }
        Check(true,"white noise vs independent DFT");
        if(args.Length==0)return;
        var source=SessionIO.Load(args[0]);
        string root=Path.Combine(Path.GetTempPath(),"ni-check-"+Guid.NewGuid().ToString("N"));
        var settings=new AnalysisOptions{Kind="data",ChannelSettings=new[]{new ChannelProcessingOptions{Channel=0,StatsEnabled=true}}};
        var data=AnalysisEngine.Run(source,settings,Path.Combine(root,"stats"),token);
        Check(!data.OutputFiles.Any(f=>f.EndsWith("spectrum.csv"))&&data.Series.Count==0,"statistics only");
        settings.ChannelSettings[0].PsdEnabled=true;
        data=AnalysisEngine.Run(source,settings,Path.Combine(root,"analysis"),token);
        var lockin=AnalysisEngine.Run(source,new AnalysisOptions{Kind="lockin",MeasurementChannels=new[]{new MeasurementChannelOptions{Channel=0,Enabled=true}}},Path.Combine(root,"lock"),token);
        var outputs=new Dictionary<string,AnalysisResult>{{"data",data},{"lockin",lockin}};
        string folder=Path.Combine(root,"save");
        ExperimentSave.Save(source,"bin",folder,null,null,outputs,null,token,null);
        Check(Directory.GetDirectories(folder).Length==0&&File.Exists(Path.Combine(folder,"lockin.csv")),"flat save");
        var loaded=SessionIO.Load(folder);
        Check(SessionIO.Read(loaded,token).Sum(b=>(long)b.Count)==source.SampleCount,"reopen BIN");
        try{ExperimentSave.Save(source,"csv",folder,null,null,outputs,null,token,null,p=>false);throw new Exception("overwrite");}catch(OperationCanceledException){}
        Check(!File.Exists(Path.Combine(folder,"waveform.csv")),"decline overwrite");
        ExperimentSave.Save(source,"csv",folder,null,null,outputs,null,token,null,p=>true);
        Check(SessionIO.Read(SessionIO.Load(folder),token).Sum(b=>(long)b.Count)==source.SampleCount,"reopen CSV");
        Console.WriteLine(root);
    }
}
