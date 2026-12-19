using System;
using System.Threading;

namespace Ni9239
{
    // Full-record zoom transform. All tiles share the original integer frequency grid.
    internal sealed class BandSpectrum
    {
        internal static long Budget
        {
            get { return (long)(new Microsoft.VisualBasic.Devices.ComputerInfo().AvailablePhysicalMemory / 3); }
        }
        readonly long count, first, last, width;
        readonly double fs;
        internal readonly double Step;
        internal long Bins { get {return Math.Max(0,last-first+1);} }
        internal long Tiles { get {return (Bins+width-1)/width;} }
        internal BandSpectrum(double rate,long length,double low,double high,long budget=0)
        {
            if(!(rate>0 && length>=64 && low>=0 && high>low && high<=double.MaxValue))
                throw new ArgumentException("请检查分析区间与频率上下限。");
            fs=rate; count=length; Step=fs/count;
            first=(long)Math.Ceiling(Math.Min(low,fs)/Step-1e-8);
            last=Math.Min(count/2,(long)Math.Floor(Math.Min(high,fs/2)/Step+1e-8));
            // A tile retains at most ~16 complex samples per output bin, plus FIR tails.
            long capacity=Math.Min(1L<<21,(budget>0?budget:Budget)/4096);
            if(capacity<128)throw new InvalidOperationException("可用内存不足，请释放内存后重试。");
            width=capacity;
        }

        internal void Run(Action<Action<double>> scan,Action<double,double> output,CancellationToken token)
        {
            for(long start=first;start<=last;start+=width)
            {
                token.ThrowIfCancellationRequested();
                var tile=new Tile(fs,count,start,Math.Min(last,start+width-1),token);
                scan(tile.Push);
                tile.Emit(output);
            }
        }

        // Even noncentral half-band taps vanish except at the centre. The transition band is
        // symmetric about Fs/4; the retained offsets lie inside +/-Fs/16 per stage.
        sealed class Decimator
        {
            internal const int Delay=47;
            internal static readonly double[] H=Coefficients();
            readonly double[] ring=new double[128];
            int cursor;
            static double[] Coefficients()
            {
                var h=new double[Delay+1];h[0]=.5;
                double sum=.5;
                for(int j=1;j<=Delay;j+=2)
                {
                    double t=Math.PI*j/Delay;
                    double window=.35875+.48829*Math.Cos(t)+.14128*Math.Cos(2*t)+.01168*Math.Cos(3*t);
                    h[j]=Math.Sin(Math.PI*j/2)/(Math.PI*j)*window;
                    sum+=2*h[j];
                }
                for(int j=0;j<h.Length;j++)h[j]/=sum;
                return h;
            }
            internal bool Push(ref double x)
            {
                int p=cursor;ring[p]=x;cursor=(p+1)&127;
                if((p&1)!=0)return false;
                int middle=p-Delay;
                double y=ring[middle&127]*H[0];
                for(int j=1;j<=Delay;j+=2)y+=H[j]*(ring[(middle-j)&127]+ring[(middle+j)&127]);
                x=y;return true;
            }
        }

        sealed class Tile
        {
            readonly long n, center, start, end, factor;
            readonly double rate, angle, rotR,rotI;
            readonly CancellationToken cancel;
            readonly Decimator[] realFilters,imagFilters;
            readonly double[] re,im;
            long seen;
            int used;
            double cr=1,ci,sum,compensation,baseline,wr=1,wi;
            readonly double windowR,windowI;
            internal Tile(double fs,long length,long lo,long hi,CancellationToken token)
            {
                cancel=token;rate=fs;n=length;start=lo;end=hi;center=(lo+hi)/2;
                windowR=Math.Cos(2*Math.PI/n);windowI=Math.Sin(2*Math.PI/n);
                angle=-2*Math.PI*center/n;rotR=Math.Cos(angle);rotI=Math.Sin(angle);
                int depth=0;
                factor=1;
                // Guard against folding at each stage; <= 1/8 of final sample rate.
                while(n/(2*factor)>=Math.Max(256,8*(hi-center))){factor*=2;depth++;}
                realFilters=new Decimator[depth];imagFilters=new Decimator[depth];
                for(int i=0;i<depth;i++){realFilters[i]=new Decimator();imagFilters[i]=new Decimator();}
                int size=checked((int)(n/factor+98));
                re=new double[size];im=new double[size];
            }
            void Filter(double x,double y,int stage=0)
            {
                for(int j=stage;j<realFilters.Length;j++)
                {
                    bool ready=realFilters[j].Push(ref x);
                    imagFilters[j].Push(ref y);
                    if(!ready)return;
                }
                re[used]=x;im[used++]=y;
            }
            internal void Push(double value)
            {
                if((seen&16383)==0)
                {
                    cancel.ThrowIfCancellationRequested();
                    double phase=angle*seen;
                    cr=Math.Cos(phase);ci=Math.Sin(phase);
                    double w=2*Math.PI*seen/n;wr=Math.Cos(w);wi=Math.Sin(w);
                }
                if(seen==0)baseline=value;
                value-=baseline;
                double corrected=value-compensation,next=sum+corrected;
                compensation=(next-sum)-corrected;sum=next;
                double windowed=value*(.5-.5*wr);
                double nextR=wr*windowR-wi*windowI;wi=wr*windowI+wi*windowR;wr=nextR;
                Filter(windowed*cr,windowed*ci);
                double t=cr*rotR-ci*rotI;ci=cr*rotI+ci*rotR;cr=t;
                seen++;
            }
            internal void Emit(Action<double,double> output)
            {
                if(seen!=n)throw new InvalidOperationException("频谱输入样本数与选段不一致。");
                for(int stage=0;stage<realFilters.Length;stage++)
                    for(int j=0;j<2*Decimator.Delay;j++)Filter(0,0,stage);
                int bins=(int)(end-start+1);
                double omega=2*Math.PI*factor/n;
                Transform(used,bins,omega,start-center);
                for(int i=0;i<bins;i++)
                {
                    if((i&4095)==0)cancel.ThrowIfCancellationRequested();
                    long k=start+i;
                    double theta=2*Math.PI*(k-center)/n;
                    // Remove the known linear-phase FIR delay and passband gain.
                    double phase=theta*Decimator.Delay*(factor-1),scale=factor/Gain(theta);
                    double x=(re[i]*Math.Cos(phase)-im[i]*Math.Sin(phase))*scale;
                    double y=(im[i]*Math.Cos(phase)+re[i]*Math.Sin(phase))*scale;
                    // DFT of the periodic Hann is nonzero only at 0 and +/-1.
                    if(k==0)x-=sum*.5;
                    if(k==1)x+=sum*.25;
                    double power=(x*x+y*y)*(k==0 || k*2==n?1:2)/(rate*.375*n);
                    output(rate*k/n,power);
                }
            }
            double Gain(double theta)
            {
                double gain=1;
                double[] h=Decimator.H;
                for(long divisor=factor/2;divisor>0;divisor/=2)
                {
                    double w=theta*divisor;
                    if(Math.Abs(w)<1e-7)break;
                    double x=Math.Cos(w),p=1,q=x,g=h[0];
                    for(int j=1;j<=Decimator.Delay;j++){g+=2*h[j]*q;double next=2*x*q-p;p=q;q=next;}
                    gain*=g;
                }
                return gain;
            }
            // Chirp-z convolution, with arbitrary stride in radians per decimated sample.
            void Transform(int length,int bins,double step,long offset)
            {
                int m=1;while(m<length+bins-1)m*=2;
                var a=new double[m];var b=new double[m];var c=new double[m];var d=new double[m];
                for(int j=0;j<Math.Max(length,bins);j++)
                {
                    if((j&16383)==0)cancel.ThrowIfCancellationRequested();
                    double phase=.5*step*j*j;
                    double x=Math.Cos(phase),y=Math.Sin(phase);
                    if(j<bins){c[j]=x;d[j]=y;}
                    if(j>=length)continue;
                    if(j!=0){c[m-j]=x;d[m-j]=y;}
                    double shift=phase+step*offset*j;
                    x=Math.Cos(shift);y=Math.Sin(shift);
                    a[j]=re[j]*x+im[j]*y;b[j]=im[j]*x-re[j]*y;
                }
                Welch.Fft(a,b,cancel);Welch.Fft(c,d,cancel);
                for(int j=0;j<m;j++)
                {
                    double t=a[j]*c[j]-b[j]*d[j];
                    b[j]=-a[j]*d[j]-b[j]*c[j];a[j]=t;
                }
                Welch.Fft(a,b,cancel);
                for(int j=0;j<bins;j++)
                {
                    double phase=.5*step*j*j,x=Math.Cos(phase),y=Math.Sin(phase);
                    re[j]=(a[j]*x-b[j]*y)/m;im[j]=(-b[j]*x-a[j]*y)/m;
                }
            }
        }
    }
}
