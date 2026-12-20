using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Ni9239
{
    // Disabled children do not receive MouseHover. Hit-test from the active form
    // so they and the editable portion of a NumericUpDown share the same rules.
    internal sealed class HoverHelp : Control
    {
        readonly Timer timer=new Timer{Interval=32};
        readonly Stopwatch clock=Stopwatch.StartNew();
        readonly Dictionary<Control,Func<string>> hints=new Dictionary<Control,Func<string>>();
        readonly Dictionary<DataGridView,Func<int,int,string>> grids=new Dictionary<DataGridView,Func<int,int,string>>();
        readonly List<ContextMenuStrip> menus=new List<ContextMenuStrip>();
        readonly Dictionary<ToolStripItem,Func<string>> menuHints=new Dictionary<ToolStripItem,Func<string>>();
        internal Func<Control,string> DisabledReason;
        internal int StatusLeft=10;
        string status="";
        internal void SetStatus(string value){if(status!=value){status=value;Invalidate();}}
        internal void BindMenu(ContextMenuStrip menu,ToolStripItem item,Func<string> hint)
        {
            if(!menus.Contains(menu))menus.Add(menu);
            menuHints[item]=hint;
        }
        ComboBox openList;
        object target;
        int row,column;
        long entered;

        internal HoverHelp()
        {
            Dock=DockStyle.Bottom;
            TabStop=false;
            AccessibleName="悬停帮助";
            AccessibleRole=AccessibleRole.StatusBar;
            BackColor=Color.FromArgb(239,246,255);
            ForeColor=Color.FromArgb(30,64,120);
            DoubleBuffered=true;
            SetStyle(ControlStyles.Selectable,false);
            timer.Tick+=delegate{UpdateAt(MousePosition,clock.ElapsedMilliseconds);};
        }

        internal void Attach(Form form)
        {
            form.Controls.Add(this);
            Height=Font.Height+10;
            form.Activated+=delegate{timer.Start();};
            form.Deactivate+=delegate{timer.Stop();ClearHint();};
        }

        protected override void Dispose(bool disposing)
        {
            if(disposing)timer.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            Height=Font.Height+10;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var bounds=new Rectangle(StatusLeft,0,Math.Max(0,Width-StatusLeft-10),Height);
            TextRenderer.DrawText(e.Graphics,Text.Length>0?Text:status,Font,bounds,Text.Length>0?ForeColor:Color.FromArgb(71,85,105),
                TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
        }

        internal void Bind(Control control,string text){Bind(control,()=>text);}
        internal void Bind(Control control,Func<string> hint)
        {
            var combo=control as ComboBox;
            if(combo!=null && !hints.ContainsKey(combo))
            {
                combo.DropDown+=delegate{openList=combo;};
                combo.DropDownClosed+=delegate{openList=null;};
            }
            hints[control]=hint;
        }
        internal void BindLabel(Control label,Control field){Bind(label,()=>Describe(field));}
        internal void BindGrid(DataGridView grid,Func<int,int,string> hint)
        {
            grid.ShowCellToolTips=false;
            grids.Add(grid,hint);
        }
        internal void BindPlot(SignalPlot plot)
        {
            menus.Add(plot.NavigationMenu);
            Bind(plot,()=> (plot.Thumbnail?"单击切换为主图。":"")+"滚轮缩放，左键框选，右键拖动平移，双击复位。游标读取绘图点，长记录可能为概览。");
        }

        string Describe(Control control)
        {
            if(!control.Enabled && DisabledReason!=null)return DisabledReason(control);
            return hints[control]();
        }

        void ClearHint()
        {
            target=null;
            if(Text.Length>0){Text="";Invalidate();}
        }

        bool Ready(object next,long now,int r=-1,int c=-1)
        {
            if(next!=target || row!=r || column!=c)
            {
                ClearHint();
                target=next;row=r;column=c;entered=now;
            }
            return next!=null && now-entered>=500;
        }

        void ShowHint(string hint)
        {
            string line=(hint??"").Replace("\r"," ").Replace("\n"," ");
            if(line!=Text){Text=line;Invalidate();}
        }

        internal void UpdateAt(Point screen,long now)
        {
            foreach(var menu in menus)
            {
                if(!menu.Visible)continue;
                var item=menu.GetItemAt(menu.PointToClient(screen));
                if(item is ToolStripSeparator){ClearHint();return;}
                if(!Ready(item,now))return;
                Func<string> hint;
                if(menuHints.TryGetValue(item,out hint))
                    ShowHint(item.Enabled?hint():"当前任务运行中，请等待完成后再操作。");
                else ShowHint(item==menu.Items[0]?
                    (item.Enabled?"返回上一次缩放或平移前的范围。":"暂无上一视图。缩放或平移后可返回。"):"恢复完整的横轴和纵轴范围。");
                return;
            }
            // The native drop-down list can cover unrelated controls on the form.
            if(openList!=null && !openList.ClientRectangle.Contains(openList.PointToClient(screen)))
            {
                ClearHint();
                return;
            }
            Control child=Parent;
            while(child!=null && child.Visible)
            {
                Point local=child.PointToClient(screen);
                if(!child.ClientRectangle.Contains(local))break;
                var grid=child as DataGridView;
                if(grid!=null && grids.ContainsKey(grid))
                {
                    var hit=grid.HitTest(local.X,local.Y);
                    if(hit.Type!=DataGridViewHitTestType.Cell && hit.Type!=DataGridViewHitTestType.ColumnHeader)break;
                    if(Ready(grid,now,hit.RowIndex,hit.ColumnIndex))ShowHint(grids[grid](row,column));
                    return;
                }
                if(hints.ContainsKey(child))
                {
                    if(Ready(child,now))ShowHint(Describe(child));
                    return;
                }
                if(child is Splitter)
                {
                    if(Ready(child,now))ShowHint("上下拖动，调整相邻图表的高度。");
                    return;
                }
                child=child.GetChildAtPoint(local,GetChildAtPointSkip.Invisible);
            }
            ClearHint();
        }
    }

    public sealed partial class MainWindow
    {
        readonly HoverHelp help=new HoverHelp();

        string DisabledHelp(Control control)
        {
            if(control==stop)return "当前没有运行中的任务。开始采样或分析后可停止。";
            if(control==save && activeMode==2)return "持续采样无法保存。请切换到单次采样后重新采集。";
            if(lastSession!=null && lastSession.ProcessingApplied &&
                (control==coupling || control==filter || control==cutoff || control==highCutoff || control==notchQ ||
                 control==addFunction || control==editFunction || control==virtualSelector || control==virtualActive))
                return "这份记录已处理，函数和预处理已固定。打开原始记录后可修改。";
            if(busy && !continuous && !analyzing)return "任务运行中。请等待完成或停止当前任务后再操作。";
            if(measurementControls.Contains(control) && !lockVisible.Checked)return "请先在精密单频测量中启用当前通道。";
            if(control==referenceChannel && referenceChannel.Items.Count==0)return "没有其他参考通道。请先开启另一条同频输入通道。";
            if(continuous)return "持续采样中。停止当前任务后可操作。";
            if(analyzing)return "正在自动分析。分析结束后可操作。";
            return "请等待当前任务结束。";
        }

        string SaveHelp()
        {
            if(saveAfterAnalysis)return "已安排保存，分析完成后将选择保存位置。";
            if(analyzing || analysisPending)return "点击后，程序会等分析完成再保存。";
            if(automaticError.Length>0)return "请修正处理参数后再保存。"+automaticError;
            if(lastSession==null)return "尚无采样记录，仅保存当前配置。";
            return "保存处理后的波形（"+format.Text+"）、分析结果和配置。";
        }

        void ConfigureHelp(Button open)
        {
            help.DisabledReason=DisabledHelp;
            help.Bind(devices,()=>devices.SelectedIndex<0?"连接 NI 9239 并安装 NI-DAQmx 后，点击“刷新”。":"选择本次采样使用的 NI 9239。当前设备 "+devices.Text);
            help.Bind(mode,()=> (activeMode==2?"持续采样按窗口循环，无法保存。":"单次采样结束后可保存。")+"切换模式会清除当前临时记录。");
            help.Bind(rate,"每个通道每秒采集的点数，实际采样率由设备确定。");
            help.Bind(seconds,()=>activeMode==2?"设置每轮采样窗口的时长，单位为秒。":"设置单次采样的总时长，单位为秒。");
            help.Bind(format,()=>format.SelectedIndex==0?"波形保存为 CSV，可用表格软件打开。":"波形保存为二进制文件，适合大数据量。");
            foreach(CheckBox check in acquisitionChecks)
            {
                var box=check;
                help.Bind(box,()=>box.Checked && acquisitionChecks.Count(b=>b.Checked)==1?
                    "至少保留一个采集通道。请先开启其他通道。":
                    (box.Checked?"关闭 ":"开启 ")+box.Text+" 采集。更改通道会清除当前临时记录。");
            }
            help.Bind(start,()=>devices.SelectedItem==null?"请先连接 NI 9239，安装 NI-DAQmx 并刷新设备。":
                (activeMode==2?"开始循环采样，直到手动停止。":"按设定时长采集一次。")+"新采样会清除当前临时记录。");
            help.Bind(stop,()=>analyzing?"取消当前自动分析。":continuous?"停止循环采样。":"请求停止当前任务。");
            help.Bind(save,SaveHelp);
            help.Bind(open,"打开已保存的记录，替换当前临时记录。");
            help.Bind(addFunction,()=>virtualDefinitions.Count>=VirtualChannelProgram.MaximumFunctions?
                "函数通道已达上限，请编辑现有函数。":"用采集通道或已开启的函数创建计算通道。");
            help.Bind(editFunction,()=>"编辑 "+virtualSelector.Text+" 的表达式和启用状态。");
            help.Bind(virtualSelector,"选择要编辑或启用的函数通道。");
            help.Bind(virtualActive,()=>(virtualActive.Checked?"关闭 ":"开启 ")+virtualSelector.Text+" 并更新分析。");

            help.Bind(channel,"选择要设置的通道。时域、统计、预处理和频谱按通道分别设置。");
            help.Bind(visible,()=>(visible.Checked?"隐藏 ":"显示 ")+ChannelName(editorChannel)+" 的时域波形。");
            help.Bind(stats,()=>(stats.Checked?"关闭 ":"开启 ")+ChannelName(editorChannel)+" 的统计。无可靠周期时按所选区间计算。");
            help.Bind(channelAlias,"设置图例、表格和导出数据中的通道名称。");
            help.Bind(coupling,()=>coupling.SelectedIndex==1?"交流耦合先减去整窗均值，再滤波。测量和保存均使用处理后的信号。":"直流耦合保留偏置。要测原始直流均值，请同时关闭滤波。");
            help.Bind(filter,()=>new[]{"保留耦合后的信号，不做滤波。","衰减截止频率以上的信号。","衰减截止频率以下的信号。","保留上下限之间的频带。","抑制中心频率附近的窄带干扰。"}[Math.Max(0,filter.SelectedIndex)]);
            help.Bind(cutoff,()=>filter.SelectedIndex==4?"设置要抑制的干扰中心频率。":filter.SelectedIndex==3?"设置带通下限，应小于上限。":"设置高通或低通滤波的截止频率。");
            help.Bind(highCutoff,"设置带通上限，应高于下限且低于采样率的一半。");
            help.Bind(notchQ,"品质因数 Q 越大，抑制的频带越窄。");
            help.Bind(psd,()=>(psd.Checked?"关闭 ":"开启 ")+ChannelName(editorChannel)+" 的功率谱密度计算。在通道与输入中切换通道。");
            help.Bind(logX,()=>logX.Checked?"切换到线性频率轴。":"改用对数频率轴，隐藏零频点。");
            help.Bind(linearY,()=>linearY.Checked?"用分贝显示功率谱密度。":"按线性刻度显示功率谱密度。");
            help.Bind(method,()=>method.SelectedIndex==1?"Welch 按目标频率间隔分段平均，减小谱线波动。":method.SelectedIndex==2?"按原采样率和指定 FFT 点数计算分段频谱。":"使用整个分析区间，获得更细的频率间隔。");
            help.Bind(overlap,"相邻两段重复使用的样本比例。重叠率越高，计算量越大。");
            help.Bind(fftSize,"每段 FFT 的点数。点数越多，频率间隔越小。");
            help.Bind(resolution,"Welch 频谱的目标频率间隔。间隔越小，所需记录越长。");
            help.Bind(frequencyMin,"分析和导出频带的起点，须小于上限。");
            help.Bind(frequencyMax,"分析和导出频带的终点，须大于下限。");
            help.Bind(dataStatus,()=>dataStatus.Text);
            help.Bind(lockChannel,"选择要单独设置的测量通道，可同时启用多个通道。");
            help.Bind(lockVisible,()=>(lockVisible.Checked?"关闭 ":"开启 ")+ChannelName(lockEditor)+" 的精密单频测量。");
            help.Bind(referenceMode,()=>new[]{"在目标频率附近搜索候选信号。","只测指定频率，不跟踪频偏。","用另一通道的同频信号跟踪相位。","分段计算功率再平均，适合相位不稳定的信号。"}[Math.Max(0,referenceMode.SelectedIndex)]);
            help.Bind(referenceChannel,"选择另一路清晰、同频的正弦信号作为相位参考。");
            help.Bind(frequency,()=>searchRange.Visible?"设置搜索中心频率。搜索范围为目标频率加减搜索半宽。":"设置待测信号的目标频率，单位为 Hz。");
            help.Bind(searchRange,()=>"当前搜索半宽 "+searchRange.Text+"，以目标频率为中心向两侧搜索。");
            help.Bind(lockQuantity,()=>new[]{"查看累计测量的幅值是否趋于稳定。","比较各段的信号幅值。","查看频率随时间的变化。","查看相位随时间的变化。"}[Math.Max(0,lockQuantity.SelectedIndex)]);
            help.BindPlot(timePlot);help.BindPlot(frequencyPlot);help.BindPlot(lockPlot);
            help.BindGrid(statistics,StatisticsHelp);
            help.BindGrid(toneTable,ToneHelp);
        }

        static string FullValue(object value)
        {
            if(value is double)return ((double)value).ToString("R",Inv);
            if(value is float)return ((float)value).ToString("R",Inv);
            return Convert.ToString(value,Inv);
        }

        string StatisticsHelp(int r,int c)
        {
            var col=statistics.Columns[c];
            string description=Convert.ToString(col.Tag);
            if(r<0)return col.HeaderText+" · "+description;
            var cells=statistics.Rows[r].Cells;
            string label=ChannelName(r)+" · "+(c==2?"频率":col.HeaderText);
            if(c==0)return cells[0].Value+" · "+(cells[0].Tag??description);
            if(c==11 && cells[c].Tag!=null)return "区间 · "+cells[c].Tag+" 采用所选区间，均值可能随相位变化。";
            if(c==11 && Convert.ToString(cells[c].Value)=="整周期")return "整周期 · 本次统计使用 "+cells[1].Value+" 个完整周期。";
            if(c==3 && Convert.ToString(cells[11].Value)=="区间")description="所选区间的平均值，可能受采样相位和漂移影响。";
            string value=FullValue(cells[c].Value);
            string reason=cells[c].Tag as string;
            if(value=="—" || value=="" || (c==1 && reason==null))
            {
                if(String.IsNullOrEmpty(reason) || reason=="—")
                    reason=automaticError.Length>0?automaticError:analyzing||analysisPending?"正在更新分析结果。":
                        dataStatus.Text.StartsWith("当前窗口分析失败")?dataStatus.Text:"尚无结果，请采样或打开记录。";
                return label+" · "+reason;
            }
            string suffix=c==2?" Hz":c>=3 && c<=9?" "+cells[10].Value:"";
            if(c==2 && !String.IsNullOrWhiteSpace(reason) && reason!="—")description=reason;
            if(c==1 && value=="0" && !String.IsNullOrWhiteSpace(reason))description=reason;
            return label+" "+value+suffix+" · "+description;
        }

        static readonly Dictionary<string,string> toneHints=new Dictionary<string,string>
        {
            {"测量状态","采样或打开记录后，自动计算已启用通道。"},
            {"有效值 RMS","目标频率分量的均方根。"},
            {"拟合频率","从记录中估计的信号频率。"},
            {"候选频率","搜索得到的频率，尚未确认检出。"},
            {"目标频率","设置的测量频率。"},
            {"相位","相对于测量参考的相位角。"},
            {"测量模式","当前结果使用的单频测量方法。"},
            {"峰值","单频正弦分量的峰值。"},
            {"相对不确定度","标准不确定度占有效值的百分比。"},
            {"噪声模型误差","按噪声模型估计的有效值误差。"},
            {"噪声","估计的噪声有效值。"},
            {"频偏","估计频率减去目标频率。"},
            {"相对频偏","频偏与目标频率之比，以百万分比表示。"},
            {"交叉验证","比较不同数据段的测量结果。"},
            {"分段时长","功率平均时每段信号的长度。"},
            {"两段相位差","两段信号之间的相位差。"},
            {"相位相干性","衡量各段相位的一致程度。"},
            {"局部噪声底","目标频率附近的噪声功率谱密度。"},
            {"原始功率","扣除噪声前的功率。"},
            {"净功率","扣除噪声后的信号功率。"},
            {"有效积分","实际参与测量的信号时长。"},
            {"有效段数","参与测量的有效数据段数量。"},
            {"稳定性","反映各段测量的一致程度。"}
        };

        string ToneHelp(int r,int c)
        {
            var item=toneTable.Rows[r];
            string name=Convert.ToString(item.Cells[0].Value);
            string value=item.Cells[1].Tag as string ?? Convert.ToString(item.Cells[1].Value);
            string hint=item.Tag as string;
            if(hint==null)toneHints.TryGetValue(name,out hint);
            if(name=="测量状态" && value!="等待测量")hint=null;
            if(value=="—" && item.Tag==null)hint="当前记录没有可用估计，请检查测量状态和有效段数。";
            return name+" "+value+(String.IsNullOrEmpty(hint)?"":" · "+hint);
        }
    }
}
