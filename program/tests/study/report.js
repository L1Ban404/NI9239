// Run from repository root. No npm dependencies. CSV fields are scalar, no ASCII commas.
const fs=require('fs'), base='artifacts/study/';
function load(name,job=name){
 const [head,...lines]=fs.readFileSync(base+name+'.csv','utf8').trim().split(/\r?\n/);
 const keys=head.split(','), expected=new Set(fs.readFileSync(base+job+'.jobs','utf8').trim().split(/\r?\n/).map(l=>l.split(',')[0]));
 const data=lines.map(l=>{
  const v=l.split(',');
  if(v.length!==keys.length||!expected.delete(v[0]))throw Error(name+' invalid '+l);
  return Object.fromEntries(keys.map((k,i)=>[k,v[i]===''?null:isNaN(+v[i])?v[i]:+v[i]]));
 });
 if(expected.size)throw Error(name+' missing '+expected.size);
 return data;
}
const avg=a=>a.length?a.reduce((x,y)=>x+y,0)/a.length:null;
const quant=(a,p)=>a.length?a.sort((a,b)=>a-b)[Math.ceil(a.length*p)-1]:null;
const hit=(r,m)=>r[m+'quality'].startsWith('检出');
const good=(r,m)=>hit(r,m)&&r[m+'rms']!=null&&Math.abs(r[m+'rms']/r.rms-1)<=.1;
const trajectory=r=>r.interval?(r.ppm?'叠加':'跳变'):(r.ppm?'慢漂':'稳定');
function interval(k,n){
 const z=1.95996398454,d=1+z*z/n,p=k/n,mid=(p+z*z/(2*n))/d,half=z*Math.sqrt((p*(1-p)+z*z/(4*n))/n)/d;
 return [Math.max(0,mid-half),Math.min(1,mid+half)];
}
function stats(rows,m){
 const n=rows.length, count=f=>rows.filter(f).length;
 const hits=count(r=>hit(r,m)),ok=count(r=>good(r,m));
 const usable=rows.filter(r=>r[m+'rms']!=null&&r.present);
 const errors=usable.map(r=>r[m+'rms']/r.rms-1);
 const both=usable.filter(r=>hit(r,'s')&&hit(r,'p')&&r.prms!=null&&r.srms!=null).map(r=>r[m+'rms']/r.rms-1);
 const u=usable.filter(r=>r[m+'u']!=null);
 const neighbor=rows.filter(r=>r.noise===2&&hit(r,m));
 const resolved=r=>.75*r.half>1/(m==='s'?r.seconds:r.seconds/r.pk)+r.ppm*r.f/2e6;
 const wrong=neighbor.filter(r=>resolved(r)&&Math.abs(r[m+'hz']-r.f-.75*r.half)<Math.abs(r[m+'hz']-r.f));
 return {m,n,hits,det:hits/n,lo:interval(hits,n)[0],hi:interval(hits,n)[1],review:count(r=>r[m+'quality']==='需复核')/n,
  ok,accurate:ok/n,available:usable.length/n,bias:avg(errors),mae:avg(errors.map(Math.abs)),p95:quant(errors.map(Math.abs),.95),
  paired:both.length,pairedBias:avg(both),pairedMae:avg(both.map(Math.abs)),pairedP95:quant(both.map(Math.abs),.95),
  uAvailable:u.length/n,coverage:avg(u.map(r=>+(Math.abs(r[m+'rms']-r.rms)<=r[m+'u']))),
  nearHits:neighbor.length,nearUnresolved:neighbor.filter(r=>!resolved(r)).length,nearWrong:wrong.length,
  medianMs:quant(rows.map(r=>r[m+'ms']),.5),medianPSD:quant(rows.map(r=>r[m+'psd']).filter(x=>x!=null),.5)};
}
function csv(name,rows){
 let keys=Object.keys(rows[0]);
 fs.writeFileSync(base+name+'.csv','\ufeff'+[keys.join(','),...rows.map(r=>keys.map(k=>r[k]).join(','))].join('\n')+'\n');
}
function group(rows,key){
 const groups=new Map();
 for(let r of rows){let k=key(r);if(!groups.has(k))groups.set(k,[]);groups.get(k).push(r)}
 return Array.from(groups.keys()).sort((a,b)=>a.localeCompare(b,'en',{numeric:true})).flatMap(k=>['s','p'].map(m=>({group:k,...stats(groups.get(k),m)})));
}
function delta(a,b){
 const ref=new Map(a.map(r=>[r.id,r]));
 for(let j of [0,1,5]){
  let rows=b.filter(r=>r.interval===j);if(!rows.length)continue;
  let x=rows.map(r=>ref.get(r.id)),diff=rows.map((r,i)=>+good(r,'p')-good(x[i],'p'));
  let d=avg(diff),margin=1.96*Math.sqrt(avg(diff.map(t=>(t-d)**2))/(diff.length-1));
  let s=stats(x,'p'),t=stats(rows,'p');
  console.log(j,rows.length,s.hits,t.hits,s.ok,t.ok,s.mae,t.mae,'paired delta',d,margin);
 }
}
if(process.argv[2]==='check'){
 for(let [a,b,j] of [['steady','guardsteady','steady'],['independent','guardindependent','independent'],['hold','guardhold','hold'],['control','guardcontrol','control']])delta(load(a,j),load(b,j));
 for(let n of ['blank','neighbor'])for(let f of [n,'guard'+n]){
  let a=load(f,n);console.log(f,a.length,...['s','p'].map(m=>a.filter(r=>hit(r,m)).length))
 }
 process.exit();
}
const scan=load('scan');
if(scan.length!==76800)throw Error('scan size');
csv('grid',group(scan,r=>String(r.grid)));
csv('summary',group(scan,r=>[trajectory(r),r.db].join('/')));
csv('conditions',group(scan,r=>[trajectory(r),r.db,r.noise,r.interval,r.ppm].join('/')));
csv('observed',group(scan,r=>[r.jumps?'有跳变':'无跳变',r.interval,r.db].join('/')));
const res=[];
for(let n of ['focus','critical','blank','neighbor','default','rate','hold','independent','steady','control']){
 for(let prefix of ['', 'guard']){
  if(!fs.existsSync(base+prefix+n+'.csv'))continue;
  let rows=load(prefix+n,n);
  res.push(...group(rows,r=>[prefix+n,n==='blank'?r.noise:n==='rate'?r.rate:n==='default'?r.override:['focus','critical'].includes(n)?r.grid:r.interval].join('/')));
 }
}
csv('validation',res);
require('./charts.js')(scan,group,stats,base);
