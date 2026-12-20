using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace Ni9239
{
    internal static class CalibrationStore
    {
        static readonly string FileName=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NI9239","calibration.json");
        internal static CalibrationProfile Load(){return Load(FileName);}
        internal static CalibrationProfile Load(string path)
        {
            if(!File.Exists(path))return null;
            var value=new JavaScriptSerializer().Deserialize<CalibrationProfile>(File.ReadAllText(path));
            if(value!=null)value.Validate();
            return value;
        }
        internal static void Save(CalibrationProfile value){Save(FileName,value);}
        internal static void Save(string path,CalibrationProfile value)
        {
            if(value!=null)value.Validate();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,new JavaScriptSerializer().Serialize(value));
                if(File.Exists(path))File.Replace(temp,path,null);
                else File.Move(temp,path);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }

    // The verification window is never used to estimate the correction it tests.
    internal sealed class CalibrationRun
    {
        readonly List<SineReference> stable=new List<SineReference>();
        SineReference candidate;
        double gainLimit,clockLimit;
        internal double GainError,ClockError;
        internal int Count {get{return stable.Count;}}
        internal bool Verifying {get{return candidate!=null;}}

        internal SineReference Accept(SineReference fit,double sampleRate)
        {
            if(candidate!=null)
            {
                GainError=fit.MeasuredPeakV*candidate.Gain/fit.KnownPeakV-1;
                ClockError=fit.MeasuredHz*candidate.RateFactor/fit.KnownHz-1;
                var verified=candidate;
                stable.Clear();candidate=null;
                return Math.Abs(GainError)<=gainLimit && Math.Abs(ClockError)<=clockLimit ? verified : null;
            }
            stable.Add(fit);
            if(stable.Count<3)return null;
            // Estimate scatter from relative residual power. Cap the tolerances
            // even when a noisy input would predict a much larger uncertainty.
            double scatter=Math.Sqrt(stable.Max(x=>(1-x.FitFraction)/x.Samples));
            double cycles=fit.Samples*fit.KnownHz/sampleRate;
            gainLimit=Math.Min(.001,Math.Max(.0001,6*scatter));
            clockLimit=Math.Min(.0001,Math.Max(.000002,6*scatter/cycles));
            if(stable.Max(x=>x.Gain)/stable.Min(x=>x.Gain)-1>gainLimit ||
               stable.Max(x=>x.RateFactor)/stable.Min(x=>x.RateFactor)-1>clockLimit)
            {
                stable.RemoveAt(0);
                return null;
            }
            candidate=new SineReference{
                KnownHz=fit.KnownHz,KnownPeakV=fit.KnownPeakV,
                MeasuredHz=stable.Select(x=>x.MeasuredHz).OrderBy(x=>x).ElementAt(1),
                MeasuredPeakV=stable.Select(x=>x.MeasuredPeakV).OrderBy(x=>x).ElementAt(1),
                FitFraction=stable.Min(x=>x.FitFraction),Samples=stable.Sum(x=>x.Samples)
            };
            return null;
        }

        internal static CaptureOptions Plan(string device,int channel,double hz,double peak)
        {
            if(String.IsNullOrWhiteSpace(device) || channel<0 || channel>3)
                throw new ArgumentException("请选择采集卡和物理通道。");
            if(!(hz>0 && hz<22500 && peak>0 && peak<=10))
                throw new ArgumentException("频率应大于 0 且低于 22500 Hz，峰值应大于 0 且不超过 10 V。");
            double seconds=Math.Max(.5,8/hz);
            double rate=50000.0/Math.Min(31,Math.Max(1,Math.Ceiling(seconds*50000/490000)));
            if(seconds*rate>500000)throw new ArgumentException("频率过低，8 个周期超过单批 50 万点的上限。");
            var mask=new bool[4];mask[channel]=true;
            return new CaptureOptions{Device=device,Rate=rate,Seconds=seconds,Format="bin",EnabledChannels=mask};
        }

        internal SineReference Run(CaptureOptions plan,int channel,double hz,double peak,
            CancellationToken cancel,Func<CaptureOptions,CancellationToken,SessionInfo> acquire,
            Action<int,string,double[]> update)
        {
            string serial=null;
            double rate=0;
            const int maxBatches=12;
            // For short records allow progressively longer windows after unstable estimates.
            double longest=Math.Max(plan.Seconds,Math.Min(2,plan.Seconds*4));
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using(var workspace=new ExperimentWorkspace())
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(maxBatches*(longest+5)+10));
                var token=timeout.Token;
                try
                {
                    for(int batch=1;batch<=maxBatches;batch++)
                    {
                        token.ThrowIfCancellationRequested();
                        string stage=Verifying?"独立验证":"采集中";
                        update(batch,String.Format("{0}  ·  第 {1} 批  ·  每批 {2:G4} s",stage,batch,plan.Seconds),null);
                        plan.OutputDirectory=workspace.CreateOutputRoot("sine");
                        var raw=acquire(plan,token);
                        token.ThrowIfCancellationRequested();
                        if(raw==null || raw.State!="completed" || raw.ProcessingApplied || raw.SampleCount>500000 ||
                           raw.SampleCount<Math.Floor(raw.Rate*plan.Seconds) || raw.Device!=plan.Device ||
                           (batch>1 && (serial!=raw.Serial || rate!=raw.Rate)))
                            throw new InvalidDataException("采样不完整，或采集卡、采样率发生变化。请重新校准。");
                        rate=raw.Rate;serial=raw.Serial;
                        var losses=new List<double>();
                        var fit=AnalysisEngine.CalibrateSine(raw,channel,0,0,hz,peak,rate,token,losses.Add);
                        workspace.DeleteOutputRoot(plan.OutputDirectory);
                        bool verifying=Verifying;
                        var result=Accept(fit,rate);
                        string state=result!=null?"验证通过":verifying?"验证超限，重新估计":Verifying?"等待独立验证":"检查稳定性";
                        update(batch,String.Format("{0}  ·  {1:G9} Hz  ·  {2:G7} V  ·  损失 {3:G3}",state,fit.MeasuredHz,fit.MeasuredPeakV,1-fit.FitFraction),losses.ToArray());
                        token.ThrowIfCancellationRequested();
                        if(result!=null)return result;
                        if((batch==4 || batch==8) && !Verifying && plan.Seconds<longest)
                        {
                            stable.Clear();
                            plan.Seconds=Math.Min(longest,2*plan.Seconds);
                        }
                    }
                }
                catch(OperationCanceledException)
                {
                    if(cancel.IsCancellationRequested)throw;
                    throw new TimeoutException("校准超时，请检查采集卡及标准源。");
                }
            }
            throw new InvalidOperationException("12 批采样后仍未收敛。请检查标准源稳定性和输入噪声。");
        }
    }
}
