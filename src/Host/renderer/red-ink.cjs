'use strict'

const { createCanvas } = require('@napi-rs/canvas')

// Locate red strokes close to dark writing. These are ambiguity hints only,
// never evidence of an attempted answer or an expected judgement.
function detect(image) {
  const scale = Math.min(960 / image.width, 1440 / image.height, 1)
  const w = Math.max(1, Math.round(image.width * scale))
  const h = Math.max(1, Math.round(image.height * scale))
  const ctx = createCanvas(w, h).getContext('2d')
  ctx.drawImage(image, 0, 0, w, h)
  const rgba = ctx.getImageData(0, 0, w, h).data
  const unit = 10
  const columns = Math.ceil(w / unit)
  const rows = Math.ceil(h / unit)
  const red = new Uint8Array(columns * rows)
  const dark = new Uint8Array(red.length)
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    const k = (y * w + x) * 4
    if (rgba[k + 3] < 150) continue
    const r = rgba[k], g = rgba[k + 1], b = rgba[k + 2]
    const tile = Math.floor(y / unit) * columns + Math.floor(x / unit)
    if (r > 105 && r - g >= 45 && r - b >= 32) red[tile]++
    else if (Math.max(r, g, b) < 155 && Math.max(r, g, b) - Math.min(r, g, b) < 56) dark[tile]++
  }
  const boxes = []
  for (let i = 0; i < red.length; i++) {
    if (red[i] < 3) continue
    const connected = [i]
    let count = red[i], near = false, left = columns, right = 0, top = rows, bottom = 0
    red[i] = 0
    for (const tile of connected) {
      const x = tile % columns, y = Math.floor(tile / columns)
      left = Math.min(left, x)
      right = Math.max(right, x)
      top = Math.min(top, y)
      bottom = Math.max(bottom, y)
      for (let ty = Math.max(0, y - 1); ty <= Math.min(rows - 1, y + 1); ty++) {
        for (let tx = Math.max(0, x - 1); tx <= Math.min(columns - 1, x + 1); tx++) {
          const j = ty * columns + tx
          if (dark[j] >= 3) near = true
          if (red[j] < 3) continue
          connected.push(j)
          count += red[j]
          red[j] = 0
        }
      }
    }
    if (!near || count < 8) continue
    const x = Math.max(0, (left - 1) * unit), y = Math.max(0, (top - 1) * unit)
    const width = Math.min(w, (right + 2) * unit) - x
    const height = Math.min(h, (bottom + 2) * unit) - y
    boxes.push({ count, box: { x: x / w, y: y / h, width: width / w, height: height / h } })
  }
  return boxes.sort((a, b) => b.count - a.count).slice(0, 64).map(item => item.box)
}

module.exports = { detect }
