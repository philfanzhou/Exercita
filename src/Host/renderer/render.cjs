const { chromium } = require('playwright-core')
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
    (q.spaceMm == null ? '<section>' : '<section class="practice-question" style="break-before:' + (index && q.breakBefore ? 'page' : 'auto') + '">') +
    '<div class="stem"><strong>' +
    (q.spaceMm == null ? index+1 : '<a style="color:inherit;text-decoration:none" href="https://worksheet.invalid/start/' + index + '">' + (index+1) + '</a>') +
    '.</strong> ' +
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

// Runs in Chromium after font and image loading. Only move standalone figures,
// never an image embedded between words or inside an answer choice.
function arrangeFigures() {
  for (const section of document.querySelectorAll('.practice-question')) {
    const stem = section.querySelector('.stem')
    if (!section.querySelector(':scope > img, .stem > img')) continue
    // Rich stems can end with image references. Put them before the plain
    // gallery in their original order and remove the empty separator line.
    while (stem.lastChild) {
      if (stem.lastChild.nodeType === Node.TEXT_NODE) {
        stem.lastChild.data = stem.lastChild.data.trimEnd()
        if (stem.lastChild.data) break
        stem.lastChild.remove()
      } else if (stem.lastChild.nodeName === 'IMG') {
        stem.after(stem.lastChild)
      } else break
    }
    const figure = stem.nextElementSibling
    if (figure?.nodeName !== 'IMG' || !stem.querySelector('strong').nextSibling || stem.querySelector('img')) continue

    // Use the printable width rather than the browser viewport. A float lets
    // longer text flow back to full width below the diagram.
    stem.style.width = '181mm'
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
    stem.style.removeProperty('width')
  }
}

async function main() {
  const chunks = []
  for await (const chunk of process.stdin) chunks.push(chunk)
  const input = JSON.parse(Buffer.concat(chunks))
  const practice = require('./repractice.cjs')
  if (input.action) return practice.run(input)
  const questions = []
  for (const [index, q] of input.questions.entries()) questions.push(await question(q, index))
  const margins = input.practice ? '25mm 14mm 12mm' : '18mm 17mm 19mm'
  const font = input.practice
    ? '10pt/1.65 "SimSun","宋体","Noto Serif CJK SC","Cambria Math","Segoe UI Symbol",serif'
    : '11.5pt/1.65 "Noto Sans CJK SC","Microsoft YaHei",sans-serif'
  const html =
    '<!doctype html><html lang="zh-CN"><meta charset="utf-8"><style>' +
    `@page{size:A4;margin:${margins}}*{box-sizing:border-box}body{margin:0;font:${font};color:#17242a}` +
    'header{border-bottom:1.2pt solid #334d53;padding-bottom:4mm;margin-bottom:4mm}h1{font-size:20pt;margin:0 0 3mm;overflow-wrap:anywhere}small{font-size:10pt;color:#435357}' +
    'section{padding:4mm 0 3mm;break-inside:avoid;border-bottom:.4pt solid #d6dcdd}strong{margin-right:2mm}.stem,li{white-space:pre-wrap;overflow-wrap:anywhere}img{height:auto;max-width:100%;max-height:230mm;vertical-align:middle;object-fit:contain}ul{list-style:none;padding:0 0 0 7mm;margin:2mm 0}li{margin:1mm 0}.work{height:14mm}math{font-family:math}' +
    // At a page break the previous margin drops away, leaving 2 mm before the first question.
    '.practice-question{padding:2mm 0 0;border:0;margin-bottom:5mm}' +
    '.practice-question>img{display:block;margin:2mm auto;break-inside:avoid}' +
    '.stem.illustrated{display:flow-root;text-wrap:pretty}.stem.illustrated>img:first-child{float:right;margin-left:5mm}' +
    '.practice-question ul.packed{display:grid;gap:1mm 5mm;align-items:center;grid-template-columns:repeat(var(--columns),minmax(max-content,1fr))}' +
    '.practice-question ul.packed li{margin:0;break-inside:avoid}' +
    // A zero-space question still needs a nonempty link rectangle for its PDF end marker.
    '.answer-space{display:block;min-height:1px}' +
    '</style>' +
    (input.practice ? '' :
      '<header><h1>' + escape(input.title) +
      '</h1><small>姓名 __________________　　日期 ______________　　共 ' +
      questions.length + ' 题</small></header>') +
    questions.join('') +
    '</html>'
  const browser = await chromium.launch({
    executablePath: process.env.WORKSHEET_CHROMIUM || undefined,
    headless: true,
  })
  try {
    const page = await browser.newPage({ javaScriptEnabled: false })
    await page.route(/^https?:/, (route) => route.abort())
    await page.setContent(html)
    await page.evaluate(require('./diagrams.cjs'), !!input.practice)
    await page.evaluate(async () => {
      await document.fonts.ready
      await Promise.all([...document.images].map((image) => image.decode()))
    })
    await page.evaluate(() => {
      // Measure at the A4 body width with 1 mm reserved for print rounding.
      // Max-content tracks include the label, inline math and requested image width.
      for (const list of document.querySelectorAll('.practice-question ul')) {
        const count = list.children.length
        if (count < 2 || list.textContent.includes('\n') || list.querySelector('math[display="block"]')) continue
        list.style.width = '181mm'
        list.classList.add('packed')
        for (const columns of count > 2 ? [Math.min(count, 4), 2] : [2]) {
          list.style.setProperty('--columns', columns)
          if (list.scrollWidth <= list.clientWidth) break
          if (columns === 2) list.classList.remove('packed')
        }
        list.style.removeProperty('width')
      }
    })
    if (input.practice) await page.evaluate(arrangeFigures)
    const pdf = await page.pdf({
      format: 'A4',
      preferCSSPageSize: true,
      printBackground: true,
      displayHeaderFooter: true,
      headerTemplate: input.practice ?
        '<div style="margin-left:14mm;width:150mm;height:15mm;display:flex;align-items:center;overflow:hidden;font:bold 16px/1.15 sans-serif;word-break:break-all">' + escape(input.title) + '</div>' : '<span></span>',
      footerTemplate:
        '<div style="width:100%;text-align:center;font:9px sans-serif;color:#667"> <span class="pageNumber"></span> / <span class="totalPages"></span></div>',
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
