const { PDFDocument, PDFName } = require('pdf-lib')
const { createCanvas, loadImage } = require('@napi-rs/canvas')
const { layout } = require('./paper.cjs')
const QRCode = require('qrcode')
const jsQR = require('jsqr')
const send = value => process.stdout.write(JSON.stringify(value))
const bytes = data => Buffer.from(data, 'base64')

// Chromium link annotations locate both ends of a question after pagination.
// The answer-space link spans all its page fragments. Reading in page order
// leaves the last fragment as the end, including when the space is zero.
// Remove every marker before returning either file.
exports.preview = async (pdf, count) => {
  const doc = await PDFDocument.load(pdf)
  const ranges = Array.from({length: count}, () => ({}))
  for (const [i,page] of doc.getPages().entries()) {
    const annotations = page.node.Annots()
    for (const ref of annotations?.asArray() ?? []) {
      const action = doc.context.lookup(ref).lookup(PDFName.of('A'))
      const match = action?.lookup(PDFName.of('URI'))?.decodeText().match(/^https:\/\/worksheet\.invalid\/(start|end)\/(\d+)$/)
      if (match) ranges[Number(match[2])][match[1]] = i+1
    }
    page.node.delete(PDFName.of('Annots'))
  }
  if (ranges.some(r=>!r.start || !r.end || r.end<r.start)) throw Error('Missing page map')
  send({pdf:Buffer.from(await doc.save()).toString('base64'),ranges,count:doc.getPageCount()})
}

// Shared PDF coordinates for the published code (including quiet zone) and preview guide.
function qrBox(pageWidth) {
  const mm = 72 / 25.4
  const size = 20 * mm
  return { x: pageWidth - 14 * mm - size, top: 4 * mm, size }
}

function drawPreviewGuide(ctx, viewport) {
  const { x, top, size } = qrBox(viewport.width / viewport.scale)
  ctx.save()
  ctx.scale(viewport.scale, viewport.scale)
  ctx.fillStyle = '#f6f7f8'
  ctx.fillRect(x, top, size, size)
  ctx.strokeStyle = '#bfc5c9'
  ctx.lineWidth = 0.6
  ctx.setLineDash([2, 2])
  ctx.strokeRect(x, top, size, size)
  ctx.fillStyle = '#68737c'
  ctx.textAlign = 'center'
  ctx.font = '8.3px "Microsoft YaHei", "Noto Sans CJK SC", sans-serif'
  ctx.fillText('二维码', x + size / 2, top + size * 0.46)
  ctx.fillText('预留区', x + size / 2, top + size * 0.67)
  ctx.restore()
}

exports.run = async input => {
  if (input.action === 'scan') {
    const bitmap = await loadImage(bytes(input.photo))
    if (bitmap.width * bitmap.height > 16000000) throw Error('Image too large')
    const scale = Math.min(1,2200/Math.max(bitmap.width,bitmap.height))
    const canvas = createCanvas(Math.round(bitmap.width*scale),Math.round(bitmap.height*scale))
    const ctx=canvas.getContext('2d')
    ctx.drawImage(bitmap,0,0,canvas.width,canvas.height)
    const data=ctx.getImageData(0,0,canvas.width,canvas.height)
    return send({url:jsQR(data.data,canvas.width,canvas.height)?.data ?? null})
  }
  if (input.action === 'stamp') {
    const doc=await PDFDocument.load(bytes(input.pdf))
    if(doc.getPageCount()!==input.urls.length) throw Error('Page mismatch')
    for (const [i,page] of doc.getPages().entries()) {
      const png=await QRCode.toBuffer(input.urls[i],{width:480,margin:4,errorCorrectionLevel:'M'})
      const { x, top, size } = qrBox(page.getWidth())
      page.drawImage(await doc.embedPng(png), { x, y: page.getHeight() - top - size, width: size, height: size })
      page.drawText(input.number,{x:layout.side * 72 / 25.4,y:18,size:8.5})
    }
    return process.stdout.write(Buffer.from(await doc.save()))
  }
  if (input.action !== 'pages') throw Error('Unknown operation')
  const pdfjs=await import('pdfjs-dist/legacy/build/pdf.mjs')
  const task=pdfjs.getDocument({data:new Uint8Array(bytes(input.pdf)),verbosity:0,
    standardFontDataUrl:__dirname+'/node_modules/pdfjs-dist/standard_fonts/'})
  const pdf=await task.promise
  try {
    const pages=[]
    for (const i of input.pages) {
      const page=await pdf.getPage(i)
      const viewport=page.getViewport({scale:2.3})
      const canvas=createCanvas(Math.ceil(viewport.width),Math.ceil(viewport.height))
      await page.render({canvas,canvasContext:canvas.getContext('2d'),viewport}).promise
      if (input.preview) drawPreviewGuide(canvas.getContext('2d'), viewport)
      pages.push(canvas.toDataURL('image/jpeg',.93))
      page.cleanup()
    }
    send(pages)
  } finally {await task.destroy()}
}
