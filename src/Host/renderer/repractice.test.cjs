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
  // Twenty 11.5 pt lines plus padding take about 145 mm. An extra
  // 363 mm fits on two 257 mm pages, but 375 mm needs a third.
  const stem = Array(20).fill('Line').join('\n')
  const boundary = run({
    practice: true,
    title: 'Answer space',
    questions: [
      { content: stem, spaceMm: 363 },
      { content: 'No extra space', spaceMm: 0, breakBefore: true },
      { content: stem, spaceMm: 375, breakBefore: true },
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
    ['MMMMMMMMMM', 'i', 'MMMMMMMMMM', 'xx'],
    [options(15)[0], options(9)[1], options(9)[2], options(15)[3]],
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
    assert.equal(labels.length, 20)
    const lines = new Map()
    for (const label of labels) {
      const y = Math.round(label.transform[5])
      if (!lines.has(y)) lines.set(y, [])
      lines.get(y).push(label)
    }
    const order = [...lines.values()].map(line =>
      line.sort((a,b) => a.transform[4] - b.transform[4]).map(i => i.str[0]).join(''))
    assert.deepEqual(order, ['ABCD', 'ABCD', 'AB', 'CD', 'A', 'B', 'C', 'D', 'A', 'B', 'C', 'D'])
    const [, single, upper, lower] = lines.values()
    const x = item => item.transform[4]
    const gaps = single.slice(1).map((next, i) => {
      const text = items.filter(item => item.str.trim() && Math.abs(item.transform[5] - next.transform[5]) < 1 &&
        x(item) >= x(single[i]) && x(item) < x(next))
      return (x(next) - Math.max(...text.map(item => x(item) + item.width))) / mm
    })
    assert.ok(Math.min(...gaps) >= 4.5 && Math.max(...gaps) - Math.min(...gaps) < 0.6, gaps.join(', '))
    for (const i of [0, 1]) assert.ok(Math.abs(x(upper[i]) - x(lower[i])) < 0.5 * mm)
    // PDF.js synthesizes whitespace spanning the gap between separate text runs.
    for (const item of items) {
      if (item.str.trim()) assert.ok(x(item) + item.width < page.view[2] - 7.5 * mm)
    }
  } finally { await task.destroy() }
})

function checkHeader(page, items, heading, category, practice) {
  const header = items.filter(i => (page.view[3] - i.transform[5]) / mm < 28)
  // Some CJK fonts map shared glyphs to Kangxi radicals during PDF extraction.
  const text = header.map(i => i.str).join('').normalize('NFKC').replace(/\s/g, '')
  for (const value of ['若愚智库', category, heading, '姓名', '日期']) assert.ok(text.includes(value), text)
  const brand = header.find(i => i.str.includes('若'))
  assert.ok(brand.transform[4] / mm < 18 && (page.view[3] - brand.transform[5]) / mm < 13)
  for (const item of header) {
    assert.ok(item.transform[4] / mm >= 7.5)
    assert.ok((item.transform[4] + item.width) / mm < (practice ? 173 : 203), item.str)
  }
}

test('ordinary sheets repeat the compact heading, preserve literal titles and omit ambiguous grades', async () => {
  const heading = '一次函数<练习>&应用'
  const q = { grade: 8, content: '函数图象', options: ['甲', '乙', '丙', '丁'] }
  const { getDocument } = await import('pdfjs-dist/legacy/build/pdf.mjs')
  for (const mixed of [false, true]) {
    const questions = mixed ? Array.from({ length: 100 }, (_, i) => i === 0 ? { ...q, grade: 7 } : q) : [q]
    const data = run({ subject: 2, title: heading, questions }, true)
    const task = getDocument({ data: new Uint8Array(data), verbosity: 0 })
    try {
      const doc = await task.promise
      if (mixed) assert.ok(doc.numPages > 1)
      for (const n of new Set([1, doc.numPages])) {
        const page = await doc.getPage(n)
        const items = (await page.getTextContent()).items.filter(i => i.str.trim())
        checkHeader(page, items, heading, mixed ? '数学·作业题单' : '八年级数学·作业题单', false)
        const text = items.map(i => i.str).join('').replace(/\s/g, '')
        if (mixed) assert.doesNotMatch(text, /年级/)
        assert.ok(text.includes('共' + questions.length + '题') && text.includes(n + '/' + doc.numPages))
        const stem = items.find(i => i.str.normalize('NFKC').includes('函数图象'))
        assert.ok(stem && Math.abs(stem.height - 11.5) < .05 && Math.abs(stem.transform[4] / mm - 16) < .5)
        const choices = items.filter(i => /^[A-D]\.$/.test(i.str)).slice(0, 4)
        assert.equal(choices.length, 4)
        assert.ok(choices.every(i => Math.abs(i.transform[5] - choices[0].transform[5]) < 1))
      }
    } finally { await task.destroy() }
  }
})

async function verifyPrintLayout(data) {
  const pdf = await PDFDocument.load(data)
  const fonts = pdf.getPages()[0].node.Resources().lookup(PDFName.of('Font'))
  const names = fonts.keys().map(key => {
    const font = fonts.lookup(key)
    return String(font.lookup(PDFName.of('FontDescriptor'))?.get(PDFName.of('FontName')) ?? font.get(PDFName.of('BaseFont')))
  })
  assert.ok(names.some(name => /SimSun|Noto-?Serif-?(CJK)?SC/i.test(name)), names.join(', '))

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
      checkHeader(page, items, title, '八年级物理·错题重练', true)
      for (const word of ['电压', '电流表']) {
        const item = items.find(i => i.str.includes(word))
        assert.ok(item && Math.abs(item.height - 11.5) < 0.05, word)
      }
      const first = items.find(i => i.str.includes('电压'))
      const top = baseline(first) - first.height / mm
      assert.ok(top > 30 && top < 33, 'First question top: ' + top)
      const footer = items.filter(i => baseline(i) > 285).map(i => i.str).join('').replace(/\s/g, '')
      assert.ok(footer.includes('R-001') && footer.includes(n + '/' + doc.numPages) && footer.includes('共3题'), footer)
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
  const q = { grade: 8, content: '电压为 6 V', options: ['电流表'], spaceMm: 40 }
  const preview = run({ practice: true, subject: 4, title, questions: [q, { ...q, breakBefore: true }, { ...q, spaceMm: 270 }] })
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
  assert.ok(before(9, 50, 192, 55).every(value => value > 247))
  assert.ok(clean(176, 4, 20, 20).every(value => value > 247))
  assert.ok(before(176, 4, 20, 20).some(value => value < 170))
  assert.equal(run({ action: 'scan', photo: guide.split(',')[1] }).url, null)
  for (const [i, page] of images.entries()) {
    assert.equal(run({ action: 'scan', photo: page.split(',')[1] }).url, urls[i])
  }
})
