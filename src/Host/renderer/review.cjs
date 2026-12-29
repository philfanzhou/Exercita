'use strict'

const { createCanvas, loadImage } = require('@napi-rs/canvas')
const { randomUUID } = require('node:crypto')

const example = [
  { ref: '1', judgement: 'correct', x: .44, y: .19, width: .08, height: .13 },
  { ref: '2', judgement: 'wrong', x: .44, y: .65, width: .08, height: .13, hint: '注意减号' }
]

function sample() {
  const canvas = createCanvas(960, 320)
  const ctx = canvas.getContext('2d')
  ctx.fillStyle = 'white'
  ctx.fillRect(0, 0, 960, 320)
  ctx.fillStyle = '#223344'
  ctx.font = '38px sans-serif'
  ctx.fillText('1.     3 + 5 =', 70, 96)
  ctx.fillText('2.     7 − 3 =', 70, 242)
  ctx.fillStyle = '#123970'
  ctx.fillText('8', 448, 96)
  ctx.fillText('10', 438, 242)
  return canvas
}

const { layout } = require('./review-layout.cjs')

function annotate(canvas, answers, placements = [], preferred = []) {
  const { active, H } = layout(canvas, answers, preferred)
  const ctx = canvas.getContext('2d')
  const marks = []
  const scale = canvas.width / 1000
  const createdAt = new Date().toISOString()
  const color = '#d5222b'
  ctx.scale(scale, scale)
  ctx.strokeStyle = ctx.fillStyle = color
  ctx.lineCap = ctx.lineJoin = 'round'
  ctx.textBaseline = 'top'
  for (const { a, symbol, note, sharedEdge } of active) {
    const { rect, leader } = symbol
    const r = rect.w / 2
    const x = rect.x + r, y = rect.y + r
    const batchId = randomUUID()
    const base = { batchId, color, width: r * .255 / 1000, createdAt }
    const flags = sharedEdge ? ['sharedEdge'] : []
    if (symbol.density > .105) flags.push('nearInk')
    if (leader) flags.push('pointer')
    if (note?.remote) flags.push('labelWithRef')
    if (note?.density > .055) flags.push('labelOverInk')
    placements.push({ ref: a.ref, batchId, x: x / 1000, y: y / H, size: 2 * r / 1000, flags })
    const line = pts => {
      ctx.lineWidth = base.width * 1000
      ctx.beginPath()
      ctx.moveTo(...pts[0])
      for (const p of pts.slice(1)) ctx.lineTo(...p)
      ctx.stroke()
    }
    const pen = pts => {
      marks.push({ ...base, id: randomUUID(), type: 'pen', points: pts.map(([x, y]) => ({ x: x / 1000, y: y / H })) })
      line(pts)
    }
    if (!note) {
      const s = 1.55 * r
      marks.push({ ...base, id: randomUUID(), type: 'check', x: x / 1000, y: y / H, size: s / 1000 })
      line([[x - .45 * s, y], [x - .1 * s, y + .38 * s], [x + .55 * s, y - .45 * s]])
      continue
    }
    const d = r * .76
    for (const sign of [-1, 1]) pen([[x - d, y - d * sign], [x + d, y + d * sign]])
    if (leader) {
      base.width *= .55
      pen(leader.points)
    }
    const { size, text, rect: b } = note
    ctx.font = '600 ' + size + 'px sans-serif'
    marks.push({ ...base, id: randomUUID(), type: 'text', text, fontSize: size / 1000, x: b.x / 1000, y: b.y / H })
    ctx.fillText(text, b.x, b.y)
  }
  ctx.resetTransform()
  return { version: 1, marks }
}

function detail(canvas, p) {
  const width = Math.min(840, Math.ceil(canvas.width * .56))
  const height = Math.min(Math.ceil(width * .45), canvas.height)
  const crop = createCanvas(width, height)
  const w = canvas.width * .56
  const h = Math.min(canvas.height, w * height / width)
  const x = Math.min(canvas.width - w, Math.max(0, canvas.width * p.x - w / 2))
  const y = Math.min(canvas.height - h, Math.max(0, canvas.height * p.y - h / 2))
  crop.getContext('2d').drawImage(canvas, x, y, w, h, 0, 0, width, height)
  return crop.toBuffer('image/jpeg', 90).toString('base64')
}

async function render(input) {
  const images = []
  let canvas
  if (input.example) {
    canvas = sample()
    images.push(canvas.toBuffer('image/jpeg', 92).toString('base64'))
  } else {
    const image = await loadImage(Buffer.from(input.image, 'base64'))
    if (!image.width || !image.height || image.width * image.height > 40000000) throw Error('Invalid image.')
    if (input.measure) return { width: image.width, height: image.height }
    canvas = createCanvas(image.width, image.height)
    canvas.getContext('2d').drawImage(image, 0, 0)
  }
  const answers = input.example ? example : input.answers
  const placements = []
  const document = annotate(canvas, answers, placements, input.preferred)
  images.push(canvas.toBuffer('image/jpeg', 92).toString('base64'))
  if (!input.example) {
    for (const p of placements.filter(p => p.flags.length).sort((a, b) =>
      Number(b.flags.includes('pointer')) - Number(a.flags.includes('pointer'))).slice(0, 3)) {
      p.detailIndex = images.length
      images.push(detail(canvas, p))
    }
  }
  return { document, images, placements, aspect: canvas.height / canvas.width, example: input.example ? example : undefined }
}

async function run(input) {
  let result
  try { result = await render(input) }
  catch (error) { result = { error: error.message } }
  process.stdout.write(JSON.stringify(result))
}

module.exports = { run, render, annotate }
