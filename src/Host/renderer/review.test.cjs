const { test } = require('node:test')
const assert = require('node:assert/strict')
const { render } = require('./review.cjs')

test('shows original and overlay with an editable check and a two-stroke red X plus short hint', async () => {
  const { document, images } = await render({ example: true })
  assert.equal(images.length, 2)
  assert.notEqual(images[0], images[1])
  assert.equal(document.version, 1)
  const [check, a, b, hint] = document.marks
  assert.deepEqual(document.marks.map(m => m.type), ['check', 'pen', 'pen', 'text'])
  assert.equal(check.text, undefined)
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
  await assert.rejects(render({ image, answers: [{ ...b, hintX: b.x, hintY: b.y }] }), /reposition/)
  const edge = await render({ image, answers: [{ ...a, x: .92 }] })
  assert.ok(edge.document.marks[0].x < .92)
})

test('skill release pins the exact normalized instructions', () => {
  const { readFileSync } = require('node:fs')
  const { join } = require('node:path')
  const { createHash } = require('node:crypto')
  const manifest = require('../Review/manifest.json')
  const content = readFileSync(join(__dirname, '../Review/SKILL.md'), 'utf8').replaceAll('\r\n', '\n')
  assert.equal(manifest.files[0].sha256, createHash('sha256').update(content).digest('hex'))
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
