const {spawnSync}=require('node:child_process')
const assert=require('node:assert/strict')
const run=(input,raw=false)=>{
 const res=spawnSync(process.execPath,['render.cjs'],{input:JSON.stringify(input),maxBuffer:32000000,cwd:__dirname})
 assert.equal(res.status,0,res.stderr.toString())
 return raw?res.stdout:JSON.parse(res.stdout)
}
const q={content:"What is 3 + 5?",spaceMm:40}
const preview=run({practice:true,title:"Math",questions:[q,{...q,breakBefore:true},{...q,spaceMm:270}]})
assert.deepEqual(preview.ranges.slice(0,2),[{start:1,end:1},{start:2,end:2}])
assert.ok(preview.ranges[2].end>preview.ranges[2].start)
const urls=Array.from({length:preview.count},(_,i)=>'https://school.example/?practice=abcd'+i)
const pdf=run({action:'stamp',pdf:preview.pdf,number:'R-001',urls},true)
const images=run({action:'pages',pdf:pdf.toString('base64'),pages:[1,2]})
for(const [i,page] of images.entries()){
 assert.equal(run({action:'scan',photo:page.split(',')[1]}).url,urls[i])
}
console.log('Verified page ranges, PDF stamping, rasterization and QR round-trip')
