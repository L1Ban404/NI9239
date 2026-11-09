using System;
using System.IO;
using System.Drawing;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Forms;

namespace Ni9239
{
    public sealed partial class MainWindow
    {
        readonly CouplingHistory couplingHistory = new CouplingHistory();
        readonly CouplingPlot couplingPlot = new CouplingPlot();
        readonly ComboBox couplingXDimension = Combo(245), couplingYDimension = Combo(245);
        readonly DataGridView couplingDimensions = new DataGridView();
        readonly CheckBox couplingEnabled = new CheckBox { Text="启用记录", Checked=true, AutoSize=true, Margin=new Padding(3,25,14,0) };
        readonly Label couplingStatus = LabelText();
        CouplingOptions couplingOptions = CouplingOptions.Copy(new CouplingOptions()), pendingSingleCoupling;
        Button couplingExport, couplingAdd, couplingAddTime, couplingRemove;
        bool couplingPageReady, couplingGridUpdating, couplingRebuildPending;
        long couplingRevision, couplingPaintedRevision=-1;
        string couplingNotice="每次完整采样记录全部维度；坐标选择只影响绘图。", pendingCouplingKey;

        sealed class CouplingChoice
        {
            public object Value { get; set; }
            public string Text { get; set; }
            public CouplingChoice(object value,string text) { Value=value;Text=text; }
            public override string ToString() { return Text; }
        }
        void BuildCoupling()
        {
            TabPage page=Page("耦合图");FlowLayoutPanel bar=Bar();bar.Controls.Add(couplingEnabled);
            Field(bar,"横轴维度",couplingXDimension,null);Field(bar,"纵轴维度",couplingYDimension,null);
            couplingAdd=Button("添加信号维度",delegate { AddCouplingDimension(false); });
            couplingAddTime=Button("添加时间维度",delegate { AddCouplingDimension(true); });
            couplingRemove=Button("删除选中维度",RemoveCouplingDimension);couplingExport=Button("导出全部维度",ExportCoupling);
            foreach(Button button in new[]{couplingAdd,couplingAddTime,couplingRemove,couplingExport})bar.Controls.Add(button);
            Label hint=LabelText();hint.Text="每轮记录全部维度 · 按 D 编号选择 X / Y · 时间为采样起止中点（本地显示，UTC 导出）· 拖框选点，右键删除整条记录";Hint(bar,hint);
            ConfigureCouplingGrid();
            Panel footer=new Panel{Dock=DockStyle.Bottom,Height=42,BackColor=Color.White,Padding=new Padding(12,6,12,4)};
            couplingStatus.Dock=DockStyle.Fill;couplingStatus.AutoSize=false;footer.Controls.Add(couplingStatus);
            page.Controls.Add(couplingPlot);page.Controls.Add(footer);page.Controls.Add(couplingDimensions);page.Controls.Add(bar);
            couplingXDimension.SelectedIndexChanged+=delegate { CouplingAxesChanged(); };couplingYDimension.SelectedIndexChanged+=delegate { CouplingAxesChanged(); };
            couplingEnabled.CheckedChanged+=delegate { if(suppress||!couplingPageReady)return;couplingOptions.Enabled=couplingEnabled.Checked;if(!couplingOptions.Enabled){pendingCouplingKey=null;pendingSingleCoupling=null;}ApplyCouplingChange("记录开关从下一采样窗口生效；现有记录保留。",false); };
            couplingPlot.DeleteRequested+=delegate(long[] ids) { int removed=couplingHistory.Delete(ids);if(removed==0)return;MarkCouplingChanged("已删除 "+removed+" 条全维记录；其他坐标视图同步删除。");dirty=lastSession!=null||dirty;RenderCoupling(true); };
            couplingPlot.SelectionChanged+=delegate { UpdateCouplingStatus(); };
            tips.SetToolTip(couplingExport,"导出全部未删除记录、全部现用及历史维度、当前配置和当前坐标 PNG；持续模式同样可用。");
            tips.SetToolTip(couplingDimensions,"直接编辑通道和测量量；改定义只影响后续窗口，历史数据仍按原定义导出。时间维度无需选择通道。");
            couplingPageReady=true;RefreshCouplingChannels();
        }
        void ConfigureCouplingGrid()
        {
            var grid=couplingDimensions;grid.Dock=DockStyle.Top;grid.Height=92;grid.AllowUserToAddRows=false;grid.AllowUserToDeleteRows=false;grid.AllowUserToResizeRows=false;grid.RowHeadersVisible=false;grid.MultiSelect=false;grid.SelectionMode=DataGridViewSelectionMode.FullRowSelect;grid.EditMode=DataGridViewEditMode.EditOnEnter;grid.BackgroundColor=Color.White;grid.BorderStyle=BorderStyle.None;grid.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
            grid.EnableHeadersVisualStyles=false;grid.ColumnHeadersHeight=29;grid.ColumnHeadersDefaultCellStyle.BackColor=Color.FromArgb(248,250,252);grid.ColumnHeadersDefaultCellStyle.ForeColor=Color.FromArgb(100,116,139);grid.DefaultCellStyle.ForeColor=Color.FromArgb(51,65,85);grid.DefaultCellStyle.SelectionBackColor=Color.FromArgb(235,242,255);grid.DefaultCellStyle.SelectionForeColor=Color.FromArgb(30,64,175);grid.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;grid.GridColor=Color.FromArgb(237,241,246);grid.RowTemplate.Height=29;grid.DefaultCellStyle.Padding=new Padding(5,0,0,0);
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="id",HeaderText="维度",ReadOnly=true,FillWeight=50,MinimumWidth=55});
            grid.Columns.Add(new DataGridViewComboBoxColumn{Name="channel",HeaderText="通道",FillWeight=100,MinimumWidth=115,FlatStyle=FlatStyle.Flat});
            grid.Columns.Add(new DataGridViewComboBoxColumn{Name="metric",HeaderText="测量量",FillWeight=165,MinimumWidth=195,FlatStyle=FlatStyle.Flat});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="unit",HeaderText="单位",ReadOnly=true,FillWeight=70,MinimumWidth=65});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="latest",HeaderText="最近一次结果",ReadOnly=true,FillWeight=175,MinimumWidth=180});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="state",HeaderText="状态",ReadOnly=true,FillWeight=190,MinimumWidth=140});
            grid.CurrentCellDirtyStateChanged+=delegate { if(!couplingGridUpdating&&grid.IsCurrentCellDirty)grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            grid.CellValueChanged+=delegate(object sender,DataGridViewCellEventArgs e) { if(!couplingPageReady||couplingGridUpdating||e.RowIndex<0||e.ColumnIndex<1||e.ColumnIndex>2)return;CommitCouplingRow(grid.Rows[e.RowIndex]); };
            grid.SelectionChanged+=delegate { if(couplingPageReady)UpdateCouplingUi(); };
        }
        bool CouplingChannelAvailable(int c) { return c>=0&&c<captureMask.Length&&captureMask[c]; }
        bool CouplingLockAvailable(int c) { return CouplingChannelAvailable(c)&&c<lockSettings.Length&&lockSettings[c].Enabled; }
        static DataGridViewComboBoxCell CouplingCell(List<CouplingChoice> choices,object value)
        {
            var cell=new DataGridViewComboBoxCell{DisplayMember="Text",ValueMember="Value",FlatStyle=FlatStyle.Flat};cell.DataSource=choices;cell.Value=value;return cell;
        }
        void RebuildCouplingGrid()
        {
            int selected=couplingDimensions.CurrentRow==null?-1:Convert.ToInt32(couplingDimensions.CurrentRow.Tag,Inv);couplingGridUpdating=true;
            try
            {
                couplingDimensions.Rows.Clear();
                foreach(CouplingDimension dimension in couplingOptions.Dimensions)
                {
                    bool time=CouplingMetrics.IsTime(dimension.Metric);int index=couplingDimensions.Rows.Add();var row=couplingDimensions.Rows[index];row.Tag=dimension.Id;row.Cells[0].Value="D"+dimension.Id.ToString(Inv);
                    var channels=new List<CouplingChoice>();if(time)channels.Add(new CouplingChoice(-1,"时间（无通道）"));else { for(int c=0;c<captureMask.Length;c++)if(captureMask[c])channels.Add(new CouplingChoice(c,ChannelLabel(c)));if(!CouplingChannelAvailable(dimension.Channel))channels.Add(new CouplingChoice(dimension.Channel,ChannelName(dimension.Channel)+"（未采集）")); }
                    row.Cells[1]=CouplingCell(channels,dimension.Channel);row.Cells[1].ReadOnly=time;
                    var metrics=new List<CouplingChoice>();foreach(string key in CouplingMetrics.All)if(time?CouplingMetrics.IsTime(key):!CouplingMetrics.IsTime(key)&&(!CouplingMetrics.IsLockIn(key)||CouplingLockAvailable(dimension.Channel)||key==dimension.Metric))metrics.Add(new CouplingChoice(key,CouplingMetrics.Label(key)));
                    row.Cells[2]=CouplingCell(metrics,dimension.Metric);row.Cells[2].ReadOnly=time;row.Cells[3].Value=time?"本地日期时间":ChannelMetadata.UnitText(dimension.Unit);
                    if(dimension.Id==selected)couplingDimensions.CurrentCell=row.Cells[0];
                }
                couplingDimensions.Height=Math.Min(184,Math.Max(62,31+couplingDimensions.Rows.Count*29));
            }
            finally { couplingGridUpdating=false; }
        }
        void QueueCouplingRebuild()
        {
            if(couplingRebuildPending||!IsHandleCreated)return;couplingRebuildPending=true;BeginInvoke((Action)delegate { couplingRebuildPending=false;if(closing)return;RefreshCouplingChannels(); });
        }
        void CommitCouplingRow(DataGridViewRow row)
        {
            int id=Convert.ToInt32(row.Tag,Inv);CouplingDimension dimension=CouplingMetrics.GetDimension(couplingOptions,id);if(dimension==null||CouplingMetrics.IsTime(dimension.Metric))return;
            int c=Convert.ToInt32(row.Cells[1].Value,Inv);string metric=Convert.ToString(row.Cells[2].Value,Inv);if(c==dimension.Channel&&metric==dimension.Metric)return;
            dimension.Channel=c;dimension.Metric=metric;ApplyCouplingChange("维度定义从下一采样窗口生效；旧定义保留在全维导出中。",false);QueueCouplingRebuild();
        }
        void CommitCouplingDimensionEditor() { if(couplingPageReady&&couplingDimensions.IsCurrentCellInEditMode)couplingDimensions.EndEdit(); }
        void RefreshCouplingChannels()
        {
            if(!couplingPageReady)return;couplingOptions=WithCouplingMetadata(couplingOptions);couplingOptions.NextDimensionId=Math.Max(couplingOptions.NextDimensionId,couplingHistory.NextDimensionId);
            bool old=suppress;suppress=true;try
            {
                RebuildCouplingGrid();couplingXDimension.Items.Clear();couplingYDimension.Items.Clear();
                foreach(CouplingDimension d in couplingOptions.Dimensions){var choice=new CouplingChoice(d.Id,CouplingMetrics.DimensionLabel(d));couplingXDimension.Items.Add(choice);couplingYDimension.Items.Add(choice);if(d.Id==couplingOptions.XDimension)couplingXDimension.SelectedItem=choice;if(d.Id==couplingOptions.YDimension)couplingYDimension.SelectedItem=choice;}
                couplingEnabled.Checked=couplingOptions.Enabled;
            }
            finally { suppress=old; }
            couplingHistory.RegisterDimensions(couplingOptions);RenderCoupling(false);UpdateCouplingUi();
        }
        void CouplingAxesChanged()
        {
            if(!couplingPageReady||suppress)return;var x=couplingXDimension.SelectedItem as CouplingChoice;var y=couplingYDimension.SelectedItem as CouplingChoice;if(x==null||y==null)return;
            couplingOptions.XDimension=Convert.ToInt32(x.Value,Inv);couplingOptions.YDimension=Convert.ToInt32(y.Value,Inv);ApplyCouplingChange("已按维度编号切换历史记录投影；缺少对应有效值的记录不绘制。",false);
        }
        void ApplyCouplingChange(string notice,bool rebuild)
        {
            couplingOptions=WithCouplingMetadata(couplingOptions);couplingOptions.NextDimensionId=Math.Max(couplingOptions.NextDimensionId,couplingHistory.NextDimensionId);couplingHistory.RegisterDimensions(couplingOptions);MarkCouplingChanged(notice);dirty=lastSession!=null||dirty;PublishPlan();if(rebuild)RefreshCouplingChannels();else RenderCoupling(false);UpdateCouplingUi();
        }
        void AddCouplingDimension(bool time)
        {
            CommitCouplingDimensionEditor();foreach(CouplingDimension d in couplingOptions.Dimensions)if(time&&CouplingMetrics.IsTime(d.Metric))return;
            int c=FirstEnabled(0);if(!time&&c<0)throw new InvalidOperationException("请先开启一个采集通道。");
            int id=Math.Max(couplingOptions.NextDimensionId,couplingHistory.NextDimensionId);var dimensions=new List<CouplingDimension>(couplingOptions.Dimensions);dimensions.Add(new CouplingDimension{Id=id,Channel=time?-1:c,Metric=time?"time":"rms"});couplingOptions.Dimensions=dimensions.ToArray();couplingOptions.NextDimensionId=checked(id+1);
            ApplyCouplingChange("已添加 D"+id.ToString(Inv)+"；从下一采样窗口记录，已有记录不回填。",true);foreach(DataGridViewRow row in couplingDimensions.Rows)if(Convert.ToInt32(row.Tag,Inv)==id)couplingDimensions.CurrentCell=row.Cells[0];
        }
        void RemoveCouplingDimension()
        {
            CommitCouplingDimensionEditor();if(couplingDimensions.CurrentRow==null)return;int id=Convert.ToInt32(couplingDimensions.CurrentRow.Tag,Inv);var dimensions=new List<CouplingDimension>();foreach(CouplingDimension d in couplingOptions.Dimensions)if(d.Id!=id)dimensions.Add(d);couplingOptions.Dimensions=dimensions.ToArray();ApplyCouplingChange("已移除 D"+id.ToString(Inv)+"；历史数据保留导出，该编号不再分配。",true);
        }
        CouplingOptions WithCouplingMetadata(CouplingOptions source)
        {
            CouplingOptions result=CouplingOptions.Copy(source);if(result==null)return null;foreach(CouplingDimension d in result.Dimensions)if(!CouplingMetrics.IsTime(d.Metric)&&d.Channel>=0&&d.Channel<channelSettings.Length){d.Alias=ChannelMetadata.Name(channelSettings,d.Channel);d.SignalUnit=ChannelMetadata.Unit(channelSettings,d.Channel);}return CouplingOptions.Copy(result);
        }
        CouplingOptions CouplingConfiguration() { return WithCouplingMetadata(couplingOptions); }
        AnalysisOptions CouplingConfigurationFile() { return new AnalysisOptions{Kind="coupling",CouplingGraph=CouplingConfiguration()}; }
        int[] RequiredCouplingChannels()
        {
            var channels=new HashSet<int>();foreach(CouplingOptions raw in new[]{couplingOptions,pendingSingleCoupling})if(raw!=null&&raw.Enabled)foreach(CouplingDimension d in CouplingOptions.Copy(raw).Dimensions)if(!CouplingMetrics.IsTime(d.Metric)&&!CouplingMetrics.IsLockIn(d.Metric)&&CouplingChannelAvailable(d.Channel))channels.Add(d.Channel);
            int[] selected=new int[channels.Count];channels.CopyTo(selected);Array.Sort(selected);return selected;
        }
        string BeginCouplingCapture(bool repeated) { string run=Guid.NewGuid().ToString("N");pendingCouplingKey=repeated?null:run;pendingSingleCoupling=repeated?null:CouplingConfiguration();return run; }
        void MarkCouplingChanged(string notice) { lock(sync){couplingRevision++;if(!String.IsNullOrEmpty(notice))couplingNotice=notice;} }
        void AppendCouplingFrame(ContinuousFrame frame,string run)
        {
            AnalysisResult data,lockin;frame.Results.TryGetValue("data",out data);frame.Results.TryGetValue("lockin",out lockin);CouplingPoint point;string reason;bool added=couplingHistory.TryAdd(run+":"+frame.Cycle.ToString(Inv),frame.Session,data,lockin,frame.CouplingGraph,frame.Cycle,out point,out reason);
            MarkCouplingChanged(added?"第 "+frame.Cycle.ToString("N0")+" 轮已记录 #"+point.Id.ToString(Inv)+(String.IsNullOrEmpty(reason)?"":" · "+reason):"本轮未记录："+reason);
        }
        void CommitSingleCoupling(SessionInfo processed,AnalysisResult data,AnalysisResult lockin)
        {
            if(String.IsNullOrEmpty(pendingCouplingKey))return;string key=pendingCouplingKey;CouplingOptions options=pendingSingleCoupling;pendingCouplingKey=null;pendingSingleCoupling=null;
            if(currentShort==null||currentShort.State!="completed"){MarkCouplingChanged("采样未完整完成，不产生记录。");return;}
            CouplingPoint point;string reason;bool added=couplingHistory.TryAdd(key,processed,data,lockin,options,out point,out reason);MarkCouplingChanged(added?"单次采样已记录 #"+point.Id.ToString(Inv)+(String.IsNullOrEmpty(reason)?"":" · "+reason):"本次未记录："+reason);RenderCoupling(true);
        }
        void UpdateCouplingUi()
        {
            if(!couplingPageReady)return;bool editable=!closing&&(!busy||continuous);foreach(Control control in new Control[]{couplingEnabled,couplingXDimension,couplingYDimension,couplingDimensions,couplingAdd,couplingRemove})control.Enabled=editable;
            bool time=false;foreach(CouplingDimension d in couplingOptions.Dimensions)time|=CouplingMetrics.IsTime(d.Metric);couplingAddTime.Enabled=editable&&!time;couplingRemove.Enabled=editable&&couplingDimensions.CurrentRow!=null;couplingExport.Enabled=!closing&&couplingHistory.Count>0;
        }
        void RefreshCouplingGraph() { if(!couplingPageReady||couplingPlot.IsInteracting)return;long revision;lock(sync)revision=couplingRevision;if(revision!=couplingPaintedRevision)RenderCoupling(true);UpdateCouplingUi(); }
        void RenderCoupling(bool preserve)
        {
            if(!couplingPageReady)return;long revision;lock(sync)revision=couplingRevision;CouplingOptions options=CouplingConfiguration();RenderCoupling(couplingHistory.Snapshot(options),options,preserve);couplingPaintedRevision=revision;
        }
        void RenderCoupling(CouplingHistorySnapshot snapshot,CouplingOptions options,bool preserve)
        {
            var points=new List<ScatterPoint>();foreach(CouplingPoint point in snapshot.Project(options))points.Add(new ScatterPoint{Id=point.Id,X=point.X,Y=point.Y,Label="#"+point.Id.ToString(Inv)+" · "+(point.Cycle>0?"第 "+point.Cycle.ToString(Inv)+" 轮":"单次采样")+" · "+LocalCouplingTime(point.MidpointUtc)});
            CouplingDimension x=CouplingMetrics.GetDimension(options,options.XDimension),y=CouplingMetrics.GetDimension(options,options.YDimension);
            couplingPlot.SetPoints(points,x==null?"请选择横轴维度":CouplingMetrics.DimensionLabel(x),y==null?"请选择纵轴维度":CouplingMetrics.DimensionLabel(y),"耦合图 · "+points.Count.ToString("N0")+" 个有效点",preserve,x!=null&&CouplingMetrics.IsTime(x.Metric),y!=null&&CouplingMetrics.IsTime(y.Metric));
            UpdateCouplingLatest(snapshot,options);couplingPaintedRevision=-1;UpdateCouplingStatus(snapshot.Count);UpdateCouplingUi();
        }
        static string LocalCouplingTime(string utc) { DateTimeOffset time;return DateTimeOffset.TryParse(utc,Inv,DateTimeStyles.AssumeUniversal,out time)?time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz",Inv):"时间无效"; }
        void UpdateCouplingLatest(CouplingHistorySnapshot snapshot,CouplingOptions options)
        {
            IList<CouplingPoint> records=snapshot.Points;foreach(DataGridViewRow row in couplingDimensions.Rows)
            {
                CouplingDimension d=CouplingMetrics.GetDimension(options,Convert.ToInt32(row.Tag,Inv));if(d==null)continue;CouplingDimensionValue latest=null;CouplingPoint source=null;
                for(int i=records.Count-1;i>=0&&latest==null;i--)foreach(CouplingDimensionValue value in records[i].Values)if(value.DefinitionKey==d.DefinitionKey){latest=value;source=records[i];break;}
                row.Cells[4].Value=latest!=null&&latest.Valid&&latest.Value.HasValue?(CouplingMetrics.IsTime(d.Metric)?LocalCouplingTime(source.MidpointUtc):latest.Value.Value.ToString("G9",Inv)):"—";
                string unavailable=!CouplingMetrics.IsTime(d.Metric)&&!CouplingChannelAvailable(d.Channel)?"通道未开启":CouplingMetrics.IsLockIn(d.Metric)&&!CouplingLockAvailable(d.Channel)?"需开启本通道锁相":"";
                row.Cells[5].Value=!String.IsNullOrEmpty(unavailable)?unavailable:latest==null?"当前定义尚未采集":latest.Valid?"有效 · #"+source.Id.ToString(Inv):"无效 · "+latest.Reason;
            }
        }
        void UpdateCouplingStatus() { UpdateCouplingStatus(couplingHistory.Count); }
        void UpdateCouplingStatus(int total) { if(!couplingPageReady)return;string notice;lock(sync)notice=couplingNotice;couplingStatus.Text="图中 "+couplingPlot.PointCount.ToString("N0")+" / 全部 "+total.ToString("N0")+" 条 · 当前 "+couplingOptions.Dimensions.Length+" 维 · 已选 "+couplingPlot.SelectedCount+" · "+notice; }
        void ResetCouplingPage()
        {
            pendingCouplingKey=null;pendingSingleCoupling=null;int next=Math.Max(couplingOptions.NextDimensionId,couplingHistory.NextDimensionId);couplingOptions=CouplingOptions.Copy(new CouplingOptions{Enabled=false,Dimensions=new[]{new CouplingDimension{Id=next,Channel=0},new CouplingDimension{Id=next+1,Channel=1}},XDimension=next,YDimension=next+1,NextDimensionId=next+2});ApplyCouplingChange("已恢复两路 RMS 默认配置并停止记录；历史记录保留，维度编号继续递增。",true);
        }
        void LoadCouplingConfiguration(CouplingOptions options)
        {
            if(options==null)throw new ArgumentException("耦合图配置为空。");couplingOptions=CouplingOptions.Copy(options);couplingOptions.NextDimensionId=Math.Max(couplingOptions.NextDimensionId,couplingHistory.NextDimensionId);if(!couplingOptions.Enabled){pendingCouplingKey=null;pendingSingleCoupling=null;}ApplyCouplingChange("已加载维度配置；旧式 X/Y 配置自动转换，重新计算不会生成新记录。",true);
        }
        void ExportCoupling()
        {
            CommitCouplingDimensionEditor();using(var dialog=new SaveFileDialog{Filter="耦合数据 CSV|*.csv",FileName="coupling_"+DateTime.Now.ToString("yyyyMMdd_HHmmss",Inv)+".csv",DefaultExt="csv",AddExtension=true,Title="导出全部维度数据、配置及当前图像"})
            {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;CouplingOptions options=CouplingConfiguration();CouplingHistorySnapshot frozen=couplingHistory.Snapshot(options);frozen.ExportCsv(dialog.FileName);frozen.ExportJson(Path.ChangeExtension(dialog.FileName,"json"),options);
                File.WriteAllText(Path.ChangeExtension(dialog.FileName,"config.json"),Json.Serialize(new AnalysisOptions{Kind="coupling",CouplingGraph=options}),new System.Text.UTF8Encoding(false));RenderCoupling(frozen,options,true);couplingPlot.SavePng(Path.ChangeExtension(dialog.FileName,"png"));MarkCouplingChanged("已导出全部 "+frozen.Count.ToString("N0")+" 条、"+frozen.Definitions.Count+" 项现用 / 历史维度及配置、图像。");UpdateCouplingStatus();
            }
        }
        AnalysisResult PrepareCouplingSave(string directory,IDictionary<string,string> images)
        {
            CouplingOptions options=CouplingConfiguration();CouplingHistorySnapshot frozen=couplingHistory.Snapshot(options);string csv=Path.Combine(directory,"coupling.csv"),json=Path.Combine(directory,"coupling.json"),png=Path.Combine(directory,"coupling.png");frozen.ExportCsv(csv);frozen.ExportJson(json,options);RenderCoupling(frozen,options,true);couplingPlot.SavePng(png);images["coupling.png"]=png;
            return new AnalysisResult{Kind="coupling",Summary=new{recordCount=frozen.Count,dimensionDefinitionCount=frozen.Definitions.Count,currentConfiguration=options,historyPolicy="all undeleted records, all current and historical dimension definitions",timePolicy="midpoint of source acquisition start/end; Unix seconds UTC",frequencyPolicy="non-DC Welch PSD peak"},OutputFiles=new[]{csv,json}};
        }
    }
}
