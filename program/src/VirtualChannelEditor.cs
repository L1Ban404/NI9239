using System;
using System.Drawing;
using System.Windows.Forms;

namespace Ni9239
{
    internal sealed class VirtualChannelEditor : Form
    {
        readonly HoverHelp help=new HoverHelp();
        internal VirtualChannelDefinition Definition;
        readonly TextBox expression=new TextBox{Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,Font=new Font("Consolas",13)};
        readonly CheckBox enabled=new CheckBox{Text="开启此函数通道",AutoSize=true};
        readonly Label error=new Label{Dock=DockStyle.Fill,ForeColor=Color.FromArgb(185,45,65)};
        internal VirtualChannelEditor(int index,VirtualChannelDefinition[] definitions,bool[] physical)
        {
            Text="编辑函数 f"+(index+1);Size=new Size(650,440);MinimumSize=new Size(560,400);StartPosition=FormStartPosition.CenterParent;Font=new Font("Microsoft YaHei UI",9.5f);BackColor=Color.White;Padding=new Padding(18);MinimizeBox=false;MaximizeBox=false;
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=7};layout.RowStyles.Add(new RowStyle(SizeType.Absolute,28));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,30));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,55));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,38));Controls.Add(layout);
            layout.Controls.Add(new Label{Text="f"+(index+1)+" =   四则运算与括号嵌套",AutoSize=true},0,0);
            var tokens=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoScroll=true,WrapContents=false};for(int c=0;c<4;c++)if(physical[c])AddToken(tokens,"ai"+c);for(int f=0;f<index;f++)if(definitions[f].Enabled)AddToken(tokens,"f"+(f+1));layout.Controls.Add(tokens,0,1);layout.Controls.Add(expression,0,2);
            var operators=new FlowLayoutPanel{Dock=DockStyle.Fill};foreach(string token in new[]{"+","-","*","/","(",")"})AddToken(operators,token);layout.Controls.Add(operators,0,3);layout.Controls.Add(enabled,0,4);layout.Controls.Add(error,0,5);
            var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};var ok=new Button{Text="确定",Width=90,Height=32};var cancel=new Button{Text="取消",Width=90,Height=32,DialogResult=DialogResult.Cancel};actions.Controls.Add(ok);actions.Controls.Add(cancel);layout.Controls.Add(actions,0,6);AcceptButton=ok;CancelButton=cancel;
            help.Attach(this);
            help.Bind(expression,"输入四则运算表达式，可引用采集通道和前面已开启的函数。");
            help.Bind(enabled,()=>enabled.Checked?"取消勾选后保留表达式，暂停该函数。":"勾选并确定后启用此函数。");
            help.Bind(ok,"检查表达式和通道引用，验证通过后保存。");
            help.Bind(cancel,"放弃此次编辑并返回主窗口。");
            help.Bind(error,()=>error.Text);
            expression.Text=definitions[index].Expression;enabled.Checked=definitions[index].Enabled;
            ok.Click+=delegate{try{var candidate=VirtualChannelProgram.CopyDefinitions(definitions);candidate[index]=new VirtualChannelDefinition{Name="f"+(index+1),Expression=expression.Text.Trim(),Enabled=enabled.Checked};VirtualChannelProgram.Validate(candidate,physical);Definition=candidate[index];DialogResult=DialogResult.OK;Close();}catch(Exception ex){error.Text=ex.Message;}};
            error.Text="可用示例：(ai0 + ai1) / 2；函数引用其前面已开启的函数。\n函数先求值，再分别执行各通道的耦合与滤波。";
        }
        void AddToken(FlowLayoutPanel panel,string token){var button=new Button{Text=token,AutoSize=true,MinimumSize=new Size(40,30),FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(248,250,252)};button.FlatAppearance.BorderColor=Color.FromArgb(218,225,234);button.Click+=delegate{expression.SelectedText=token;expression.Focus();};help.Bind(button,()=> (expression.SelectionLength>0?"用 "+token+" 替换选中内容。":"在光标处插入 "+token+"。"));panel.Controls.Add(button);}
    }
}
