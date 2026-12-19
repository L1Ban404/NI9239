using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using Ni9239;

class Regression
{
    static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
    static void Main(string[] args){try{Run(args);}catch(Exception e){Console.WriteLine(e.Message+" "+e.StackTrace);Environment.ExitCode=1;}}
    static void Run(string[] args)
    {
        var token=CancellationToken.None;
        var opt=new ChannelProcessingOptions{FrequencyMinimum=0,FrequencyMaximum=100};
        Check(!opt.HasAnalysis && !new MeasurementChannelOptions().Enabled,"default off");
        var psd=new BandSpectrum(50000,50000000,0,100);
        double df=psd.Step;
        Console.WriteLine("df="+df);
        Check(df>=.001 && df<.001001,"1000 s spacing");
        double w=2*Math.PI/50000;
        double[] pattern=Enumerable.Range(0,50000).Select(i=>Math.Sin(13*w*i)+.5*Math.Cos(17*w*i)+Math.Sin(6250*w*i+41*w*i)).ToArray();
        double peak=0,peakHz=0,total=0,alias=0;
        psd.Run(push=>{for(int n=0;n<1000;n++)foreach(double x in pattern)push(x);},
            (f,p)=>{if(p>peak){peak=p;peakHz=f;}total+=p*df;if(f==41)alias=p;},token);
        Check(peakHz==13,"dominant tone");
        Check(Math.Abs(total-.625)<.0005,"integrated power and alias rejection");
        Check(alias<peak*1e-9,"folding band");
        var day=new BandSpectrum(50000,4320000000L,1,100,512L<<20);
        Check(day.Tiles>1 && Math.Abs(day.Step-1.0/86400)<1e-16,"24 h planning beyond Int32");
        Check(new BandSpectrum(50000,4320000000L,999.99,1000.01,512L<<20).Bins==1729,"24 h zoom bins");
        foreach(int len in new[]{1001,4096,32767})
        {
            double[] input=Enumerable.Range(0,len).Select(i=>2.0+Math.Cos(2*Math.PI*319.23*i/len)+.3*Math.Sin(.99*i)+.1*Math.Cos(Math.PI*i)).ToArray();
            double avg=input.Average();
            foreach(int start in new[]{0,300,len/2-10})
            {
                int stop=start==0?Math.Min(len/2,270):Math.Min(len/2,start+40);
                var zoom=new BandSpectrum(len,len,start,stop,128*4096);
                int index=start;
                zoom.Run(push=>{foreach(double x in input)push(x);},(f,p)=>{
                    if(f!=index++)throw new Exception("missing bin "+f);
                    double a=0,b=0;
                    for(int i=0;i<len;i++){
                        double v=(input[i]-avg)*(.5-.5*Math.Cos(2*Math.PI*i/len)),phase=2*Math.PI*i*f/len;
                        a+=v*Math.Cos(phase);b-=v*Math.Sin(phase);
                    }
                    double expected=(a*a+b*b)*(f==0||f*2==len?1:2)/(.375*len*len);
                    if(Math.Abs(p-expected)>1e-7)throw new Exception("zoom "+len+" "+f+" "+p+" expected "+expected);
                },token);
                if(index!=stop+1)throw new Exception("missing tail");
            }
        }
        Check(true,"zoom vs direct DFT incl. DC, Nyquist, tile seams and odd sizes");
        // Two close tones on a high carrier, 10 million samples, 41 output bins.
        var narrow=new BandSpectrum(10000,10000000,3999.98,4000.02,512*1024);
        int hits=0;
        double[] carrier=Enumerable.Range(0,10000).Select(i=>Math.Cos(.8*Math.PI*i)).ToArray();
        narrow.Run(push=>{
            for(int i=0;i<10000000;i++)push(carrier[i%10000]+.5*Math.Sin(2*Math.PI*4000.005*i/10000));
        },(f,p)=>{
            if(f==4000 || f==4000.005){
                double reference=f==4000?1000.0/3:1000.0/12;
                if(Math.Abs(p/reference-1)>1e-5)throw new Exception("carrier PSD "+p);
                hits++;
            }
        },token);
        Check(hits==2 && narrow.Bins==41,"4000 Hz doublet, 0.005 Hz separation, 0.001 Hz grid");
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
