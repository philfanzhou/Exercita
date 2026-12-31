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

function regions(answers, H, warnings) {
  const refs = new Set()
  const box = a => ({ x: a.x * W, y: a.y * H, w: a.width * W, h: a.height * H })
  const rows = answers.flatMap(a => {
    const b = box(a)
    // Mirror the prepared response rule, including tall tables in landscape crops.
    const tallCrop = a.height > .45 && (a.width > .45 || a.height > .85 || b.h > .45 * W)
    if (!a.ref.trim() || refs.has(a.ref) || !fits(b, H) || b.w <= 0 || b.h <= 0 ||
        (!warnings && (b.w < 3 || b.h < .003 * H || tallCrop))) throw Error('Use unique refs and tight, in-bounds answer boxes.')
    refs.add(a.ref)
    if (warnings && (b.w < 3 || b.h < .003 * H || tallCrop))
      warnings.push({ code: 'UNUSUAL_EXTENT', answerRef: a.ref })
    const locations = a.resolvedTargets || (a.target ? [a.target] : [])
    if (!locations.length) return [{ a, t: b }]
    return locations.map((location, index) => {
      const t = box(location)
      const spec = a.targets?.[index] || a
      const insertion = !!spec.anchor || a.targetKind === 'insertion'
      const slack = a.expanded ? 2.01 : .01
      if (!fits(t, H) || t.w <= 0 || t.h <= 0 || (!spec.anchor &&
          (t.x < b.x - slack || t.y < b.y - slack || right(t) > right(b) + slack || bottom(t) > bottom(b) + slack)))
        throw Error('Keep target inside answer ' + a.ref + '.')
      const pad = Math.min(insertion ? 1 : 4, t.w * .15, t.h * .2)
      const ring = { x: Math.max(0, t.x - pad), y: Math.max(0, t.y - pad),
        w: Math.min(W, right(t) + pad) - Math.max(0, t.x - pad),
        h: Math.min(H, bottom(t) + pad) - Math.max(0, t.y - pad) }
      // Reserve the neighbors of a gap, not all ink on the page.
      const guard = insertion ? { x: t.x - 18, y: t.y, w: t.w + 36, h: t.h } : null
      return { a, t, ring, index, insertion, guard, anchor: spec.anchor && box(spec.anchor), relation: spec.relation }
    })
  }).sort((a, b) => a.t.y - b.t.y || a.t.x - b.t.x)
  for (const item of rows) {
    for (const row of rows) {
      if (row === item) continue
      // Reduce padding rather than drawing through a neighboring target.
      if (item.ring && overlaps(item.ring, row.ring || row.t)) {
        item.ring = item.t
        if (row.ring) row.ring = row.t
      }
      if (!overlaps(item.t, row.t)) continue
      const a = item.t, b = row.t
      // Independent crops of consecutive lines can share a thin strip of
      // whitespace. Both boxes remain fully reserved, including that strip.
      const dx = Math.min(right(a), right(b)) - Math.max(a.x, b.x)
      const dy = Math.min(bottom(a), bottom(b)) - Math.max(a.y, b.y)
      if ((dx > Math.min(4, Math.min(a.w, b.w) * .12) &&
           dy > Math.min(4, Math.min(a.h, b.h) * .12)) ||
          item.ring || row.ring) {
        if (!warnings) throw Error('Separate overlapping answer boxes: ' + item.a.ref + ', ' + row.a.ref + '.')
        if (rows.indexOf(item) < rows.indexOf(row) && warnings.length < 300)
          warnings.push({ code: 'OVERLAP', answerRef: item.a.ref, conflictingRef: row.a.ref,
            intersection: { x: Math.max(a.x, b.x) / W, y: Math.max(a.y, b.y) / H, width: dx / W, height: dy / H } })
      }
      item.sharedEdge = true
    }
  }
  for (const row of rows.filter(r => r.index === 0)) {
    row.rings = rows.filter(r => r.a === row.a).sort((u, v) => u.index - v.index).map(r => r.ring)
  }
  return rows
}

// Only the erroneous fragment needs a ring. A sentence can contain several
// errors with overlapping context, each with its own distinct target.
function alternatives(item, rows, H, ink) {
  const { a, t, ring } = item
  const blank = a.judgement === 'missing'
  const check = a.judgement === 'correct'
  const options = []
  const edge = ring || t
  const radius = Math.min(item.insertion ? 8 : check ? 10 : 11, blank ? t.w / 2 : Infinity, Math.max(5, t.h * (check ? .40 : .46)))
  const others = rows.filter(o => o !== item)
  function add(x, y, r, cost) {
    const rect = square(x, y, r)
    if (!fits(rect, H) || others.some(o => overlaps(rect, o.ring || o.t))) return
    if (rows.some(o => o.anchor && overlaps(rect, o.anchor))) return
    if (!ring && others.some(o => distance(rect, o.t) + 1 < distance(rect, t))) return
    const density = ink(rect)
    options.push({ rect, density, score: density * .28 + cost + (radius - r) * .018 })
  }
  for (const r of new Set([radius, Math.min(radius, 7), Math.min(radius, 5)])) {
    if (r < 3) continue
    if (blank) {
      add(midX(t), midY(t), r, 0)
      continue
    }
    if (item.insertion) {
      // A lateral cross would strike through the correct word or operator.
      const below = item.relation === 'below'
      for (const dx of [0, -9, 9, -18, 18]) {
        for (const gap of [2, 8, 14]) {
          const penalty = Math.abs(dx) * .014 + (gap - 2) * .009
          add(midX(edge) + dx, edge.y - gap - r, r, penalty + (below ? .18 : 0))
          add(midX(edge) + dx, bottom(edge) + gap + r, r, penalty + (below ? 0 : .045))
        }
      }
      continue
    }
    for (const dy of [0, -Math.min(4, t.h * .25), Math.min(4, t.h * .25)]) {
      const y = midY(t) + dy
      add(right(edge) + 2 + r, y, r, Math.abs(dy) * .008)
      add(edge.x - 2 - r, y, r, .012 + Math.abs(dy) * .008)
    }
    if (ring) {
      // The closed ring owns the target even if both neighbors are handwritten.
      for (const x of [midX(edge), right(edge) - r, edge.x + r]) {
        add(x, edge.y - 2 - r, r, .06)
        add(x, bottom(edge) + 2 + r, r, .065)
      }
    }
  }
  // A check may touch its own answer if both gutters are occupied. Keep its
  // entire footprint inside the box and prefer every safe external position.
  if (check) {
    const r = Math.min(5, t.w / 2, t.h / 2)
    if (r >= 3) {
      add(right(t) - r, midY(t), r, 1)
      add(t.x + r, midY(t), r, 1.01)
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
  const empty = order.filter(row => !row.options.length)
  if (empty.length) throw Error('No safe mark for ' + empty.map(row => row.a.ref).join(', ') + '. Check target boxes.')
  function place(index) {
    if (index === order.length) return true
    const row = order[index]
    for (const opt of row.options) {
      if (--budget < 0) return false
      if (occupied.some(b => overlaps(opt.rect, b))) continue
      const count = occupied.length
      occupied.push(opt.rect)
      row.symbol = opt
      if (place(index + 1)) return true
      occupied.length = count
    }
    failed ??= row.a.ref
    return false
  }
  if (!place(0)) throw Error('No safe mark for ' + (failed ?? order[0].a.ref) + '. Refine its answer or target.')
}

// Wrap at a natural break where possible. Only insert a newline, so the
// published text remains verifiable against the approved teaching hint.
function lines(str, width, limit) {
  if (width(str) <= limit) return [str]
  let best, score = Infinity
  // Prefer a break between terms over splitting a formula such as Ca(OH)₂.
  // Keep a soft penalty so an unusually long term can still fit the page.
  const term = /[a-z0-9₀-₉⁰¹²³⁴-⁹⁺⁻()↑↓]/i
  const chars = Array.from(str)
  for (let i = 1; i < chars.length; i++) {
    const pair = [chars.slice(0, i).join(''), chars.slice(i).join('')]
    const longest = Math.max(...pair.map(width))
    const cost = longest + (term.test(chars[i - 1]) && term.test(chars[i]) ? 180 : 0)
      - (/[，。；、, ]/.test(chars[i - 1]) ? 60 : 0)
    if (longest <= 975 && cost < score) { score = cost; best = pair }
  }
  return best || [str]
}

function label(item, ctx, occupied, H, ink, crosses) {
  const { a, symbol: { rect: s } } = item
  const x = midX(s), y = midY(s)
  let best
  for (const size of [19, 16]) {
    ctx.font = '600 ' + size + 'px sans-serif'
    const width = str => Math.max(ctx.measureText(str).width, Array.from(str).reduce((n, c) =>
      n + (c.charCodeAt(0) < 128 ? .59 : 1), 0) * size) + size * .55
    function format(str) {
      const parts = lines(str, width, 355)
      return { text: parts.join('\n'), w: Math.max(...parts.map(width)), h: size * (parts.length * 1.25 + .12) }
    }
    const local = format(a.hint.trim())
    const tagged = format(a.ref + ' ' + a.hint.trim())
    function tryAt(left, top, manual = false) {
      const b = { x: left, y: top, w: local.w, h: local.h }
      const dx = Math.max(0, left - x, x - right(b))
      const dy = Math.abs(midY(b) - y)
      const remote = dy > 39 || dx > 80 || (dy > 23 && dx > 40) ||
        crosses.some(other => other !== item && distance(b, other.symbol.rect) <= distance(b, s) + 5)
      if (dy > 16 && crosses.some(other => other !== item &&
        Math.abs(midY(other.symbol.rect) - midY(b)) < Math.min(dy, size) &&
        Math.abs(midX(other.symbol.rect) - x) < 240 && distance(other.symbol.rect, b) < 360)) return
      const spec = remote ? tagged : local
      if (remote) {
        b.w = spec.w
        b.h = spec.h
        b.x = clamp(left, 3, W - b.w - 3)
      }
      if (!fits(b, H) || occupied.some(o => overlaps(b, o))) return
      const density = ink(b)
      // A shadow or printed stem is never grounds to reject a page.
      const score = (dx + dy * 1.45) / 450 + Math.min(.24, density * 1.4) +
        (remote ? .21 : 0) + (19 - size) * .033 - (manual ? .45 : 0)
      if (!best || score < best.score)
        best = { rect: b, score, size, text: spec.text, remote, density }
    }
    if (a.hintX != null) tryAt(a.hintX * W, a.hintY * H, true)
    for (let delta = 0; delta <= Math.min(500, H); delta += 8) {
      if (best && best.score < delta * 1.45 / 450) break
      for (const dy of delta ? [delta, -delta] : [0]) {
        const top = y + dy - local.h / 2
        for (const start of [right(s) + 4, s.x - local.w - 4, x - local.w / 2]) {
          for (const shift of [0, 22, -22, 60, -60, 124, -124, 225, -225]) {
            tryAt(clamp(start + shift, 3, W - local.w - 3), top)
          }
        }
      }
    }
    if (best) break
  }
  return best
}

// Native marking can persist the logical response even if no safe symbol
// fits. Keep the old preview contract strict and preserve frozen batches.
function bestEffort(active, blocks, H, ctx, ink, warnings) {
  const occupied = [...blocks]
  const placed = []
  const errors = active.filter(row => row.a.judgement !== 'correct')
  for (const row of [...errors, ...active.filter(row => row.a.judgement === 'correct')]) {
    const clear = b => occupied.every(other => !overlaps(b, other))
    let symbol = row.options.find(o => clear(o.rect))
    if (!symbol) {
      const t = row.t
      const x = midX(t), y = midY(t)
      const centers = row.a.judgement === 'missing' ? [[x, y]]
        : row.insertion ? [[x, t.y - 6], [x, bottom(t) + 6]]
          : [[right(t) + 6, y], [t.x - 6, y], [x, y], [right(t) - 5, y], [t.x + 5, y]]
      const candidates = centers.map(([cx, cy]) => square(cx, cy, 4)).filter(b => fits(b, H))
      const rect = candidates.find(clear)
      if (rect) symbol = { rect, density: ink(rect) }
    }
    if (!symbol) {
      warnings.push({ code: 'MARK_OMITTED', answerRef: row.a.ref })
      continue
    }
    row.symbol = symbol
    row.relaxed = true
    warnings.push({ code: 'RELAXED_LAYOUT', answerRef: row.a.ref })
    occupied.push(symbol.rect)
    placed.push(row)
  }
  const crosses = placed.filter(row => row.a.judgement !== 'correct')
  for (const row of crosses) {
    row.note = label(row, ctx, [...occupied, ...(row.rings || [])], H, ink, crosses)
    if (row.note) occupied.push(row.note.rect)
    else warnings.push({ code: 'NOTE_OMITTED', answerRef: row.a.ref })
  }
  return { active: placed, H }
}

function layout(canvas, answers, preferred, fixed = new Set(), blocks = [], warnings) {
  const H = canvas.height * W / canvas.width
  const ctx = canvas.getContext('2d')
  const rows = regions(answers, H, warnings)
  const ink = inkMap(canvas, H)
  const active = rows.filter(row => !row.index && !fixed.has(row.a.ref) && row.a.judgement !== 'unclear')
  const checks = active.filter(row => row.a.judgement === 'correct')
  const errors = active.filter(row => row.a.judgement !== 'correct')
  const occupied = [...blocks]
  if (active.some(row => (row.rings || []).some(ring => blocks.some(b => overlaps(ring, b))))) {
    if (!warnings) throw Error('A changed circle overlaps frozen marks. Adjust the target or explicitly replace this page.')
    for (const row of active.filter(r => r.rings?.some(t => blocks.some(b => overlaps(t, b)))))
      warnings.push({ code: 'FROZEN_OVERLAP', answerRef: row.a.ref })
  }
  for (const row of active) {
    row.options = alternatives(row, rows, H, ink)
    const old = preferred.find(p => p.ref === row.a.ref)
    if (old) {
      const same = o => Math.abs(midX(o.rect) / W - old.x) < 1e-6 &&
        Math.abs(midY(o.rect) / H - old.y) < 1e-6 && Math.abs(o.rect.w / W - old.size) < 1e-6
      row.options.sort((a, b) => Number(same(b)) - Number(same(a)))
    }
  }
  try {
    return arrangePage()
  } catch (error) {
    if (!warnings || !/^No (safe mark|room for hints)/.test(error.message)) throw error
    return bestEffort(active, blocks, H, ctx, ink, warnings)
  }

  function arrangePage() {
    reserve(active, occupied)
    const anchors = blocks.length + errors.length
    const backup = occupied.splice(anchors)
    const saved = checks.map(row => row.symbol)
    occupied.push(...rows.filter(row => row.a.judgement !== 'correct').map(row => row.ring || row.t))
    // Labels outrank checks. If moving checks cannot work, retry with their
    // original slots protected. Neither pass can displace a cross.
    const order = [...errors].sort((a, b) =>
      Number(b.a.hintX != null) - Number(a.a.hintX != null) || b.a.hint.length - a.a.hint.length)
    function notes(blocks) {
      for (const row of order) row.note = null
      const failures = []
      for (const row of order) {
        row.note = label(row, ctx, blocks, H, ink, errors)
        if (row.note) blocks.push(row.note.rect)
        else failures.push(row.a.ref)
      }
      if (failures.length) throw Error('No room for hints near ' + failures.join(', ') + '. Shorten these hints.')
    }
    const guards = rows.flatMap(r => [r.guard, r.anchor]).filter(Boolean)
    function arrange(base) {
      const blocks = [...base, ...guards]
      try { notes(blocks) } catch (error) {
        if (!guards.length || !error.message.startsWith('No room')) throw error
        notes(base)
        return base
      }
      return blocks
    }
    const arranged = arrange([...occupied])
    try { reserve(checks, arranged) } catch {
      checks.forEach((row, i) => { row.symbol = saved[i] })
      arrange([...occupied, ...backup])
    }
    return { active, H }
  }
}

module.exports = { layout }
