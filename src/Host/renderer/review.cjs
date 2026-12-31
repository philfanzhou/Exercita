'use strict'

const { createCanvas, loadImage } = require('@napi-rs/canvas')
const { randomUUID } = require('node:crypto')

const example = [
  { ref: '1', judgement: 'correct', x: .44, y: .19, width: .08, height: .13 },
  { ref: '2', judgement: 'wrong', x: .44, y: .65, width: .08, height: .13, hint: '把减号看成加号了，7减3得4。',
    target: { x: .456, y: .66, width: .046, height: .11 }, targetText: '10', correction: '4', targetKind: 'symbol' }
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

// Draw already reviewed marks verbatim. The same geometry is reserved during new layout.
function replay(canvas, marks) {
  const ctx = canvas.getContext('2d'), H = canvas.height * 1000 / canvas.width
  const blocks = []
  ctx.save()
  ctx.scale(canvas.width / 1000, canvas.width / 1000)
  ctx.lineCap = ctx.lineJoin = 'round'
  ctx.textBaseline = 'top'
  for (const m of marks) {
    const x = m.x * 1000, y = m.y * H
    ctx.strokeStyle = ctx.fillStyle = m.color
    ctx.lineWidth = m.width * 1000
    if (m.type === 'text') {
      const size = m.fontSize * 1000
      ctx.font = '600 ' + size + 'px sans-serif'
      m.text.split('\n').forEach((part, i) => {
        const top = y + size * 1.25 * i
        blocks.push({ x: x - 1, y: top - 1, w: ctx.measureText(part).width + 2, h: size * 1.25 + 1 })
        ctx.strokeStyle = 'rgba(255,255,255,.9)'
        ctx.lineWidth = size * .16
        ctx.strokeText(part, x, top)
        ctx.fillText(part, x, top)
      })
      continue
    }
    const s = m.size * 1000
    const points = m.type === 'check'
      ? [[x - .45 * s, y], [x - .1 * s, y + .38 * s], [x + .55 * s, y - .45 * s]]
      : m.points.map(p => [p.x * 1000, p.y * H])
    const xs = points.map(p => p[0]), ys = points.map(p => p[1])
    const l = Math.min(...xs), t = Math.min(...ys)
    blocks.push({ x: l, y: t, w: Math.max(...xs) - l, h: Math.max(...ys) - t })
    ctx.beginPath()
    ctx.moveTo(...points[0])
    for (const p of points.slice(1)) ctx.lineTo(...p)
    ctx.stroke()
  }
  ctx.restore()
  return blocks
}

function annotate(canvas, answers, placements = [], preferred = [], frozen = [], warnings) {
  const marks = frozen.flatMap(f => f.marks)
  const blocks = replay(canvas, marks)
  const { active, H } = layout(canvas, answers, preferred, new Set(frozen.map(f => f.evidence.ref)), blocks, warnings)
  const ctx = canvas.getContext('2d')
  for (const { evidence: e, marks: [m] } of frozen) {
    const [a, b] = m.points || []
    placements.push({ ref: e.ref, batchId: m.batchId, resolvedTargets: e.resolvedTargets,
      x: a ? (a.x + b.x) / 2 : m.x, y: a ? (a.y + b.y) / 2 : m.y,
      size: m.width * 2 / .255, flags: e.layoutFlags })
  }
  const scale = canvas.width / 1000
  const createdAt = new Date().toISOString()
  const color = '#d5222b'
  ctx.scale(scale, scale)
  ctx.strokeStyle = ctx.fillStyle = color
  ctx.lineCap = ctx.lineJoin = 'round'
  ctx.textBaseline = 'top'
  for (const { a, symbol, note, ring, rings, insertion, sharedEdge, relaxed } of active) {
    const { rect } = symbol
    const r = rect.w / 2
    const x = rect.x + r, y = rect.y + r
    const batchId = randomUUID()
    const base = { batchId, color, width: r * .255 / 1000, createdAt }
    const flags = sharedEdge ? ['sharedEdge'] : []
    if (relaxed) flags.push('relaxedLayout')
    if (!note && a.judgement !== 'correct') flags.push('noteOmitted')
    if (symbol.density > .105) flags.push('nearInk')
    if (ring) flags.push('circle')
    if (insertion) flags.push('insertion')
    if (rings?.length > 1) flags.push('multiple')
    if (a.expanded) flags.push('expanded')
    if (note?.remote) flags.push('labelWithRef')
    if (note?.density > .055) flags.push('labelOverInk')
    placements.push({ ref: a.ref, batchId, resolvedTargets: a.resolvedTargets || (a.target ? [a.target] : []), x: x / 1000, y: y / H, size: 2 * r / 1000, flags })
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
    if (a.judgement === 'correct') {
      const s = 1.55 * r
      marks.push({ ...base, id: randomUUID(), type: 'check', x: x / 1000, y: y / H, size: s / 1000 })
      line([[x - .45 * s, y], [x - .1 * s, y + .38 * s], [x + .55 * s, y - .45 * s]])
      continue
    }
    const d = r * .76
    for (const sign of [-1, 1]) pen([[x - d, y - d * sign], [x + d, y + d * sign]])
    for (const ring of rings || []) {
      // A closed pen path remains editable in v1 clients.
      const points = []
      const curve = v => Math.sign(v) * Math.sqrt(Math.abs(v))
      for (let i = 0; i < 40; i++) {
        const angle = i * Math.PI / 20
        points.push([ring.x + ring.w * (1 + curve(Math.cos(angle))) / 2,
          ring.y + ring.h * (1 + curve(Math.sin(angle))) / 2])
      }
      const width = base.width
      base.width *= .65
      pen([...points, points[0]])
      base.width = width
    }
    if (!note) continue
    const { size, text, rect: b } = note
    ctx.font = '600 ' + size + 'px sans-serif'
    marks.push({ ...base, id: randomUUID(), type: 'text', text, fontSize: size / 1000, x: b.x / 1000, y: b.y / H })
    text.split('\n').forEach((part, index) => {
      const top = b.y + size * 1.25 * index
      ctx.save()
      ctx.strokeStyle = 'rgba(255,255,255,.9)'
      ctx.lineWidth = size * .16
      ctx.strokeText(part, b.x, top)
      ctx.restore()
      ctx.fillText(part, b.x, top)
    })
  }
  ctx.resetTransform()
  return { version: 1, marks }
}

function detail(canvas, p, original, selected) {
  const width = Math.min(selected ? 1200 : 840, Math.ceil(canvas.width * .56))
  const height = Math.min(Math.ceil(width * .45), canvas.height)
  const crop = createCanvas(width, height * 2)
  const w = canvas.width * .56
  const h = Math.min(canvas.height, w * height / width)
  const x = Math.min(canvas.width - w, Math.max(0, canvas.width * p.x - w / 2))
  const y = Math.min(canvas.height - h, Math.max(0, canvas.height * p.y - h / 2))
  crop.getContext('2d').drawImage(original, x, y, w, h, 0, 0, width, height)
  crop.getContext('2d').drawImage(canvas, x, y, w, h, 0, height, width, height)
  return crop.toBuffer('image/jpeg', 90).toString('base64')
}

async function render(input) {
  const images = []
  let canvas, image
  if (input.example) {
    canvas = sample()
    images.push(canvas.toBuffer('image/jpeg', 92).toString('base64'))
  } else {
    image = await loadImage(Buffer.from(input.image, 'base64'))
    if (!image.width || !image.height || image.width * image.height > 40000000) throw Error('Invalid image.')
    if (input.measure && input.crop) {
      const { x, y, width, height } = input.crop
      const w = width * image.width, h = height * image.height
      const scale = Math.min(1, 1800 / Math.max(w, h))
      const part = createCanvas(Math.max(1, Math.round(w * scale)), Math.max(1, Math.round(h * scale)))
      part.getContext('2d').drawImage(image, x * image.width, y * image.height, w, h, 0, 0, part.width, part.height)
      return { width: image.width, height: image.height, images: [part.toBuffer('image/jpeg', 95).toString('base64')] }
    }
    if (input.measure) return { width: image.width, height: image.height,
      signals: require('./coverage.cjs').scan(image), redInk: require('./red-ink.cjs').detect(image) }
    canvas = createCanvas(image.width, image.height)
    canvas.getContext('2d').drawImage(image, 0, 0)
  }
  const answers = input.example ? example : input.answers
  const placements = []
  if (input.preserved?.length) replay(canvas, input.preserved)
  const warnings = input.nativeMarking ? [] : undefined
  const document = annotate(canvas, answers, placements, input.preferred, input.frozen, warnings)
  if (warnings) return { document, images: [], placements, warnings, aspect: canvas.height / canvas.width }
  // Explicit audit details always compare the untouched source with the current preview.
  // The default revision view still compares the previous overlay with the new one.
  if (input.before && !input.detailRefs) {
    const prior = createCanvas(canvas.width, canvas.height)
    prior.getContext('2d').drawImage(image, 0, 0)
    replay(prior, input.before)
    image = prior
  }
  images.push(canvas.toBuffer('image/jpeg', 92).toString('base64'))
  if (!input.example) {
    const risk = p => Number(p.flags.includes('insertion')) * 16 + Number(p.flags.includes('multiple')) * 24 +
      Number(p.flags.includes('expanded')) * 20 + Number(p.flags.includes('circle')) * 2 + Number(p.flags.includes('labelWithRef')) * 4 +
      Number(p.flags.includes('labelOverInk')) * 3 + Number(p.flags.includes('sharedEdge'))
    const details = input.detailRefs
      ? input.detailRefs.map(ref => placements.find(p => p.ref === ref))
      : placements.filter(p => input.before ? !input.frozen.some(f => f.evidence.ref === p.ref) : p.flags.length)
        .sort((a, b) => risk(b) - risk(a)).slice(0, 3)
    for (const p of details) {
      p.detailIndex = images.length
      images.push(detail(canvas, p, image, !!input.detailRefs))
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
