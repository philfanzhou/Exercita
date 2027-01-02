const { chromium } = require('playwright-core')
const paper = require('./paper.cjs')
const katex = require('katex')
const { Buffer } = require('node:buffer')

const escape = (value) =>
  String(value ?? '').replace(
    /[&<>"']/g,
    (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]
  )
const origins = new Set(
  (process.env.WORKSHEET_IMAGE_ORIGINS || '')
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean)
)
let remaining = 24 * 1024 * 1024

async function imageData(source, width) {
  if (!Number.isFinite(width) || width < 1 || width > 182) throw Error('Invalid picture print width')
  const url = new URL(source)
  if (!origins.has(url.origin) || !['http:', 'https:'].includes(url.protocol) || url.username || url.password)
    throw Error('Unexpected catalog image origin')
  const response = await fetch(url, { redirect: 'error', signal: AbortSignal.timeout(8000) })
  if (!response.ok) throw Error('Catalog image unavailable')
  const chunks = []
  let size = 0
  for await (const chunk of response.body) {
    size += chunk.length
    remaining -= chunk.length
    if (size > 10 * 1024 * 1024 || remaining < 0) throw Error('Worksheet images too large')
    chunks.push(chunk)
  }
  const data = Buffer.concat(chunks)
  let type
  if (data.subarray(0, 8).toString('hex') === '89504e470d0a1a0a') type = 'png'
  else if (data[0] === 255 && data[1] === 216) type = 'jpeg'
  else if (data.toString('ascii', 0, 3) === 'GIF') type = 'gif'
  else if (data.toString('ascii', 0, 2) === 'BM') type = 'bmp'
  else if (data.toString('ascii', 0, 4) === 'RIFF' && data.toString('ascii', 8, 12) === 'WEBP') type = 'webp'
  else if (size <= 512 * 1024 && data.toString('utf8', 0, 5) === '<svg ') {
    return '<img alt="" data-mm="' + width + '" data-diagram="' + data.toString('base64') + '">'
  }
  if (!type) throw Error('Unsupported question image')
  return '<img alt="" style="width:' + width + 'mm" src="data:image/' + type + ';base64,' + data.toString('base64') + '">'
}

async function question(q, index) {
  // Older catalogs send only picturePaths. Keep one width per image slot, including
  // images referenced multiple times or from options.
  const images = q.pictures ?? (q.picturePaths || []).map(path => ({path, printWidthMm: 60}))
  const cache = new Map()
  async function image(slot) {
    if (!images[slot]) throw Error('Question image missing')
    if (!cache.has(slot)) cache.set(slot, await imageData(images[slot].path, images[slot].printWidthMm))
    return cache.get(slot)
  }
  async function rich(value) {
    const chunks = []
    let offset = 0
    for (const match of String(value).matchAll(/\\\$|\[\[image:(\d+)\]\]|\$\$([\s\S]+?)\$\$|\$([^$\n]+?)\$/g)) {
      chunks.push(escape(value.slice(offset, match.index)))
      if (match[1]) chunks.push(await image(Number(match[1]) - 1))
      else if (match[0] === '\\$') chunks.push('$')
      else
        chunks.push(
          katex.renderToString(match[2] ?? match[3], {
            output: 'mathml',
            displayMode: !!match[2],
            trust: false,
            throwOnError: true,
          })
        )
      offset = match.index + match[0].length
    }
    return chunks.join('') + escape(value.slice(offset))
  }
  const stem = q.contentFormat === 'rich' ? await rich(q.content || '') : escape(q.content)
  const options = []
  for (const [i, option] of (q.options || []).entries())
    options.push('<li><b>' + String.fromCharCode(65 + i) + '.</b> ' + (await rich(option)) + '</li>')
  const gallery = []
  if (q.contentFormat !== 'rich' || (!q.content && !options.length))
    for (let i = 0; i < images.length; i++) if (!cache.has(i)) gallery.push(await image(i))
  return (
    (q.spaceMm == null ? '<section>' : '<section style="break-before:' + (index && q.breakBefore ? 'page' : 'auto') + '">') +
    '<div class="stem"><strong>' +
    (q.spaceMm == null ? index+1 : '<a style="color:inherit;text-decoration:none" href="https://worksheet.invalid/start/' + index + '">' + (index+1) + '</a>') +
    '.</strong>' +
    stem +
    '</div>' +
    gallery.join('') +
    '<ul>' +
    options.join('') +
    '</ul>' +
    (q.spaceMm == null ? (options.length ? '' : '<div class="work"></div>') :
      '<a class="answer-space" style="height:' + Number(q.spaceMm) + 'mm" href="https://worksheet.invalid/end/' + index + '"></a>') +
    '</section>'
  )
}

// Run after images and fonts have settled. Measure at the A4 body width, not
// the headless browser's viewport.
function arrangeFigures({ contentWidth: width, bodyHeight, bodyWidth }) {
  const mm = 96 / 25.4
  document.body.style.width = bodyWidth + 'mm'

  function collectFigures(stem) {
    // Only detach a trailing block on its own line. Inline images, option
    // references and mathematical content stay at their author-defined positions.
    const trailing = []
    let node = stem.lastChild
    while (node?.nodeType === Node.TEXT_NODE && !node.data.trim()) node = node.previousSibling
    while (node?.nodeName === 'IMG') {
      const before = node.previousSibling
      if (before === stem.firstChild) {
        trailing.unshift(node)
        break
      }
      if (before?.nodeType !== Node.TEXT_NODE) break
      const first = before.previousSibling === stem.firstChild && !before.data.trim()
      if (!first && !/\n\s*$/.test(before.data)) break
      trailing.unshift(node)
      node = before
      if (node.data.trim() || node.previousSibling?.nodeName !== 'IMG') break
      node = node.previousSibling
    }
    if (!trailing.length) return
    const separator = trailing[0].previousSibling
    if (separator.nodeType === Node.TEXT_NODE) separator.data = separator.data.trimEnd()
    while (separator.nextSibling) separator.nextSibling.remove()
    stem.after(...trailing)
  }

  function pairFigures(section) {
    // Allow one Chromium layout unit for rounding at the inclusive 80% boundary.
    const heightTolerance = 1 / 64
    const images = Array.from(section.querySelectorAll(':scope > img'))
    for (let i = 0; i + 1 < images.length; i++) {
      const left = images[i], right = images[i + 1]
      const a = left.getBoundingClientRect(), b = right.getBoundingClientRect()
      // Allow a 6 mm gutter and 1 mm of print rounding. Never shrink to fit.
      if (a.width + b.width + 7 * mm > width * mm ||
          Math.min(a.height, b.height) + heightTolerance < 0.8 * Math.max(a.height, b.height)) continue
      const row = document.createElement('div')
      row.className = 'figure-row'
      left.before(row)
      row.append(left, right)
      i++
    }
  }

  function wrapFirst(stem) {
    const figure = stem.nextElementSibling
    if (figure?.nodeName !== 'IMG' || !stem.querySelector('strong').nextSibling || stem.querySelector('img')) return

    // A float lets longer text flow back to full width below the diagram.
    const stackedHeight = stem.offsetHeight + figure.offsetHeight
    stem.classList.add('illustrated')
    stem.prepend(figure)
    const textWidth = figure.getBoundingClientRect().left - stem.getBoundingClientRect().left
      - parseFloat(getComputedStyle(figure).marginLeft)
    const em = parseFloat(getComputedStyle(stem).fontSize)
    // Leave room for at least 18 full-width characters per line.
    if (textWidth < 18 * em || stem.scrollWidth > stem.clientWidth || stem.offsetHeight >= stackedHeight) {
      stem.after(figure)
      stem.classList.remove('illustrated')
    } else if (stem.nextElementSibling?.matches('ul.packed')) {
      // Let short choices use the space next to a tall diagram only when
      // the complete grid fits without changing the chosen column count.
      const list = stem.nextElementSibling
      stem.append(list)
      if (list.scrollWidth > list.clientWidth || list.getBoundingClientRect().bottom > figure.getBoundingClientRect().bottom)
        stem.after(list)
    }
  }

  for (const section of document.querySelectorAll('section')) {
    const stem = section.querySelector('.stem')
    if (stem.querySelector(':scope > img')) collectFigures(stem)
    pairFigures(section)
    wrapFirst(stem)
    if (section.getBoundingClientRect().height > bodyHeight * mm) section.style.breakInside = 'auto'
  }
  document.body.style.removeProperty('width')
}

async function main() {
  const chunks = []
  for await (const chunk of process.stdin) chunks.push(chunk)
  const input = JSON.parse(Buffer.concat(chunks))
  if (input.action === 'thumbnail') {
    const { loadImage, createCanvas } = require('@napi-rs/canvas')
    const source = await loadImage(Buffer.from(input.bytes, 'base64'))
    const scale = Math.min(1, input.width / Math.max(source.width, source.height))
    const canvas = createCanvas(Math.max(1, Math.round(source.width * scale)), Math.max(1, Math.round(source.height * scale)))
    const ctx = canvas.getContext('2d')
    ctx.fillStyle = 'white'
    ctx.fillRect(0, 0, canvas.width, canvas.height)
    ctx.drawImage(source, 0, 0, canvas.width, canvas.height)
    process.stdout.write(await canvas.encode('jpeg', 85))
    return
  }
  if (input.action === 'homework-review') return require('./review.cjs').run(input)
  const practice = require('./repractice.cjs')
  if (input.action) return practice.run(input)
  const questions = []
  for (const [index, q] of input.questions.entries()) questions.push(await question(q, index))
  const html = `<!doctype html><html lang="zh-CN"><meta charset="utf-8"><style>${paper.styles}</style>` +
    questions.join('') + '</html>'
  const browser = await chromium.launch({
    executablePath: process.env.WORKSHEET_CHROMIUM || undefined,
    headless: true,
  })
  try {
    const page = await browser.newPage({ javaScriptEnabled: false })
    await page.route(/^https?:/, (route) => route.abort())
    await page.setContent(html)
    await page.evaluate(require('./diagrams.cjs'), paper.layout.contentWidth)
    await page.evaluate(async () => {
      await document.fonts.ready
      await Promise.all([...document.images].map((image) => image.decode()))
    })
    await page.evaluate((width) => {
      // Measure at the A4 body width with 1 mm reserved for print rounding.
      // Max-content tracks include the label, inline math and requested image width.
      for (const list of document.querySelectorAll('section ul')) {
        const count = list.children.length
        if (count < 2 || list.textContent.includes('\n') || list.querySelector('math[display="block"]')) continue
        list.style.width = (width - 1) + 'mm'
        list.classList.add('packed')
        for (const columns of count > 2 ? [Math.min(count, 4), 2] : [2]) {
          list.style.setProperty('--columns', columns)
          if (list.scrollWidth <= list.clientWidth) {
            // Share spare width between choices only when no other row needs column alignment.
            if (columns === count) list.classList.add('single-row')
            break
          }
          if (columns === 2) list.classList.remove('packed')
        }
        list.style.removeProperty('width')
      }
    }, paper.layout.contentWidth)
    await page.evaluate(arrangeFigures, paper.layout)
    const pdf = await page.pdf({
      format: 'A4',
      preferCSSPageSize: true,
      printBackground: true,
      ...paper.printTemplates(input, escape),
    })
    if (input.practice) await practice.preview(pdf, questions.length)
    else process.stdout.write(pdf)
  } finally {
    await browser.close()
  }
}
main().catch(() => {
  process.stderr.write('Worksheet could not be rendered.\n')
  process.exitCode = 1
})
