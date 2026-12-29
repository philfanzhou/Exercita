'use strict'

const { createCanvas } = require('@napi-rs/canvas')

// Use one coordinate system for distances even when photos have different aspect ratios.
const W = 1000
const right = b => b.x + b.w
const bottom = b => b.y + b.h
const midX = b => b.x + b.w / 2
const midY = b => b.y + b.h / 2
const overlaps = (a, b) => a.x < right(b) - .01 && right(a) > b.x + .01 &&
  a.y < bottom(b) - .01 && bottom(a) > b.y + .01
const fits = (b, h) => b.x >= 0 && b.y >= 0 && right(b) <= W + 1e-6 && bottom(b) <= h + 1e-6
const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v))
const square = (x, y, r) => ({ x: x - r, y: y - r, w: r * 2, h: r * 2 })
const distance = (a, b) => Math.hypot(Math.max(0, a.x - right(b), b.x - right(a)),
  Math.max(0, a.y - bottom(b), b.y - bottom(a)))
const byScore = (a, b) => a.score - b.score

// Integral ink map makes each whitespace query constant time, including the label search.
function inkMap(canvas, H) {
  const h = clamp(Math.round(H), 1, 3000)
  const ctx = createCanvas(W, h).getContext('2d')
  ctx.drawImage(canvas, 0, 0, W, h)
  const pixels = ctx.getImageData(0, 0, W, h).data
  const stride = W + 1
  const sums = new Uint32Array((h + 1) * stride)
  for (let y = 0; y < h; ++y) {
    let row = 0
    for (let x = 0; x < W; ++x) {
      const p = (y * W + x) * 4
      if (pixels[p] + pixels[p + 1] + pixels[p + 2] < 570) ++row
      sums[(y + 1) * stride + x + 1] = sums[y * stride + x + 1] + row
    }
  }
  return b => {
    const x = Math.max(0, Math.floor(b.x)), xx = Math.min(W, Math.ceil(right(b)))
    const y = Math.max(0, Math.floor(b.y * h / H)), yy = Math.min(h, Math.ceil(bottom(b) * h / H))
    return (sums[yy * stride + xx] - sums[yy * stride + x] - sums[y * stride + xx] + sums[y * stride + x]) /
      Math.max(1, (xx - x) * (yy - y))
  }
}

function regions(answers, H) {
  const refs = new Set()
  const box = a => ({ x: a.x * W, y: a.y * H, w: a.width * W, h: a.height * H })
  const rows = answers.map(a => {
    const b = box(a)
    if (!a.ref.trim() || refs.has(a.ref) || !fits(b, H) || b.w < 3 || b.h < .003 * H ||
        b.w > 700 || b.h > .45 * H) throw Error('Use unique refs and tight, in-bounds answer boxes.')
    refs.add(a.ref)
    const t = a.target ? box(a.target) : b
    if (a.target && (t.w <= 0 || t.h <= 0 || t.x < b.x - .01 || t.y < b.y - .01 ||
        right(t) > right(b) + .01 || bottom(t) > bottom(b) + .01))
      throw Error('Keep target inside answer ' + a.ref + '.')
    return { a, b, t }
  }).sort((a, b) => a.b.y - b.b.y || a.b.x - b.b.x)
  for (const item of rows) {
    for (const row of rows) {
      if (row === item || !overlaps(item.b, row.b)) continue
      const a = item.b, b = row.b
      // Independent crops of consecutive lines can share a thin strip of
      // whitespace. Both boxes remain fully reserved, including that strip.
      const dx = Math.min(right(a), right(b)) - Math.max(a.x, b.x)
      const dy = Math.min(bottom(a), bottom(b)) - Math.max(a.y, b.y)
      if ((dx > Math.min(4, Math.min(a.w, b.w) * .12) &&
           dy > Math.min(4, Math.min(a.h, b.h) * .12)) ||
          (item.a.target && overlaps(item.t, b)))
        throw Error('Separate overlapping answer boxes: ' + item.a.ref + ', ' + row.a.ref + '.')
      item.sharedEdge = true
    }
  }
  return rows
}

// Thin blanks, single characters and consecutive rows need smaller symbols.
// Never jump up/down to find whitespace for a whole answer.
function alternatives(item, rows, H, ink) {
  const { a, b, t } = item
  const blank = a.judgement === 'missing'
  const check = a.judgement === 'correct'
  let pitch = Infinity
  for (const row of rows) {
    if (row === item || row.b.x > right(t) + 32 || right(row.b) < t.x - 32) continue
    if (row.b.y >= bottom(t) - .01 || bottom(row.b) <= t.y + .01)
      pitch = Math.min(pitch, Math.abs(midY(row.b) - midY(t)))
  }
  const limit = Math.min(blank ? b.w / 2 : 19, Math.min(pitch * .49, Math.max(8, pitch * .36)), check ? 16 : 18)
  const radius = Math.min(limit, Math.max(11, (a.target ? Math.min(b.h, t.h + 12) : t.h) * .49))
  const options = []
  function add(x, y, r, penalty, leader) {
    const rect = square(x, y, r)
    if (!fits(rect, H) || rows.some(o => (o !== item || (!blank && !leader)) && overlaps(rect, o.b))) return
    // Never let a symbol point more naturally at the adjacent answer.
    if (rows.some(o => o !== item && distance(rect, o.b) + 1 < distance(rect, t))) return
    if (!leader && (y < t.y || y > bottom(t))) return
    if (leader && rows.some(o => o !== item && overlaps(leader.bounds, o.b))) return
    const density = ink(rect)
    if (leader && (density > .055 || overlaps(rect, t))) return
    const score = density + penalty + (radius - r) * .011
    options.push({ rect, score, leader, density })
  }
  for (const r of new Set([radius, Math.min(radius, 12), Math.min(radius, 9)])) {
    if (r < 8) continue
    if (blank) {
      add(midX(b), midY(b), r, 0)
      continue
    }
    for (const dy of [0, -Math.min(4, t.h * .15), Math.min(4, t.h * .15)]) {
      const y = midY(t) + dy
      const shift = Math.abs(dy) * .006
      if (right(b) - right(t) <= r) add(right(b) + 3 + r, y, r, shift)
      if (t.x - b.x <= r) add(b.x - 3 - r, y, r, .014 + shift)
    }
    // Interior typo: keep ink intact. A short, explicit pointer must terminate
    // at the target edge. Never put an unconnected cross on a different row.
    if (!a.target) continue
    for (const sign of [-1, 1]) {
      // A short sideways pointer can use verified white space inside a
      // large answer box (e.g. beside a condition above an equation).
      const endX = sign < 0 ? t.x : right(t)
      for (const offset of [0, -4, 4]) {
        const y = midY(t) + offset
        if (y < t.y || y > bottom(t)) continue
        for (const gap of [4, 11, 18]) {
          const x = endX + sign * (gap + r)
          const startX = x - sign * r * .45
          const bounds = { x: Math.min(startX, endX), y: y - 1.5, w: Math.abs(startX - endX), h: 3 }
          if (ink(bounds) < .045 && ink(square(x, y, r)) < .008)
            add(x, y, r, .08 + gap * .002, { points: [[startX, y], [endX, y]], bounds })
        }
      }
      const endY = sign < 0 ? t.y : bottom(t)
      const edge = sign < 0 ? b.y : bottom(b)
      const y = edge + sign * (r + 2)
      if (Math.abs(y - endY) > 42 || Math.abs(y - midY(t)) > pitch / 2) continue
      const x = midX(t)
      const startY = y - sign * r * .45
      const bounds = { x: x - 2, y: Math.min(startY, endY), w: 4, h: Math.abs(startY - endY) }
      if (ink(bounds) > .2) continue
      add(x, y, r, .16, { points: [[x, startY], [x, endY]], bounds })
    }
  }
  return options.sort(byScore)
}

function reserve(items, occupied) {
  // Most constrained first. Retry nearby choices with bounded backtracking.
  const order = [...items].sort((a, b) =>
    Number(a.a.judgement === 'correct') - Number(b.a.judgement === 'correct') ||
    a.options.length - b.options.length)
  let budget = 6000
  let failed
  const empty = order.find(row => !row.options.length)
  if (empty) throw Error('No safe mark for ' + empty.a.ref + '. Refine its answer or target.')
  function place(index) {
    if (index === order.length) return true
    const row = order[index]
    for (const opt of row.options) {
      if (--budget < 0) return false
      if (occupied.some(b => overlaps(opt.rect, b) || (opt.leader && overlaps(opt.leader.bounds, b)))) continue
      const count = occupied.length
      occupied.push(opt.rect)
      if (opt.leader) occupied.push(opt.leader.bounds)
      row.symbol = opt
      if (place(index + 1)) return true
      occupied.length = count
    }
    failed ??= row.a.ref
    return false
  }
  if (!place(0)) throw Error('No safe mark for ' + (failed ?? order[0].a.ref) + '. Refine its answer or target.')
}

function label(item, ctx, occupied, H, ink, crosses) {
  const { a, symbol: { rect: s } } = item
  const x = midX(s), y = midY(s)
  const text = a.hint.trim()
  let best
  for (const size of [21, 18]) {
    ctx.font = '600 ' + size + 'px sans-serif'
    const height = size * 1.38
    function width(str) {
      return Math.max(ctx.measureText(str).width, Array.from(str).reduce((n, c) =>
        n + (c.charCodeAt(0) < 128 ? .66 : 1), 0) * size) + size * .55
    }
    const short = width(text)
    const prefix = a.ref + ' '
    const long = width(prefix + text)
    function tryAt(left, top, manual = false) {
      const b = { x: left, y: top, w: short, h: height }
      const dx = Math.max(0, left - x, x - right(b))
      const dy = Math.abs(midY(b) - y)
      const cost = dx + dy * 1.6
      if (best && best.score < cost / 1500) return
      const remote = !manual && (dy > 28 || dx > 90 || (dy > 20 && dx > 45) ||
        crosses.some(other => other !== item && distance(b, other.symbol.rect) <= distance(b, s) + 6))
      if (remote) {
        b.w = long
        if (b.x < x) b.x -= long - short
      }
      if (!fits(b, H) || occupied.some(o => overlaps(b, o))) return
      if (!manual && dy > 16 && crosses.some(other => other !== item &&
        Math.abs(midY(other.symbol.rect) - midY(b)) < dy &&
        Math.abs(midY(other.symbol.rect) - midY(b)) < height &&
        Math.abs(midX(other.symbol.rect) - x) < 240 && distance(other.symbol.rect, b) < 360)) return
      // Don't reverse the reading order of stacked labels in one column.
      if (!manual && crosses.some(other => other.note && other !== item &&
        Math.abs(midY(other.symbol.rect) - y) > 18 &&
        Math.abs(midX(other.symbol.rect) - x) < 170 &&
        b.x < right(other.note.rect) && right(b) > other.note.rect.x &&
        (midY(other.symbol.rect) - y) * (midY(other.note.rect) - midY(b)) < 0)) return
      const density = ink(b)
      const margin = ink({ x: b.x - 3, y: b.y - 4, w: b.w + 6, h: b.h + 8 })
      const score = cost / 1500 + density * 7 + margin * 2.7 + Math.min(dy, 55) / 1050 + (remote ? .034 : 0) + (21 - size) * .012
      if (!best || score < best.score)
        best = { rect: b, score, size, text: remote ? prefix + text : text, remote, density }
    }
    if (a.hintX != null) {
      if (Math.abs(a.hintX * W - x) > short + 200 || Math.abs(a.hintY * H - y) > 220)
        throw Error('Keep the hint near its X.')
      tryAt(a.hintX * W, a.hintY * H, true)
      break
    }
    for (let delta = 0; delta <= 240; delta += 8) {
      for (const dy of delta ? [delta, -delta] : [0]) {
        const top = y + dy - height / 2
        for (const start of [right(s) + 5, s.x - short - 5, x - short / 2]) {
          for (const shift of [0, 24, -24, 56, -56, 104, -104, 164, -164, 228, -228])
            tryAt(clamp(start + shift, 4, W - short - 4), top)
        }
      }
      if (best && best.score < delta * 1.6 / 1500) break
    }
  }
  if (!best) throw Error('Shorten or reposition hint ' + a.ref + '.')
  return best
}

function layout(canvas, answers, preferred) {
  const H = canvas.height * W / canvas.width
  const ctx = canvas.getContext('2d')
  const rows = regions(answers, H)
  const ink = inkMap(canvas, H)
  const active = rows.filter(row => row.a.judgement !== 'unclear')
  const checks = active.filter(row => row.a.judgement === 'correct')
  const errors = active.filter(row => row.a.judgement !== 'correct')
  const occupied = []
  for (const row of active) {
    row.options = alternatives(row, rows, H, ink)
    const old = preferred.find(p => p.ref === row.a.ref)
    if (old) {
      const same = o => Math.abs(midX(o.rect) / W - old.x) < 1e-6 &&
        Math.abs(midY(o.rect) / H - old.y) < 1e-6 && Math.abs(o.rect.w / W - old.size) < 1e-6
      row.options.sort((a, b) => Number(same(b)) - Number(same(a)))
    }
  }
  reserve(active, occupied)
  const anchors = errors.reduce((n, row) => n + (row.symbol.leader ? 2 : 1), 0)
  const backup = occupied.splice(anchors)
  const saved = checks.map(row => row.symbol)
  occupied.push(...rows.map(row => row.b))
  // Labels outrank checks. If moving checks cannot work, retry with their
  // original slots protected. Neither pass can displace a cross.
  const order = [...errors].sort((a, b) =>
    Number(b.a.hintX != null) - Number(a.a.hintX != null) || b.a.hint.length - a.a.hint.length)
  function notes(blocks) {
    for (const row of order) row.note = null
    for (const row of order) {
      row.note = label(row, ctx, blocks, H, ink, errors)
      blocks.push(row.note.rect)
    }
  }
  const blocks = [...occupied]
  notes(blocks)
  try { reserve(checks, blocks) } catch {
    checks.forEach((row, i) => { row.symbol = saved[i] })
    notes([...occupied, ...backup])
  }
  return { active, H }
}

module.exports = { layout }
