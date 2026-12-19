const fs=require('fs');
module.exports=(data,group,stats,base)=>{
const db=[-40,-35,-30,-25,-20,-15,-10,0], labels=['稳定','慢漂','跳变','叠加'];
const groups=group(data,r=>[(r.interval?(r.ppm?'叠加':'跳变'):(r.ppm?'慢漂':'稳定')),r.db].join('/'));
const format=x=>x==null?'—':(100*x).toFixed(1)+'%';
let blob=[];
for(let [key,title] of [['det','检出率'],['mae','平均绝对相对误差'],['accurate','检出且幅值误差 ≤ 10%']]){
let panels=labels.map(label=>{
 let rows=groups.filter(r=>r.group.startsWith(label+'/'));
 let series=m=>db.map(x=>rows.find(r=>r.group===label+'/'+x&&r.m===m));
 let ymax=key==='mae'?Math.max(1,Math.ceil(Math.max(...rows.map(r=>r.mae))*2)/2):1;
 let x=i=>55+(db[i]+40)*9.5,y=v=>200-165*v/ymax;
 let svg='<svg viewBox="0 0 456 244" role="img" aria-label="'+label+' '+title+'">';
 for(let i=0;i<=4;i++){
  let v=ymax*i/4;
  svg+='<path stroke="#dce3eb" d="M55 '+y(v)+'H435"/><text x="50" y="'+(y(v)+4)+'" text-anchor="end">'+Math.round(v*100)+'%</text>';
 }
 db.forEach((v,i)=>svg+='<text text-anchor="middle" x="'+x(i)+'" y="222">'+v+'</text>');
 for(let [m,color] of [['s','#1555a2'],['p','#bb490c']]){
  let s=series(m);
  svg+='<polyline fill="none" stroke="'+color+'" stroke-width="2.4" points="'+s.map((r,i)=>x(i)+','+y(r[key])).join(' ')+'"/>';
  s.forEach((r,i)=>svg+='<circle cx="'+x(i)+'" cy="'+y(r[key])+'" r="4" fill="'+color+'"><title>'+db[i]+' dB · '+format(r[key])+' · n='+r.n+'</title></circle>');
 }
 return '<article><b>'+label+'</b>'+svg+'<text x="220" y="242">SNR / dB</text></svg></article>'
}).join('');
blob.push('<section><h2>'+title+'</h2><div>'+panels+'</div></section>');
}
let cells=labels.map(label=>'<tr><th>'+label+'</th>'+db.map(x=>{
 let [p,s]=['p','s'].map(m=>groups.find(r=>r.group===label+'/'+x&&r.m===m).accurate);
 let best=Math.max(p,s);
 return '<td style="background:'+(best<.5?'#edf0f5':Math.abs(p-s)<.05?'#d6eee6':p>s?'#ffe4cf':'#d6e6fc')+'">'+(best<.5?'均偏低':Math.abs(p-s)<.05?'相近':p>s?'分段':'寻频')+'<br>'+format(s)+'<br>'+format(p)+'</td>'
}).join('')+'</tr>').join('');
let html='<!doctype html><html lang="zh"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>NI 9239 · 单频测量对比</title><style>body{max-width:1040px;margin:36px auto;padding:0 18px;color:#172d43;background:#f6f8fb;font:16px/1.7 system-ui}h1,h2{line-height:1.3}h2{margin-top:36px}article{background:white;border-radius:12px;padding:14px}div{display:grid;grid-template-columns:1fr 1fr;gap:14px}svg{display:block;width:100%;font:12px system-ui;fill:#435164}table{width:100%;text-align:center;border-spacing:3px;font-size:14px}td{padding:6px}aside{overflow:auto}header{position:sticky;top:0;background:#f6f8fb;padding:10px 0;font-weight:bold}section{break-inside:avoid}@media(max-width:650px){div{grid-template-columns:1fr}}@media print{header{position:static}section{break-before:page}}</style><h1>NI 9239 · 两种模式的适用范围</h1><p>v2.4.0 基线 · 76,800 对合成记录 · 512 S/s · 0–256 Hz 参考带宽</p><header><span style="color:#1555a2">● 自动寻频</span>　<span style="color:#bb490c">● 分段非相干平均</span></header><p>各格依次显示建议、自动寻频与分段模式的达标率。达标指检出且 RMS 误差不超过 10%。两者均低于 50% 时标为均偏低，差距小于 5 个百分点时标为相近。这是本测试分布下的描述性分组。</p><aside><table><tr><th>dB</th>'+db.map(d=>'<th>'+d+'</th>').join('')+'</tr>'+cells+'</table></aside><p>每个点合并多种记录时长、频率与噪声环境。跳变组按生成条件归类，短记录可能没有实际跳变。检出率含可能误选的邻频峰，误差仅统计有幅值的记录。悬停数据点查看样本数。</p>'+blob.join('')+'</html>';
fs.writeFileSync(base+'comparison.html',html);
}
