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
