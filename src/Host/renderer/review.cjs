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

// Score the original ink, before adding any marks. Sampling at a fixed
// resolution keeps the work bounded even for large scans.
function inkDensity(canvas) {
  const w = 750
  const h = Math.max(1, Math.min(2400, Math.round(w * canvas.height / canvas.width)))
  const thumb = createCanvas(w, h).getContext('2d')
  thumb.drawImage(canvas, 0, 0, w, h)
  const pixels = thumb.getImageData(0, 0, w, h).data
  return rect => {
    const left = Math.floor(rect.x * w / canvas.width)
    const top = Math.floor(rect.y * h / canvas.height)
    const right = Math.ceil((rect.x + rect.w) * w / canvas.width)
    const bottom = Math.ceil((rect.y + rect.h) * h / canvas.height)
    let ink = 0
    for (let y = top; y < bottom; y++) {
      for (let x = left; x < right; x++) {
        const offset = (y * w + x) * 4
        if (pixels[offset] + pixels[offset + 1] + pixels[offset + 2] < 570) ink++
      }
    }
    return ink / Math.max(1, (right - left) * (bottom - top))
  }
}

function annotate(canvas, answers) {
  const ctx = canvas.getContext('2d')
  const { width: w, height: h } = canvas
  const marks = []
  const occupied = []
  const refs = new Set()
  const overlaps = (a, b) => a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y
  const fits = a => a.x >= 0 && a.y >= 0 && a.x + a.w <= w && a.y + a.h <= h
  const boxes = answers.map(a => {
    const b = { x: a.x * w, y: a.y * h, w: a.width * w, h: a.height * h }
    if (!a.ref.trim() || refs.has(a.ref.trim()) || !fits(b) || b.w < .003 * w || b.h < .003 * h ||
        b.w > .7 * w || b.h > .45 * h) throw Error('Use unique refs and tight, in-bounds answer boxes.')
    refs.add(a.ref.trim())
    if (occupied.some(o => overlaps(o, b))) throw Error('Separate overlapping answer boxes.')
    occupied.push(b)
    return b
  })

  // Reserve every answer and every symbol before placing any text.
  const radius = w * .021
  const gap = w * .005
  const free = rect => fits(rect) && !occupied.some(o => overlaps(o, rect))
  const density = inkDensity(canvas)
  function clearest(choices, penalty) {
    let best
    let score = Infinity
    for (const [index, rect] of choices.entries()) {
      if (!free(rect)) continue
      const value = density(rect) + penalty(index)
      if (value < score) {
        score = value
        best = rect
      }
    }
    return best
  }
  const color = '#d5222b'
  ctx.strokeStyle = ctx.fillStyle = color
  ctx.lineCap = ctx.lineJoin = 'round'
  ctx.lineWidth = w * .005
  const createdAt = new Date().toISOString()
  const pending = []
  for (const [i, a] of answers.entries()) {
    if (a.judgement === 'unclear') continue
    const b = boxes[i]
    const cx = b.x + b.w / 2
    const cy = b.y + b.h / 2
    const candidates = [
      [b.x + b.w + gap + radius, cy], [b.x - gap - radius, cy],
      [cx, b.y + b.h + gap + radius], [cx, b.y - gap - radius]
    ]
    const symbol = clearest(candidates.map(([x, y]) => ({
      x: x - radius, y: y - radius, w: 2 * radius, h: 2 * radius
    })), index => [0, .009, .04, .04][index])
    if (!symbol) throw Error('No space beside answer ' + (i + 1) + '. Tighten its box.')
    occupied.push(symbol)
    const x = symbol.x + radius
    const y = symbol.y + radius
    const batchId = randomUUID()
    const base = { batchId, color, width: .005, createdAt }
    const line = pts => {
      ctx.beginPath()
      ctx.moveTo(...pts[0])
      for (const p of pts.slice(1)) ctx.lineTo(...p)
      ctx.stroke()
    }
    if (a.judgement === 'correct') {
      const s = .033 * w
      marks.push({ ...base, id: randomUUID(), type: 'check', x: x / w, y: y / h, size: .033 })
      line([[x - .45 * s, y], [x - .1 * s, y + .38 * s], [x + .55 * s, y - .45 * s]])
    } else {
      const r = .014 * w
      for (const sign of [-1, 1]) {
        const pts = [[x - r, y - r * sign], [x + r, y + r * sign]]
        marks.push({ ...base, id: randomUUID(), type: 'pen', points: pts.map(([x, y]) => ({ x: x / w, y: y / h })) })
        line(pts)
      }
      pending.push({ a, base, x, y, i })
    }
  }

  ctx.textBaseline = 'top'
  for (const { a, base, x, y, i } of pending) {
    const size = .021 * w
    ctx.font = '600 ' + size + 'px sans-serif'
    const text = a.hint.trim()
    const tw = Math.max(ctx.measureText(text).width, [...text].length * size) + size * .45
    const th = size * 1.48
    const choices = []
    if (a.hintX != null) {
      if (Math.abs(a.hintX * w - x) > tw + .2 * w || Math.abs(a.hintY * h - y) > .22 * w)
        throw Error('Keep the hint near its X.')
      choices.push([a.hintX * w, a.hintY * h])
    } else {
      for (const dy of [0, 1.4, -1.4, 2.6, -2.6, 3.8, -3.8]) {
        for (const left of [x + radius + gap, x - radius - gap - tw, x - tw / 2, x + 3 * radius, x - 3 * radius - tw])
          choices.push([Math.max(0, Math.min(w - tw, left)), y + (dy - .5) * th])
      }
    }
    const rect = clearest(choices.map(([x, y]) => ({ x, y, w: tw, h: th })),
      index => Math.ceil(Math.floor(index / 5) / 2) * .014 + (index % 5) * .002)
    if (!rect) throw Error('Shorten or reposition hint ' + (i + 1) + '.')
    occupied.push(rect)
    marks.push({ ...base, id: randomUUID(), type: 'text', text, fontSize: .021, x: rect.x / w, y: rect.y / h })
    ctx.fillText(text, rect.x, rect.y)
  }
  return { version: 1, marks }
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
    canvas = createCanvas(image.width, image.height)
    canvas.getContext('2d').drawImage(image, 0, 0)
  }
  const answers = input.example ? example : input.answers
  const document = annotate(canvas, answers)
  images.push(canvas.toBuffer('image/jpeg', 92).toString('base64'))
  return { document, images, example: input.example ? example : undefined }
}

async function run(input) {
  let result
  try { result = await render(input) }
  catch (error) { result = { error: error.message } }
  process.stdout.write(JSON.stringify(result))
}

module.exports = { run, render, annotate }
