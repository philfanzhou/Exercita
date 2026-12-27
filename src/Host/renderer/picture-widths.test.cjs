const test = require('node:test')
const assert = require('node:assert/strict')
const { spawn } = require('node:child_process')
const { once } = require('node:events')
const { createServer } = require('node:http')
const { createCanvas, loadImage } = require('@napi-rs/canvas')

async function render(input, origin) {
  const child = spawn(process.execPath, ['render.cjs'], {
    cwd: __dirname,
    env: { ...process.env, WORKSHEET_IMAGE_ORIGINS: origin },
  })
  const output = []
  child.stdout.on('data', chunk => output.push(chunk))
  child.stderr.pipe(process.stderr)
  child.stdin.end(JSON.stringify(input))
  const [status] = await once(child, 'close')
  assert.equal(status, 0)
  return Buffer.concat(output)
}

// Measure the actual printed rectangles after Chromium pagination and PDF rasterization.
function measure(image, channel) {
  const canvas = createCanvas(image.width, image.height)
  const ctx = canvas.getContext('2d')
  ctx.drawImage(image, 0, 0)
  const { data, width, height } = ctx.getImageData(0, 0, image.width, image.height)
  let left = width, right = 0, top = height, bottom = 0
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      const i = (y * width + x) * 4
      if (data[i + channel] < 180 || data[i + 1] > 80 || data[i + 2 - channel] > 80) continue
      left = Math.min(left, x)
      right = Math.max(right, x)
      top = Math.min(top, y)
      bottom = Math.max(bottom, y)
    }
  }
  return [(right - left + 1) * 210 / width, (bottom - top + 1) * 297 / height,
    left * 210 / width, top * 297 / height]
}

test('independent widths and proportional heights in the stem and options', async t => {
  const server = createServer((req, res) => {
    const canvas = createCanvas(400, 200)
    const ctx = canvas.getContext('2d')
    ctx.fillStyle = req.url === '/stem' ? '#ff0000' : '#0000ff'
    ctx.fillRect(0, 0, 400, 200)
    res.end(canvas.toBuffer('image/png'))
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  const picturePaths = [origin + '/stem', origin + '/option']
  const pictures = picturePaths.map((path, i) => ({ path, printWidthMm: i ? 35.5 : 80 }))
  for (const [practice, legacy] of [[true, false], [false, false], [true, true]]) {
    const result = await render({ practice, title: 'Width test', questions: [{
      content: 'Question\n[[image:1]]', contentFormat: 'rich', options: ['[[image:2]]', 'Text', 'Third', 'Last'],
      picturePaths, pictures: legacy ? undefined : pictures, spaceMm: practice ? 5 : null,
    }] }, origin)
    const pdf = practice ? JSON.parse(result).pdf : result.toString('base64')
    const [url] = JSON.parse(await render({ action: 'pages', pdf, pages: [1] }, origin))
    const image = await loadImage(Buffer.from(url.split(',')[1], 'base64'))
    for (const [channel, expected] of [[0, legacy ? 60 : 80], [2, legacy ? 60 : 35.5]]) {
      const [width, height, left, top] = measure(image, channel)
      assert.ok(Math.abs(width - expected) < 0.6, 'Printed width: ' + width)
      assert.ok(Math.abs(height - expected / 2) < 0.6, 'Printed height: ' + height)
      if (practice && channel === 0) {
        assert.ok(Math.abs(left + width - 196) < 0.6, 'Stem figure at right margin')
        assert.ok(Math.abs(top - 27) < 0.6, 'Stem figure at first line')
      } else {
        assert.ok(left < 50, 'Keep option pictures and ordinary worksheets in place')
      }
    }
  }
})

test('one row of mixed choices uses the printed picture widths and reaches both margins', async t => {
  const server = createServer((req, res) => {
    const color = req.url === '/first' ? 'red' : 'blue'
    res.end('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 60 20">' +
      '<rect width="60" height="20" fill="' + color + '"/></svg>')
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  const { pdf } = JSON.parse(await render({ practice: true, title: 'Choices', questions: [{
    content: 'Choose', contentFormat: 'rich', spaceMm: 5,
    options: ['[[image:1]]', 'Text', '$x^2$', '[[image:2]]'],
    pictures: [{ path: origin + '/first', printWidthMm: 36 }, { path: origin + '/last', printWidthMm: 21 }],
  }] }, origin))
  const [url] = JSON.parse(await render({ action: 'pages', pdf, pages: [1] }, origin))
  const image = await loadImage(Buffer.from(url.split(',')[1], 'base64'))
  const [w1, h1, x1, y1] = measure(image, 0)
  const [w2, h2, x2, y2] = measure(image, 2)
  assert.ok(Math.abs(w1 - 36) < 0.6 && Math.abs(w2 - 21) < 0.6)
  assert.ok(x1 > 21 && x1 < 30 && Math.abs(x2 + w2 - 196) < 0.6)
  assert.ok(Math.abs(y1 + h1 / 2 - y2 - h2 / 2) < 0.6)
})

test('place a gallery figure beside the stem and a wide figure below it without scaling', async t => {
  const canvas = createCanvas(400, 200)
  const ctx = canvas.getContext('2d')
  ctx.fillStyle = '#ff0000'
  ctx.fillRect(0, 0, 400, 200)
  const server = createServer((req, res) => res.end(canvas.toBuffer('image/png')))
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  const picture = printWidthMm => ({ path: origin + '/diagram', printWidthMm })
  const preview = JSON.parse(await render({ practice: true, title: 'Position', questions: [
    { content: 'Diagram', pictures: [picture(60)], spaceMm: 0 },
    { content: 'Wide table\n[[image:1]]', contentFormat: 'rich', pictures: [picture(140)], spaceMm: 0, breakBefore: true },
    { content: 'Before [[image:1]] after', contentFormat: 'rich', pictures: [picture(35)], spaceMm: 0, breakBefore: true },
  ] }, origin))
  assert.deepEqual(preview.ranges, [1,2,3].map(start => ({ start, end: start })))
  const urls = JSON.parse(await render({ action: 'pages', pdf: preview.pdf, pages: [1,2,3] }, origin))
  const rects = await Promise.all(urls.map(async url =>
    measure(await loadImage(Buffer.from(url.split(',')[1], 'base64')), 0)))
  const [side, below, inline] = rects
  assert.ok(Math.abs(side[2] - 136) < 0.6 && Math.abs(side[3] - 27) < 0.6)
  assert.ok(Math.abs(below[0] - 140) < 0.6 && Math.abs(below[2] - 35) < 0.6 && below[3] > 33)
  assert.ok(inline[2] > 20 && inline[2] < 60, 'Preserve a reference inside a sentence')
})

// Synthetic diagrams exercise the same five artboards as catalog uploads without using learner data.
function diagram() {
  const layers = [40, 50, 60, 80, 100].map((w, i) => {
    const h = [90, 85, 55, 65, 28][i]
    return `<svg class="size w${w}" width="100%" height="100%" viewBox="0 0 ${w} ${h}">
      <rect width="${w}" height="${h}" fill="#ff0000"/>
      <text x="3" y="8" font-size="3.792">V<tspan dy="1" font-size="3">1</tspan></text>
    </svg>`
  })
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 60 135" data-heights-mm="90 85 55 65 28">
    <style>.size{display:none}.w40{display:inline}</style>${layers.join('')}</svg>`
}

test('select a vector layout by print width and paginate using its own height', async t => {
  const server = createServer((req, res) => res.end(req.url === '/fixed'
    ? '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 60 20"><rect width="60" height="20" fill="#0000ff"/></svg>'
    : diagram()))
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  const cases = [[40, 90], [50, 85], [60, 55], [80, 65], [100, 28], [55.5, 55.5 * 55 / 60]]
  const questions = cases.map(([printWidthMm]) => ({
    content: 'Diagram\n[[image:1]]', contentFormat: 'rich', options: ['[[image:2]]', 'Second'],
    pictures: [{ path: origin + '/responsive', printWidthMm }, { path: origin + '/fixed', printWidthMm: 30 }],
    spaceMm: 4, breakBefore: true,
  }))
  const preview = JSON.parse(await render({ practice: true, title: 'Diagrams', questions }, origin))
  assert.deepEqual(preview.ranges, cases.map((_, i) => ({ start: i + 1, end: i + 1 })))
  const ordinary = await render({ title: 'Worksheet', questions: [{ ...questions[2], spaceMm: null }] }, origin)
  for (const [pdf, sizes] of [[preview.pdf, cases], [ordinary.toString('base64'), [cases[2]]]]) {
    const pages = sizes.map((_, i) => i + 1)
    const urls = JSON.parse(await render({ action: 'pages', pdf, pages }, origin))
    for (const [i, url] of urls.entries()) {
      const image = await loadImage(Buffer.from(url.split(',')[1], 'base64'))
      for (const [channel, [w, h]] of [[0, sizes[i]], [2, [30, 10]]]) {
        const [width, height] = measure(image, channel)
        assert.ok(Math.abs(width - w) < 0.6 && Math.abs(height - h) < 0.6,
          `Expected ${w} x ${h} mm, got ${width} x ${height}`)
      }
    }
  }
})

test('reject invalid diagrams without rendering active or external content', async t => {
  let source
  const server = createServer((req, res) => res.end(source))
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  for (source of [diagram().replace('90 85', '90 84'), diagram().replaceAll('<rect', '<rect onclick="a"'),
    diagram().replaceAll('<rect', '<image href="external"'), diagram().replaceAll('#ff0000', 'url(#color)')]) {
    const child = spawn(process.execPath, ['render.cjs'], {
      cwd: __dirname, env: { ...process.env, WORKSHEET_IMAGE_ORIGINS: origin },
    })
    child.stdin.end(JSON.stringify({ title: 'Invalid', questions: [{ picturePaths: [origin + '/diagram'] }] }))
    const [status] = await once(child, 'close')
    assert.equal(status, 1)
  }
})

test('pair figures at 80% height, stack lower ratios and preserve answer space', async t => {
  const server = createServer((req, res) => {
    const [color, height] = req.url.slice(1).split('/')
    res.end('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 60 ' + height + '">' +
      '<rect width="60" height="' + height + '" fill="#' + color + '"/></svg>')
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  const picture = (color, height, printWidthMm = 60) => ({ path: origin + '/' + color + '/' + height, printWidthMm })
  const pair = {
    content: 'Pair\n[[image:1]]\n[[image:2]]', contentFormat: 'rich',
    pictures: [picture('ff0000', 100), picture('0000ff', 80)],
  }
  const practice = JSON.parse(await render({ practice: true, title: 'Practice', questions: [
    { ...pair, spaceMm: 80 },
    { content: 'Next', spaceMm: 0 },
    { content: 'Wide', pictures: [picture('ff0000', 40, 95), picture('0000ff', 40, 95)], spaceMm: 0, breakBefore: true },
    { ...pair, pictures: [picture('ff0000', 79), picture('0000ff', 100)], spaceMm: 0, breakBefore: true },
  ] }, origin))
  assert.deepEqual(practice.ranges, [
    { start: 1, end: 1 }, { start: 1, end: 1 }, { start: 2, end: 2 }, { start: 3, end: 3 },
  ])
  const worksheet = await render({ title: 'Worksheet', questions: [{
    ...pair, content: pair.content + '\n[[image:3]]',
    pictures: [...pair.pictures, picture('008800', 180)],
  }] }, origin)
  const { getDocument } = await import('pdfjs-dist/legacy/build/pdf.mjs')
  for (const [pdf, isPractice] of [[practice.pdf, true], [worksheet.toString('base64'), false]]) {
    const task = getDocument({ data: new Uint8Array(Buffer.from(pdf, 'base64')), verbosity: 0 })
    try {
      const doc = await task.promise
      assert.equal(doc.numPages, isPractice ? 3 : 2)
      const first = await doc.getPage(1)
      const text = (await first.getTextContent()).items
      assert.ok(text.some(i => i.str.includes('Pair')), 'First page contains the question')
      const pages = isPractice ? [1, 2, 3] : [1]
      const urls = JSON.parse(await render({ action: 'pages', pdf, pages }, origin))
      const image = await loadImage(Buffer.from(urls[0].split(',')[1], 'base64'))
      const left = measure(image, 0), right = measure(image, 2)
      assert.ok(Math.abs(left[0] - 60) < .6 && Math.abs(right[0] - 60) < .6)
      assert.ok(Math.abs(right[2] - left[2] - 66) < .6, 'Source order and 6 mm gap')
      assert.ok(Math.abs(left[3] + left[1] / 2 - right[3] - right[1] / 2) < .6)
      if (isPractice) {
        const next = text.find(i => i.str.includes('Next'))
        const baseline = (first.view[3] - next.transform[5]) * 25.4 / 72
        assert.ok(baseline - (left[3] + left[1]) >= 80, 'Full answer space follows the row')
        const wide = await loadImage(Buffer.from(urls[1].split(',')[1], 'base64'))
        const top = measure(wide, 0), bottom = measure(wide, 2)
        assert.ok(Math.abs(bottom[0] - 95) < .6 && bottom[3] > top[3] + top[1])
        const stacked = await loadImage(Buffer.from(urls[2].split(',')[1], 'base64'))
        const shorter = measure(stacked, 0), taller = measure(stacked, 2)
        assert.ok(taller[3] > shorter[3] + shorter[1], '79% stays on separate lines even when widths fit')
      }
    } finally { await task.destroy() }
  }
})
