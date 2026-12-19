const fs=require('fs');
const base='artifacts/study/';
const grid=(f,t,d,j,p,n)=>f+4*(t+4*(d+8*(j+5*(p+4*n))));
const job=(g,r,rate=512,on=1,w=0)=>[g+'-'+r+'-'+rate+'-'+on+'-'+w,g,r,rate,on,w].join(',');
function save(name,rows){fs.writeFileSync(base+name+'.jobs',rows.join('\n')+'\n')}
let scan=[];
for(let r=0;r<10;r++)for(let i=0;i<7680;i++)scan.push(job((i*3433)%7680,r));
save('scan',scan);
save('pilot',scan.slice(0,96));
save('blank',Array.from({length:1000},(_,i)=>job(grid(i%4,(i>>2)%4,4,0,0,(i>>4)%2),1000+i,512,0)));
save('neighbor',Array.from({length:160},(_,i)=>job(grid(i%4,(i>>2)%4,3,0,0,2),3000+i,512,0)));

const range=(n,fn)=>Array.from({length:n},(_,i)=>fn(i));
save('control',range(240,i=>job(grid(i%4,(i>>2)%4,(i>>4)%8,0,0,i%3),7100+i)));
save('verify',range(256,i=>job(i*3433%7680,4001)));
save('train',range(192,i=>job(grid(1+i%3,2+(i>>1)%2,(i>>2)%6,1+(i>>3)%2,(i>>4)%4,(i>>6)%3),4100+i)));
save('hold',range(480,i=>job(grid(i%4,2+(i>>2)%2,(i>>3)%6,1+(i>>4)%2,(i>>5)%4,(i>>6)%3),5000+i)));
save('rate',[grid(1,0,3,0,0,0),grid(0,1,2,2,0,1),grid(3,0,2,0,3,0),grid(2,1,4,3,2,1),grid(1,1,5,0,0,0),grid(2,0,3,1,2,2),grid(1,3,4,4,1,0)].flatMap((g,i)=>[512,50000].map(rate=>job(g,6700+i,rate))));
save('default',range(48,i=>grid(2+i%2,(i>>1)%4,(i>>3)%6,i%3===0?2:0,3,0)).flatMap((g,i)=>[0,.01].map(w=>job(g,6800+i,512,1,w))));

// Freeze a stratified second stage from the pilot. Keep seeds separate.
if(process.argv.includes('--focus')){
 const records=fs.readFileSync(base+'scan.csv','utf8').trim().split(/\r?\n/).slice(1).map(l=>l.split(','));
 const grouped=new Map();
 for(const r of records){
  if(r.length!==36)continue;
  const g=+r[1]; if(!grouped.has(g))grouped.set(g,[]);
  grouped.get(g).push(r);
 }
 const focus=[],critical=[];
 if(grouped.size!==7680 || [...grouped.values()].some(a=>a.length!==10))throw Error('pilot incomplete');
 // Find a transition in each noise family and four trajectory classes.
 for(let noise=0;noise<3;noise++)for(let type=0;type<4;type++){
  let candidates=[];
  for(let [g,rows] of grouped){
   let r=rows[0];
   if(+r[11]!==noise || (+r[9]>0?1:0)+(+r[10]>0?2:0)!==type)continue;
   const metrics=[18,27].map(k=>{
    let hit=rows.filter(x=>x[k].startsWith('检出'));
    return [hit.length,hit.filter(x=>x[k+1] && Math.abs(x[k+1]/x[15]-1)<=.1).length];
   });
   let [[a,ok],[b,bok]]=metrics;
   candidates.push({g,transition:Math.min(Math.abs(a-5),Math.abs(b-5)),loss:Math.max(a-ok,b-bok),disparity:Math.abs(a-b)});
  }
  const top=(field,sign)=>candidates.sort((a,b)=>sign*(a[field]-b[field])||a.g-b.g)[0].g;
  focus.push(top('loss',-1),top('disparity',-1));
  if(noise===0 || type===3)critical.push(top('transition',1));
  else focus.push(top('transition',1));
 }
 save('focus',[...new Set(focus)].filter(g=>!critical.includes(g)).flatMap(g=>range(100,i=>job(g,10000+i))));
 save('critical',critical.flatMap(g=>range(500,i=>job(g,11000+i))));
}

save('independent',range(480,i=>job(grid(i%4,2+(i>>2)%2,(i>>3)%6,1+(i>>4)%2,(i>>5)%4,(i>>6)%3),14000+i)));
save('steady',range(240,i=>job(grid(i%4,(i>>2)%4,(i>>4)%8,0,0,i%3),15000+i)));
