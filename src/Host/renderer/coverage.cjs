'use strict'

const { createCanvas } = require('@napi-rs/canvas')

// Geometry only. Rows, gaps and ruling cannot establish student intent.
function scan(image) {
  const scale = Math.min(860 / image.width, 1350 / image.height, 2)
  const w = Math.max(1, Math.round(image.width * scale))
  const h = Math.max(1, Math.round(image.height * scale))
  if (w < 220 || h < 150) return []
  const ctx = createCanvas(w,h).getContext('2d')
  ctx.drawImage(image,0,0,w,h)
  const rgb = ctx.getImageData(0,0,w,h).data
  const ink = new Uint8Array(w*h)
  const luma = new Uint8Array(w*h)
  for (let p=0;p<w*h;p++) luma[p]=(rgb[4*p]+2*rgb[4*p+1]+rgb[4*p+2])/4
  for (let y=5;y<h-5;y++) for (let x=5;x<w-5;x++) {
    const p=y*w+x
    ink[p]=Math.max(luma[p-5],luma[p+5],luma[p-5*w],luma[p+5*w]) - luma[p]>53 && rgb[p*4]-rgb[p*4+1]<45 ? 1 : 0
  }
  const cols=[]
  for(let x=0;x+30<w;x+=6){
    const bands=[]
    let start=0,last=-10
    for(let y=0;y<h;y++){
      let n=0
      for(let i=0;i<30;i++) n+=ink[y*w+x+i]
      if(n<3)continue
      if(y-last>3){
        if(last-start>=5) bands.push([start,last])
        start=y
      }
      last=y
    }
    cols.push(bands)
  }
  const candidates=[]
  // Search for several aligned rows with a white gutter immediately before the text.
  for(let j=1;j<cols.length;j++){
    const a=cols[j]
    for(let i=0;i+5<a.length;i++){
      const first=a[i][0], step=(a[i+5][0]-first)/5
      if(step<14 || step>52)continue
      const rows=[]
      for(let k=i;k<a.length;k++){
        const [s,t]=a[k]
        if(t-s>step*.9 || t-s<step*.24 || Math.abs(s-first-(k-i)*step)>step*.33)break
        rows.push((s+t)/2)
      }
      if(rows.length<6)continue
      const x=j*6
      // Require a second aligned text column across the gutter.
      let last=x, matches=0
      for(let m=j+12;m<cols.length;m++){
        if(m*6-last>step*13)break
        if(m*6-last<step*2)continue
        if(rows.filter(y=>cols[m].some(([s,t])=>Math.abs(y-(s+t)/2)<step*.33&&t-s<step)).length<rows.length*.75)continue
        let empty=0
        for(let l=m*6-16;l<m*6;l++){
          let count=0
          for(const y of rows)for(let dy=-5;dy<=5;dy++)count+=ink[(Math.floor(y)+dy)*w+l]
          if(count<=rows.length*.5)empty++
        }
        if(empty>=10){matches++;last=m*6}
      }
      if(matches>=2)candidates.push({kind:'rows',x:Math.max(0,x-6*step),end:Math.min(w,last+step*4),rows,step})
    }
  }
  // Horizontal writing rules with repeated ink just above them.
  for(let x=12;x+82<w;x+=18){
    const lines=[]
    for(let y=16;y<h-6;y++){
      if(lines.length && y-lines.at(-1)<10)continue
      let score=0
      for(let i=0;i<82;i++){
        const p=y*w+x+i
        if(ink[p]||ink[p+w]||ink[p+2*w])score++
      }
      if(score<66)continue
      let straight=0
      for(let dy=0;dy<=2;dy++){
        let n=0
        for(let i=0;i<82;i++){
          const p=(y+dy)*w+x+i
          if(Math.min(luma[p-3*w],luma[p+3*w])-luma[p]>28)n++
        }
        straight=Math.max(straight,n)
      }
      if(straight<42)continue
      let upper=0,lower=0
      for(let i=0;i<82;i++){
        const p=y*w+x+i
        for(let d=3;d<=13;d++)upper+=ink[p-d*w]
        for(let d=4;d<=6;d++)lower+=ink[p+d*w]
      }
      if(upper>26 && lower<31)lines.push(y)
    }
    for(let i=0;i+3<lines.length;i++){
      const step=(lines[i+3]-lines[i])/3
      if(step<16||step>60)continue
      const rows=[]
      for(let k=i;k<lines.length;k++){
        if(Math.abs(lines[k]-lines[i]-(k-i)*step)>.34*step)break
        rows.push(lines[k]-step*.25)
      }
      if(rows.length>=4)candidates.push({kind:'ruled',x:Math.max(0,x-35),end:Math.min(w,x+160),rows,step})
    }
  }
  // Isolated rules are common in prose and diagrams. Promote them only when
  // another writing column exists on the other side of the sheet.
  return select(candidates.filter(a=>a.kind==='rows' || candidates.some(b=>
    b.kind==='ruled' && Math.abs(a.x-b.x)>w*.31 &&
    Math.abs(a.rows[0]-b.rows[0])>h*.19)),w,h)
}

function select(items,w,h) {
  const kept=[]
  for(const a of items.sort((a,b)=>a.kind.localeCompare(b.kind)||b.rows.length-a.rows.length||a.x-b.x)){
    const top=Math.max(0,a.rows[0]-a.step*2.8), bottom=Math.min(h,a.rows.at(-1)+a.step*2.8)
    if(kept.some(b=>Math.min(a.end,b.end)>Math.max(a.x,b.x)&&Math.min(bottom,b.bottom)-Math.max(top,b.top)>(bottom-top)*.4))continue
    kept.push({...a,top,bottom})
    if(kept.length===8)break
  }
  return kept.map(({kind,x,end,top,bottom,rows})=>({kind,box:{x:x/w,y:top/h,width:(end-x)/w,height:(bottom-top)/h},rows:rows.map(y=>y/h)}))
}
module.exports={scan}
