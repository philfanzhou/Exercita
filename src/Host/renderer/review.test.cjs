const { test } = require('node:test')
const assert = require('node:assert/strict')
const { render } = require('./review.cjs')

test('independent repeated rows require aligned columns and never imply answers', () => {
  const { createCanvas } = require('@napi-rs/canvas')
  const { scan } = require('./coverage.cjs')
  const image = createCanvas(860, 1000)
  const ctx = image.getContext('2d')
  ctx.fillStyle = 'white'
  ctx.fillRect(0, 0, 860, 1000)
  assert.deepEqual(scan(image), [])
  ctx.fillStyle = 'black'
  for (const x of [120, 300, 490]) {
    for(let y = 500; y < 800; y += 30) ctx.fillRect(x, y, 22, 16)
  }
  const rows = scan(image).find(a => a.kind === 'rows')
  assert.ok(rows && rows.box.y < .5 && rows.rows.length >= 8)
})

test('shows original and overlay with an editable check and a two-stroke red X plus short hint', async () => {
  const { document, images } = await render({ example: true })
  assert.equal(images.length, 2)
  assert.notEqual(images[0], images[1])
  assert.equal(document.version, 1)
  const [check, a, b, circle, hint] = document.marks
  assert.deepEqual(document.marks.map(m => m.type), ['check', 'pen', 'pen', 'pen', 'text'])
  assert.equal(check.text, undefined)
  assert.equal(circle.batchId, b.batchId)
  assert.deepEqual(circle.points[0], circle.points.at(-1))
  assert.equal(a.color, '#d5222b')
  assert.equal(a.batchId, b.batchId)
  assert.equal(hint.batchId, b.batchId)
  assert.notEqual(check.batchId, a.batchId)
  assert.equal(a.points[0].y, b.points[1].y)
  assert.equal(a.points[1].y, b.points[0].y)
  assert.ok(a.points[0].x < a.points[1].x && a.points[0].y > a.points[1].y)
})

test('protects adjacent answers and does not mark unclear answers', async () => {
  const { images, example } = await render({ example: true })
  const image = images[0]
  const [a, b] = example
  const unclear = { ...a, judgement: 'unclear' }
  const { document } = await render({ image, answers: [unclear] })
  assert.equal(document.marks.length, 0)
  await assert.rejects(render({ image, answers: [a, { ...a, ref: 'different' }] }), /overlap/)
  const fallback = await render({ image, answers: [{ ...b, hintX: b.x, hintY: b.y }] })
  assert.notEqual(fallback.document.marks.at(-1).x, b.x)
  const edge = await render({ image, answers: [{ ...a, x: .92 }] })
  assert.ok(edge.document.marks[0].x < .92)
})

test('manual batches remain visible in the preview without becoming machine evidence', async () => {
  const sample = await render({ example: true })
  const input = { image: sample.images[0], answers: [] }
  const blank = await render(input)
  const mixed = await render({ ...input, preserved: sample.document.marks })
  assert.notDeepEqual(mixed.images[0], blank.images[0])
  assert.equal(mixed.document.marks.length, 0)
})

test('moves an X away from dense ink beside the answer', () => {
  const { createCanvas } = require('@napi-rs/canvas')
  const { annotate } = require('./review.cjs')
  const canvas = createCanvas(1000, 1000)
  const ctx = canvas.getContext('2d')
  ctx.fillStyle = 'white'
  ctx.fillRect(0, 0, 1000, 1000)
  ctx.fillStyle = 'black'
  ctx.fillRect(500, 400, 80, 100)
  const answer = { ref: '2', judgement: 'wrong', x: .4, y: .4, width: .1, height: .1, hint: 'Units' }
  const { marks } = annotate(canvas, [answer])
  assert.ok(marks[0].points.every(point => point.x < .4))
})

function sheet(width = 1000, height = 1500) {
  const { createCanvas } = require('@napi-rs/canvas')
  const canvas = createCanvas(width, height)
  const ctx = canvas.getContext('2d')
  ctx.fillStyle = 'white'
  ctx.fillRect(0, 0, width, height)
  return canvas
}

function plan(answers, canvas = sheet()) {
  const placements = []
  const { marks } = require('./review.cjs').annotate(canvas, answers, placements)
  return { placements, marks }
}

test('red strokes near dark ink return normalized risk hints, never new coverage rows', async () => {
  const page = sheet(960, 960)
  const ctx = page.getContext('2d')
  ctx.fillStyle = 'black'
  ctx.fillRect(400, 240, 4, 18)
  ctx.fillStyle = '#cc2622'
  ctx.fillRect(404, 248, 18, 3)
  ctx.fillRect(710, 100, 32, 5) // isolated, not near writing
  ctx.fillRect(405, 241, 1, 1) // subthreshold noise
  const result = await render({ image: page.toBuffer('image/png').toString('base64'), measure: true })
  assert.deepEqual(result.signals, [])
  assert.equal(result.redInk.length, 1)
  const [box] = result.redInk
  assert.ok(box.x <= 400 / 960 && box.x + box.width >= 422 / 960)
  assert.ok(box.y <= 248 / 960 && box.y + box.height >= 251 / 960)
  const { detect } = require('./red-ink.cjs')
  assert.deepEqual(detect(sheet()), [])
  for (let i = 0; i < 100; i++) {
    const x = (i % 10) * 90, y = Math.floor(i / 10) * 90
    ctx.fillStyle = 'black'
    ctx.fillRect(x, y, 4, 6)
    ctx.fillStyle = 'red'
    ctx.fillRect(x + 4, y, 5, 6)
  }
  const many = detect(page)
  assert.equal(many.length, 64)
  assert.ok(many.every(b => b.x >= 0 && b.y >= 0 && b.x + b.width <= 1 && b.y + b.height <= 1))
})

test('requested audit details pair the unmarked original with the current overlay even on revisions', async () => {
  const { images, example } = await render({ example: true })
  const image = images[0]
  const args = { image, answers: example, detailRefs: example.map(e => e.ref).reverse() }
  const preview = await render(args)
  const prior = await render({ ...args, before: preview.document.marks, frozen: [] })
  assert.equal(prior.images.length, 3)
  assert.deepEqual(prior.images, preview.images)
  assert.equal(prior.placements.find(p => p.ref === example[1].ref).detailIndex, 1)
  assert.equal(prior.placements.find(p => p.ref === example[0].ref).detailIndex, 2)
  assert.equal((await render({ ...args, detailRefs: [] })).images.length, 1)
})

const miss = { ref: '2(4)', x: .24, y: .14, width: .08, height: .018, judgement: 'missing', hint: 'Check mass' }
const bc = { ...miss, ref: '2(5)', x: .37, y: .167, judgement: 'wrong', hint: 'AD' }

test('stacked blanks stay inside their lines, checks and unclear answers cannot displace them', () => {
  const entries = [miss, { ...bc, judgement: 'missing' },
    { ref: 'a', x: .335, y: .14, width: .07, height: .018, judgement: 'correct' },
    { ref: 'b', x: .21, y: .17, width: .05, height: .018, judgement: 'unclear' }]
  for (const canvas of [sheet(), sheet(600, 900), sheet(1600, 1000)]) {
    const { placements } = plan(entries, canvas)
    assert.equal(placements.length, 3)
    for (const a of entries.slice(0, 2)) {
      const p = placements.find(p => p.ref === a.ref)
      assert.ok(Math.abs(p.x - a.x - a.width / 2) < 1e-6)
      assert.ok(Math.abs(p.y - a.y - a.height / 2) < 1e-6)
    }
  }
})

test('ink on both sides never moves a cross to a different answer row', () => {
  const c = sheet()
  const ctx = c.getContext('2d')
  ctx.fillStyle = 'black'
  ctx.fillRect(250, 250, 350, 29)
  const { placements } = plan([miss, bc], c)
  const p = placements.find(p => p.ref === bc.ref)
  assert.ok(p.y >= bc.y && p.y <= bc.y + bc.height)
  assert.ok(p.x > bc.x + bc.width || p.x < bc.x)
  assert.ok(p.flags.includes('nearInk'))
})

test('a local error in a long equation circles the target and one editable batch', async () => {
  const a = { ...bc, x: .15, width: .62, target: { x: .42, y: .17, width: .02, height: .01 } }
  const { placements, marks } = plan([a])
  assert.deepEqual(marks.map(m => m.type), ['pen', 'pen', 'pen', 'text'])
  assert.ok(marks.every(m => m.batchId === placements[0].batchId))
  const ring = marks[2].points
  assert.ok(placements[0].flags.includes('circle'))
  assert.ok(Math.min(...ring.map(p => p.x)) <= .42 && Math.max(...ring.map(p => p.x)) >= .44)
  assert.ok(Math.min(...ring.map(p => p.y)) <= .17 && Math.max(...ring.map(p => p.y)) >= .18)
  const image = sheet().toBuffer('image/jpeg').toString('base64')
  const result = await render({ image, answers: [a] })
  assert.equal(result.placements[0].detailIndex, 1)
  assert.equal(result.images.length, 2)
  assert.throws(() => plan([{ ...a, target: { ...a.target, y: .3 } }]), /inside/)
})

test('input permutation and normalized scale do not change the anchors', () => {
  const entries = [bc, miss, { ...bc, ref: '3', x: .7, y: .171 },
    { ref: 'a', judgement: 'correct', x: .52, y: .171, width: .08, height: .02 }]
  const positions = list => plan(list).marks.map(({ id, batchId, createdAt, ...m }) => m)
  assert.deepEqual(positions(entries), positions([...entries].reverse()))
  const anchors = c => plan(entries, c).placements.map(({ x, y, size }) => [x, y, size])
  assert.deepEqual(anchors(sheet()), anchors(sheet(500, 750)))
})

test('no unsafe fallback, near-touching rounded boxes and narrow slots', () => {
  const block = { ref: 'left', x: .24, y: bc.y, width: .13, height: bc.height, judgement: 'unclear' }
  assert.throws(() => plan([bc, block, { ...block, ref: 'right', x: .45 }]), /No safe mark/)
  assert.doesNotThrow(() => plan([bc, { ...block, width: .130001 }]))
  assert.ok(plan([{ ...miss, width: .008 }]).placements[0].size <= .008)
  assert.throws(() => plan([{ ...miss, width: .004 }]), /No safe mark/)
})

test('dense sloping rows have predictable ownership for small box variations', () => {
  for (let i = 0; i < 12; ++i) {
    const entries = Array.from({ length: 7 }, (_, j) => ({
      ...bc, x: .32 + j * .015, y: .17 + j * .023 + .002 * Math.sin(i + j), ref: String(j)
    }))
    const { placements } = plan(entries)
    for (const p of placements) {
      const a = entries[Number(p.ref)]
      assert.ok(p.y >= a.y && p.y <= a.y + a.height)
    }
  }
})

test('small edge overlaps preserve both boxes but larger overlaps and shared targets fail', () => {
  const adjacent = { ...bc, x: miss.x, y: miss.y + miss.height - .0015 }
  const { placements } = plan([miss, adjacent])
  assert.ok(placements.every(p => p.flags.includes('sharedEdge')))
  assert.ok(placements[1].x > adjacent.x + adjacent.width || placements[1].x < adjacent.x)
  assert.throws(() => plan([miss, { ...adjacent, y: miss.y + .012 }]), /overlapping/)
  const target = { x: adjacent.x, y: adjacent.y, width: .01, height: .005 }
  assert.throws(() => plan([miss, { ...adjacent, target }]), /overlapping/)
})

test('omissions avoid both neighbors even when the gap is narrow or near an edge', async () => {
  for (const y of [.001, .54, .97]) {
    for (const width of [.004, .012, .025]) {
      const a = { ...miss, judgement: 'incomplete', targetKind: 'insertion', y, height: .025,
        target: { x: .25, y, width, height: .016 }, hint: 'Supply the missing article.' }
      const [p] = plan([a]).placements
      assert.ok(p.flags.includes('insertion'))
      const half = p.size / 3
      assert.ok(p.y + half < y || p.y - half > y + .016)
    }
  }
  const image = sheet().toBuffer('image/jpeg').toString('base64')
  const a = { ...miss, judgement: 'incomplete', resolvedTargets: [{ x: .26, y: .14, width: .01, height: .013 }],
    anchor: { x: .2715, y: .14, width: .04, height: .016 }, relation: 'before' }
  const result = await render({ image, answers: [a] })
  const pair = await require('@napi-rs/canvas').loadImage(Buffer.from(result.images[1], 'base64'))
  assert.equal(pair.height, Math.ceil(pair.width * .45) * 2)
  assert.ok(result.placements[0].flags.includes('insertion'))
})

test('a group reserves secondary targets but only generates one X and one hint', () => {
  const left = { x: .251, y: .142, width: .012, height: .008 }
  const right = { ...left, x: .30 }
  const a = { ...miss, judgement: 'incomplete', targetKind: 'insertion', resolvedTargets: [right, left] }
  const { marks, placements } = plan([a])
  assert.equal(placements.length, 1)
  assert.deepEqual(marks.map(m => m.type), ['pen', 'pen', 'pen', 'pen', 'text'])
  assert.ok(marks.every(m => m.batchId === placements[0].batchId))
  assert.ok(marks[2].points[0].x > marks[3].points[0].x)
  assert.throws(() => plan([{ ...a, resolvedTargets: [left, left] }]), /overlap/)
  assert.throws(() => plan([a, { ...bc, ...left }]), /overlap/)
})

test('stacked labels avoid the neighboring answer row', () => {
  const c = sheet()
  const ctx = c.getContext('2d')
  ctx.fillStyle = 'black'
  ctx.fillRect(450, 242, 540, 45)
  const { placements, marks } = plan([miss, { ...bc, judgement: 'missing', hint: 'Check the equation' }], c)
  for (const p of placements) {
    const label = marks.find(m => m.type === 'text' && m.batchId === p.batchId)
    const y = label.y * c.height + label.fontSize * c.width * .69
    const other = placements.find(q => q !== p)
    assert.ok(Math.abs(y - other.y * c.height) >= label.fontSize * c.width ||
      Math.abs(y - p.y * c.height) <= Math.abs(y - other.y * c.height))
  }
})

test('two distinct errors can share a sentence on a dark page without losing the correction', () => {
  const c = sheet()
  c.getContext('2d').fillRect(0, 0, c.width, c.height)
  const a = { ...bc, x: .12, width: .80, target: { x: .44, y: .17, width: .07, height: .008 },
    hint: 'Use their before a noun because theirs stands alone.' }
  const b = { ...a, ref: 'next', target: { ...a.target, x: .65, width: .009 }, judgement: 'incomplete', hint: 'Missing subject: add what.' }
  const { placements, marks } = plan([a, b], c)
  assert.equal(placements.length, 2)
  for (const p of placements) {
    assert.ok(p.flags.includes('circle') && p.size <= .022)
    const text = marks.find(m => m.type === 'text' && m.batchId === p.batchId).text
    assert.ok(text.split('\n').length <= 2)
    assert.ok(text.replace('\n', '').endsWith(p.ref === a.ref ? a.hint : b.hint))
  }
  assert.throws(() => plan([a, { ...a, ref: 'duplicate' }]), /overlap/)
})

test('two-line hints preserve subscripts, parenthesized groups and gas symbols', () => {
  const hint = '核对方程式中的系数Ca(OH)₂+CO₂=CaCO₃↓+H₂O。'
  const cases = [
    [hint, ['Ca(OH)₂', 'CO₂', 'CaCO₃↓', 'H₂O']],
    ['原料是石灰石，煅烧时CaCO₃高温分解为CaO和CO₂↑。', ['CaCO₃', 'CaO', 'CO₂↑']],
    ['砌墙是石灰浆吸收CO₂，补全Ca(OH)₂+CO₂=CaCO₃↓+H₂O。', ['Ca(OH)₂', 'CaCO₃↓']]
  ]
  for (const [text, formulas] of cases) {
    const { marks } = plan([{ ...miss, hint: text }])
    const printed = marks.find(m => m.type === 'text').text
    assert.equal(printed.split('\n').length, 2)
    assert.equal(printed.replace('\n', ''), text)
    for (const formula of formulas) assert.ok(printed.includes(formula), printed)
  }
})

test('revision freezes complete batches, including a circle and text, and compares the edited area', async () => {
  const { images: [image], example: [a, b] } = await render({ example: true })
  const first = await render({ image, answers: [a, b] })
  const marks = first.document.marks
  const second = first.placements.find(p => p.ref === b.ref)
  const frozen = [{ evidence: { ...second, layoutFlags: second.flags }, marks: marks.filter(m => m.batchId === second.batchId) }]
  const result = await render({ image, before: marks, answers: [{ ...a, judgement: 'missing', hint: 'Check.' }, b], frozen })
  assert.deepEqual(result.document.marks.filter(m => m.batchId === second.batchId), frozen[0].marks)
  assert.equal(result.images.length, 2)
  assert.equal(result.placements.find(p => p.ref === a.ref).detailIndex, 1)
  assert.notEqual(first.images[0], result.images[0])
})

test('a check between two adjacent handwritten responses stays in its own box', () => {
  const row = { x: .394, y: .061, width: .074, height: .015, ref: 'middle', judgement: 'correct' }
  const { placements } = plan([
    { ...row, ref: 'first', x: .296, width: .089 }, row,
    { ...row, ref: 'last', x: .473, width: .074 }
  ])
  const check = placements.find(p => p.ref === 'middle')
  assert.ok(check.x - check.size / 2 >= row.x - 1e-9)
  assert.ok(check.x + check.size / 2 <= row.x + row.width + 1e-9)
})

test('a tall table fits a short landscape crop without permitting oversized regions', async () => {
  const image = sheet(1950, 1234).toBuffer('image/jpeg').toString('base64')
  const table = { ref: 'table', x: .584, y: .367, width: .297, height: .456, judgement: 'correct' }
  const { placements, images } = await render({ image, answers: [table] })
  assert.equal(placements.length, 1)
  assert.ok(images[0].length > 0)
  assert.throws(() => plan([table], sheet(1200, 1800)), /in-bounds/)
  assert.throws(() => plan([{ ...table, y: 0, height: .95 }], sheet(2000, 600)), /in-bounds/)
  assert.throws(() => plan([{ ...table, x: 0, width: .7 }], sheet(1950, 1234)), /in-bounds/)
})

test('native marking keeps overlapping responses and reports their intersection', async () => {
  const image = require('@napi-rs/canvas').createCanvas(900, 1200).toBuffer('image/jpeg').toString('base64')
  const answers = ['a', 'b'].map(ref => ({ ref, judgement: 'correct', x: .3, y: .4, width: .11, height: .05 }))
  await assert.rejects(render({ image, answers }), /overlapping/)
  const page = await render({ image, answers, nativeMarking: true })
  assert.equal(page.document.marks.length, 2)
  assert.equal(page.warnings[0].code, 'OVERLAP')
  assert.ok(Math.abs(page.warnings[0].intersection.width - .11) < 1e-6)
  assert.deepEqual(page.images, [])
})

test('coincident blank targets never move a cross or turn it into a check', async () => {
  const image = require('@napi-rs/canvas').createCanvas(900, 1200).toBuffer('image/jpeg').toString('base64')
  const answers = ['a', 'b'].map(ref => ({ ref, judgement: 'missing', hint: 'Fill this', x: .3, y: .4, width: .11, height: .05 }))
  const page = await render({ image, answers, nativeMarking: true })
  assert.equal(page.warnings.filter(w => w.code === 'MARK_OMITTED').length, 1)
  assert.equal(page.placements.length, 1)
  assert.ok(page.document.marks.every(m => m.type !== 'check'))
})

test('a thin strip keeps the cross even when its correction cannot be drawn', async () => {
  const image = require('@napi-rs/canvas').createCanvas(1000, 16).toBuffer('image/jpeg').toString('base64')
  const answers = [{ ref: 'q', judgement: 'missing', hint: 'Write the unit', x: .3, y: .2, width: .11, height: .6 }]
  const page = await render({ image, answers, nativeMarking: true })
  assert.ok(page.warnings.some(w => w.code === 'NOTE_OMITTED' && w.answerRef === 'q'))
  assert.deepEqual(page.document.marks.map(m => m.type), ['pen', 'pen'])
})
