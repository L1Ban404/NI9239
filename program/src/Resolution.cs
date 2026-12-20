using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Ni9239
{
    // One shared, bounded cache of binary pages. Immutable input files have
    // distinct identities even after a workspace is deleted and recreated.
    internal sealed class DetailFile
    {
        const int PageSize=65536;
        internal const int CacheBytes=96*1024*1024;
        const int Capacity=CacheBytes/PageSize;
        static readonly LinkedList<Page> recent=new LinkedList<Page>();
        readonly Dictionary<long,LinkedListNode<Page>> pages=new Dictionary<long,LinkedListNode<Page>>();
        readonly string path;
        internal DetailFile(string file){path=file;}
        internal static int ResidentBytes {get{lock(recent)return recent.Count*PageSize;}}
        sealed class Page
        {
            internal DetailFile File;
            internal long Number;
            internal byte[] Data;
        }

        byte[] PageAt(long number)
        {
            LinkedListNode<Page> node;
            lock(recent)
            {
                if(pages.TryGetValue(number,out node))
                {
                    recent.Remove(node);recent.AddFirst(node);
                    return node.Value.Data;
                }
            }
            byte[] data;
            using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,4096,FileOptions.RandomAccess))
            {
                f.Position=checked(number*PageSize);
                int size=(int)Math.Min(PageSize,f.Length-f.Position);
                if(size<=0)throw new EndOfStreamException("绘图缓存不完整。");
                data=new byte[size];
                int done=0;
                while(done<size)
                {
                    int n=f.Read(data,done,size-done);
                    if(n==0)throw new EndOfStreamException("绘图缓存读取中断。");
                    done+=n;
                }
            }
            lock(recent)
            {
                if(pages.TryGetValue(number,out node))return node.Value.Data;
                if(recent.Count==Capacity)
                {
                    var old=recent.Last.Value;
                    old.File.pages.Remove(old.Number);recent.RemoveLast();
                }
                pages[number]=recent.AddFirst(new Page{File=this,Number=number,Data=data});
                return data;
            }
        }

        // Per-request cursor avoids locking the page cache for every sample.
        internal struct Reader
        {
            DetailFile file;
            long page;
            byte[] data;
            internal byte[] At(DetailFile source,long position,out int offset)
            {
                long number=position/PageSize;
                if(file!=source || page!=number)
                {
                    data=source.PageAt(number);
                    file=source;page=number;
                }
                offset=(int)(position%PageSize);
                return data;
            }
        }
    }

    // The prepared BIN uses scan-major doubles, with disabled channels omitted.
    // All time traces share these files, including function and filtered traces.
    internal sealed class TraceInput
    {
        readonly DetailFile[] files;
        readonly long[] starts;
        readonly int stride;
        readonly int[] channels;
        internal TraceInput(SessionInfo session)
        {
            channels=SessionIO.EnabledChannelIndices(session.EnabledChannels);
            stride=8*channels.Length;
            files=new DetailFile[session.Segments.Length];starts=new long[files.Length];
            long next=session.FirstSampleIndex;
            for(int i=0;i<files.Length;i++)
            {
                SegmentInfo segment=session.Segments[i];
                if(segment.FirstSampleIndex!=next || segment.Bytes!=64+segment.SampleCount*stride)
                    throw new InvalidDataException("处理后波形的分段信息无效。");
                starts[i]=next;next+=segment.SampleCount;
                files[i]=new DetailFile(SessionIO.SafeDataPath(session,segment.File));
            }
            if(next!=session.FirstSampleIndex+session.SampleCount)throw new InvalidDataException("处理后波形不完整。");
        }
        internal int Slot(int channel){return Array.IndexOf(channels,channel);}
        internal double Read(long index,int slot,ref DetailFile.Reader reader)
        {
            int i=0;
            if(starts.Length>1)
            {
                i=Array.BinarySearch(starts,index);
                if(i<0)i=~i-1;
            }
            int offset;
            long address=64+(index-starts[i])*stride+slot*8;
            var data=reader.At(files[i],address,out offset);
            return BitConverter.ToDouble(data,offset);
        }
    }

    // M4 summaries are composable: keep the first, minimum, maximum and last
    // sample in time order, removing duplicate indices when materializing.
    internal struct Extrema
    {
        internal long First,Low,High,Last;
        internal double A,Min,Max,B;
        internal void Start(long index,double value)
        {
            First=Low=High=Last=index; A=Min=Max=B=value;
        }
        internal void Add(long index,double value)
        {
            if(value<Min){Min=value;Low=index;}
            if(value>Max){Max=value;High=index;}
            Last=index;B=value;
        }
        internal void Merge(Extrema next)
        {
            if(next.Min<Min){Min=next.Min;Low=next.Low;}
            if(next.Max>Max){Max=next.Max;High=next.High;}
            Last=next.Last;B=next.B;
        }
        // First and last indices are implicit in the fixed block size.
        internal void Write(BinaryWriter writer)
        {
            writer.Write(A);writer.Write(B);writer.Write(Min);writer.Write(Max);
            writer.Write(Low);writer.Write(High);
        }
        internal static Extrema Read(DetailFile file,long index,long size,ref DetailFile.Reader reader)
        {
            int offset;
            long addr=index/size*48;
            // A 48-byte record may straddle a page. Fetch each aligned pair separately.
            var data=reader.At(file,addr,out offset);
            var result=new Extrema{First=index,Last=index+size-1,A=BitConverter.ToDouble(data,offset),B=BitConverter.ToDouble(data,offset+8)};
            data=reader.At(file,addr+16,out offset);
            result.Min=BitConverter.ToDouble(data,offset);result.Max=BitConverter.ToDouble(data,offset+8);
            data=reader.At(file,addr+32,out offset);
            result.Low=BitConverter.ToInt64(data,offset);result.High=BitConverter.ToInt64(data,offset+8);
            return result;
        }
        internal void Emit(Action<long,double> emit)
        {
            emit(First,A);
            if(High<Low && High!=First && High!=Last)emit(High,Max);
            if(Low!=First && Low!=Last)emit(Low,Min);
            if(High>Low && High!=First && High!=Last)emit(High,Max);
            if(Last!=First)emit(Last,B);
        }
    }

    // Build the hierarchy in the analysis pass. Only complete aligned blocks
    // are stored; queries use finer levels for partial boundary blocks.
    internal sealed class TraceBuilder : IDisposable
    {
        const int BaseBlock=64,Factor=8;
        sealed class Level
        {
            internal BinaryWriter Writer;
            internal Extrema Group;
            internal int Used;
        }
        readonly List<Level> levels=new List<Level>();
        readonly string prefix;
        readonly BinaryWriter powers;
        readonly TraceSource source;
        Extrema block;
        long count;
        internal TraceBuilder(string directory,TraceInput input,int channel,long first,double rate,double divisor)
        {
            prefix=Path.Combine(directory,(input==null?"psd":"time")+channel+"-");
            source=new TraceSource(input,channel,first,rate,divisor);
            if(input==null)
            {
                powers=Output(prefix+"power.bin");
                source.Powers=new DetailFile(prefix+"power.bin");
            }
        }
        static BinaryWriter Output(string path)
        {
            return new BinaryWriter(new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None,16384));
        }
        internal void AddPower(double frequency,double power)
        {
            if(count==0)source.First=(long)Math.Round(frequency*source.Divisor/source.Rate);
            powers.Write(power);Add(power);
        }
        internal void Add(double y)
        {
            if((count&(BaseBlock-1))==0)block.Start(count,y);else block.Add(count,y);
            if((++count&(BaseBlock-1))!=0)return;
            Extrema value=block;
            long size=BaseBlock;
            for(int i=0;;i++,size*=Factor)
            {
                if(i==levels.Count)
                {
                    string name=prefix+size+".m4";
                    levels.Add(new Level{Writer=Output(name)});
                    source.Levels.Add(new DetailFile(name));
                    source.Sizes.Add(size);
                }
                Level level=levels[i];
                value.Write(level.Writer);
                if(level.Used==0)level.Group=value;else level.Group.Merge(value);
                if(++level.Used<Factor)break;
                level.Used=0;value=level.Group;
            }
        }
        internal TraceSource Finish(){source.Count=count;return source;}
        public void Dispose()
        {
            if(powers!=null)powers.Dispose();
            foreach(var level in levels)level.Writer.Dispose();
        }
    }

    internal sealed class TraceSlice
    {
        internal double[] X,Y;
        internal bool Exact;
    }

    internal sealed class TraceSource
    {
        readonly TraceInput input;
        readonly int slot;
        internal readonly double Rate,Divisor;
        internal long First,Count;
        internal readonly List<DetailFile> Levels=new List<DetailFile>();
        internal readonly List<long> Sizes=new List<long>();
        internal DetailFile Powers;
        internal bool IsTime {get{return input!=null;}}

        internal TraceSource(TraceInput input,int channel,long first,double rate,double divisor)
        {
            this.input=input;slot=input==null?0:input.Slot(channel);
            if(slot<0)throw new InvalidDataException("绘图通道未参与本次采集。");
            First=first;Rate=rate;Divisor=divisor;
        }
        double Read(long index,ref DetailFile.Reader reader)
        {
            if(input!=null)return input.Read(First+index,slot,ref reader);
            int offset;
            var data=reader.At(Powers,index*8,out offset);
            return BitConverter.ToDouble(data,offset);
        }
        double Position(long index,bool log)
        {
            double x=Rate*(First+index)/Divisor;
            return log?Math.Log10(x):x;
        }
        double Index(double x,bool log)
        {
            return (log?Math.Pow(10,x):x)*Divisor/Rate-First;
        }
        double Value(double value,bool linear)
        {
            return input!=null || linear?value:10*Math.Log10(Math.Max(1e-30,value));
        }
        internal bool Nearest(double x,bool log,bool linear,out double actual,out double y,out long index)
        {
            actual=y=0;index=-1;
            long start=log && First==0?1:0;
            if(start>=Count || x<Position(start,log) || x>Position(Count-1,log))return false;
            long i=Math.Max(start,Math.Min(Count-1,(long)Math.Floor(Index(x,log))));
            if(i+1<Count && Position(i+1,log)-x<x-Position(i,log))i++;
            var reader=new DetailFile.Reader();
            actual=Position(i,log);y=Value(Read(i,ref reader),linear);index=First+i;
            return true;
        }
        internal TraceSlice Window(double left,double right,int pixels,bool log,bool linear,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            pixels=Math.Max(1,Math.Min(8192,pixels));
            var xs=new List<double>();var ys=new List<double>();
            Action<long,double> emit=(i,v)=>{xs.Add(Position(i,log));ys.Add(Value(v,linear));};
            long start=log && First==0?1:0;
            double margin=(right-left)*.20;
            double lo=Index(left-margin,log),hi=Index(right+margin,log);
            if(Count<=start || hi<start || lo>Count-1)
                return new TraceSlice{X=new double[0],Y=new double[0],Exact=true};
            double dx=(right-left)/pixels;
            double density=dx*Divisor/Rate;
            double logStep=log?Math.Pow(10,dx)-1:0;
            // Read ahead a fraction of a screen. Keep a real neighbour at both
            // ends for line clipping, even between adjacent sample positions.
            long first=(long)Math.Max(start,Math.Floor(lo)-1);
            long last=(long)Math.Min(Count,Math.Ceiling(hi)+2);
            var readers=new DetailFile.Reader[Levels.Count+1];
            bool exact=true;
            long pos=first;
            while(pos<last)
            {
                token.ThrowIfCancellationRequested();
                double spacing=log?(First+pos)*logStep:density;
                long size=spacing<=2?1:(long)Math.Min(last-pos,Math.Floor(spacing));
                int level=Sizes.Count-1;
                while(level>=0 && Sizes[level]>size)level--;
                long chunk=level<0?1:Sizes[level];
                // Align to the largest usable tier instead of reading the raw
                // edges of every column. Offset errors stay below one pixel.
                long end=pos+size;
                end-=end%chunk;
                Extrema group=new Extrema();
                long begin=pos;
                while(pos<end)
                {
                    int k=level;
                    while(k>=0 && (pos%Sizes[k]!=0 || pos+Sizes[k]>end))k--;
                    if(k<0)
                    {
                        double v=Read(pos,ref readers[0]);
                        if(pos==begin)group.Start(pos,v);else group.Add(pos,v);
                        pos++;
                    }
                    else
                    {
                        var value=Extrema.Read(Levels[k],pos,Sizes[k],ref readers[k+1]);
                        if(pos==begin)group=value;else group.Merge(value);
                        pos+=Sizes[k];
                    }
                }
                if(end-begin>1)exact=false;
                group.Emit(emit);
            }
            return new TraceSlice{X=xs.ToArray(),Y=ys.ToArray(),Exact=exact};
        }
    }
}
