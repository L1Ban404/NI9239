const fs=require('fs');
function read(file){
 const [h,...rows]=fs.readFileSync('artifacts/study/'+file+'.csv','utf8').trim().split(/\r?\n/);
 let keys=h.split(',');
 return rows.map(row=>Object.fromEntries(row.split(',').map((v,i)=>[keys[i],v])));
}
const [a,b]=process.argv.slice(2), ref=new Map(read(a).map(r=>[r.id,r])), next=read(b);
for(let m of ['s','p']){
 let changes=0,valid=0,maxHz=0,maxRms=0,old=0,now=0;
 for(let row of next){
  const x=ref.get(row.id); if(!x)throw Error(row.id);
  if(row[m+'quality']!==x[m+'quality'])changes++;
  if(!!row[m+'rms']!==!!x[m+'rms'])valid++;
  maxHz=Math.max(maxHz,Math.abs(row[m+'hz']-x[m+'hz']));
  maxRms=Math.max(maxRms,Math.abs(row[m+'rms']-x[m+'rms']));
  old+=+x[m+'ms'];now+=+row[m+'ms'];
 }
 console.log({m,n:next.length,changes,valid,maxHz,maxRms,old,now});
}
