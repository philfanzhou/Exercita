const test = require('node:test')
const { spawnSync } = require('node:child_process')
const assert = require('node:assert/strict')
const { PDFDocument, PDFName } = require('pdf-lib')
const { createCanvas, loadImage } = require('@napi-rs/canvas')

function run(input, raw = false) {
  const res = spawnSync(process.execPath, ['render.cjs'], {
    input: JSON.stringify(input), maxBuffer: 32000000, cwd: __dirname,
  })
  assert.equal(res.status, 0, res.stderr.toString())
  return raw ? res.stdout : JSON.parse(res.stdout)
}

test('answer spaces preserve the page map at the two-page boundary and at zero', () => {
  // Twenty lines and padding take about 120 mm. Another 395 mm
  // fits on two 260 mm pages, but 405 mm needs a third.
  const stem = Array(20).fill('Line').join('\n')
  const boundary = run({
    practice: true,
    title: 'Answer space',
    questions: [
      { content: stem, spaceMm: 395 },
      { content: 'No extra space', spaceMm: 0, breakBefore: true },
      { content: stem, spaceMm: 405, breakBefore: true },
    ],
  })
  assert.equal(boundary.count, 6)
  assert.deepEqual(boundary.ranges, [
    { start: 1, end: 2 },
    { start: 3, end: 3 },
    { start: 4, end: 6 },
  ])
})

const mm = 72 / 25.4
const title = '物理重练'.repeat(25)

test('re-practice packs options in reading order at their printed widths', async () => {
  const options = n => ['甲', '乙', '丙', '丁'].map(label => label + '选'.repeat(n))
  const rows = [
    ['$x^2$', '电流', '电压', '电阻'],
    options(15),
    options(30),
    ['甲\n补充说明', '乙', '丙', '丁'],
  ]
  const preview = run({ practice: true, title: 'Choices',
    questions: rows.map((choices, i) => ({ content: 'Question ' + i, options: choices, spaceMm: 5 })) })
  assert.equal(preview.count, 1)
  const { getDocument } = await import('pdfjs-dist/legacy/build/pdf.mjs')
  const task = getDocument({ data: new Uint8Array(Buffer.from(preview.pdf, 'base64')), verbosity: 0 })
  try {
    const doc = await task.promise
    const page = await doc.getPage(1)
    const items = (await page.getTextContent()).items
    const labels = items.filter(i => /^[A-D]\.$/.test(i.str))
    assert.equal(labels.length, 16)
    const lines = new Map()
    for (const label of labels) {
      const y = Math.round(label.transform[5])
      if (!lines.has(y)) lines.set(y, [])
      lines.get(y).push(label)
    }
    const order = [...lines.values()].map(line =>
      line.sort((a,b) => a.transform[4] - b.transform[4]).map(i => i.str[0]).join(''))
    assert.deepEqual(order, ['ABCD', 'AB', 'CD', 'A', 'B', 'C', 'D', 'A', 'B', 'C', 'D'])
    for (const item of items) assert.ok(item.transform[4] + item.width < page.view[2] - 13 * mm)
  } finally { await task.destroy() }
})

async function verifyPrintLayout(data) {
  const pdf = await PDFDocument.load(data)
  const fonts = pdf.getPages()[0].node.Resources().lookup(PDFName.of('Font'))
  const names = fonts.keys().map(key => {
    const font = fonts.lookup(key)
    return String(font.lookup(PDFName.of('FontDescriptor'))?.get(PDFName.of('FontName')) ?? font.get(PDFName.of('BaseFont')))
  })
  assert.ok(names.some(name => /SimSun|NotoSerifCJKsc/.test(name)), names.join(', '))

  const pdfjs = await import('pdfjs-dist/legacy/build/pdf.mjs')
  const task = pdfjs.getDocument({ data: new Uint8Array(data), verbosity: 0 })
  try {
    const doc = await task.promise
    for (const n of [1, 2]) {
      const page = await doc.getPage(n)
      // This text-only fixture has just one image, the stamped QR code.
      const ops = await page.getOperatorList()
      const transforms = ops.argsArray.filter((_, i) => ops.fnArray[i] === pdfjs.OPS.transform)
      const near = (a, b) => Math.abs(a / mm - b) < 0.1
      assert.ok(transforms.some(([w, , , h]) => near(w, 20) && near(h, 20)))
      assert.ok(transforms.some(([, , , , x, y]) => near(page.view[2] - x, 34) && near(page.view[3] - y, 24)))
      const items = (await page.getTextContent()).items.filter(item => item.str.trim())
      const baseline = item => (page.view[3] - item.transform[5]) / mm
      assert.equal(items.filter(i => baseline(i) < 24).map(i => i.str).join(''), title)
      for (const word of ['电压', '电流表']) {
        const item = items.find(i => i.str.includes(word))
        assert.ok(item && Math.abs(item.height - 10) < 0.05, word)
      }
      const first = items.find(i => i.str.includes('电压'))
      const top = baseline(first) - first.height / mm
      assert.ok(top > 27 && top < 29, 'First question top: ' + top)
      assert.ok(items.some(i => baseline(i) > 289 && i.str.includes(n + ' / ')))
    }
  } finally {
    await task.destroy()
  }
}

async function raster(url) {
  const image = await loadImage(Buffer.from(url.split(',')[1], 'base64'))
  const ctx = createCanvas(image.width, image.height).getContext('2d')
  ctx.drawImage(image, 0, 0)
  return (x, y, width, height) => {
    const dx = image.width / 210, dy = image.height / 297
    return ctx.getImageData(Math.round(x * dx), Math.round(y * dy),
      Math.round(width * dx), Math.round(height * dy)).data
  }
}

test('compact practice preview and stamped pages retain identical, divider-free question content', async () => {
  const q = { content: '电压为 6 V', options: ['电流表'], spaceMm: 40 }
  const preview = run({ practice: true, title, questions: [q, { ...q, breakBefore: true }, { ...q, spaceMm: 270 }] })
  assert.deepEqual(preview.ranges.slice(0, 2), [{ start: 1, end: 1 }, { start: 2, end: 2 }])
  assert.ok(preview.ranges[2].end > preview.ranges[2].start)

  const urls = Array.from({ length: preview.count }, (_, i) => 'https://school.example/?practice=' + String(i).padStart(48, 'A'))
  const bytes = run({ action: 'stamp', pdf: preview.pdf, number: 'R-001', urls }, true)
  await verifyPrintLayout(bytes)
  const pages = urls.map((_, i) => i + 1)
  const images = run({ action: 'pages', pdf: bytes.toString('base64'), pages })
  const [plain] = run({ action: 'pages', pdf: preview.pdf, pages: [1] })
  const [guide] = run({ action: 'pages', pdf: preview.pdf, pages: [1], preview: true })
  const clean = await raster(plain)
  const before = await raster(guide)
  const after = await raster(images[0])
  assert.ok(Buffer.from(before(0, 26, 210, 259)).equals(Buffer.from(after(0, 26, 210, 259))))
  // The first question ends well before 100 mm. No horizontal rule may remain below it.
  assert.ok(before(15, 45, 180, 55).every(value => value > 247))
  assert.ok(clean(176, 4, 20, 20).every(value => value > 247))
  assert.ok(before(176, 4, 20, 20).some(value => value < 170))
  assert.equal(run({ action: 'scan', photo: guide.split(',')[1] }).url, null)
  for (const [i, page] of images.entries()) {
    assert.equal(run({ action: 'scan', photo: page.split(',')[1] }).url, urls[i])
  }
})
