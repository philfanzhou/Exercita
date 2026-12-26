// Runs in the isolated print page. Parse as inert XML and print only the active
// vector layer, so neither the outer fallback aspect ratio nor CSS determines pagination.
function prepareDiagrams(practice) {
  const ns = 'http://www.w3.org/2000/svg'
  const widths = [40, 50, 60, 80, 100]
  const tags = new Set('svg g path circle rect line ellipse polyline polygon text tspan title desc'.split(' '))
  const attributes = new Set(('xmlns viewBox preserveAspectRatio width height class role id aria-labelledby ' +
    'x y x1 x2 y1 y2 cx cy r rx ry dx dy data-panel points d stroke-linecap stroke-linejoin stroke-width ' +
    'text-anchor font-family font-size font-style fill stroke').split(' '))

  function check(ok) {
    if (!ok) throw Error('Invalid SVG diagram')
  }

  function box(node) {
    const values = (node.getAttribute('viewBox') || '').trim().split(/\s+/).map(Number)
    check(values.length === 4 && values[0] === 0 && values[1] === 0 &&
      values.slice(2).every(n => n > 0 && n <= 10000))
    return values
  }

  function select(root, width) {
    check(root.namespaceURI === ns && root.localName === 'svg')
    box(root)
    if (!root.hasAttribute('data-heights-mm')) return root
    const heights = root.getAttribute('data-heights-mm').trim().split(/\s+/).map(Number)
    const layers = Array.from(root.children).filter(n => n.localName === 'svg')
    check(heights.length === widths.length && layers.length === widths.length)
    let selected = layers[0]
    layers.forEach((layer, i) => {
      const [, , w, h] = box(layer)
      check(layer.namespaceURI === ns && w === widths[i] && h === heights[i] && h <= 230 &&
        layer.getAttribute('class') === 'size w' + w)
      if (i && width >= (w + widths[i - 1]) / 2) selected = layer
    })
    return selected
  }

  function standalone(layer) {
    const nodes = [layer, ...layer.querySelectorAll('*')]
    check(nodes.length <= 4096)
    for (const node of nodes) {
      check(node.namespaceURI === ns && tags.has(node.localName) && (node === layer || node.localName !== 'svg'))
      for (const attr of node.attributes) {
        if (attr.name === 'xmlns' && attr.value === ns) continue
        check(attributes.has(attr.name) && /^[a-zA-Z0-9#.,%_\s+-]+$/.test(attr.value))
      }
    }
    for (const name of ['width', 'height', 'class', 'preserveAspectRatio']) layer.removeAttribute(name)
    return new XMLSerializer().serializeToString(layer)
  }

  for (const image of document.querySelectorAll('img[data-diagram]')) {
    const source = new TextDecoder('utf-8', { fatal: true }).decode(Uint8Array.fromBase64(image.dataset.diagram))
    check(!source.includes('<!') && !source.includes('<?'))
    const doc = new DOMParser().parseFromString(source, 'image/svg+xml')
    const maxWidth = (practice ? 182 : 176) - (image.closest('li') ? 7 : 0)
    const width = Math.min(Number(image.dataset.mm), maxWidth)
    const layer = select(doc.documentElement, width)
    const [, , w, h] = box(layer)
    // An overly tall picture must shrink uniformly even when the browser caps its width.
    const fitted = Math.min(width, 230 * w / h)
    image.style.width = fitted + 'mm'
    image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(standalone(layer))
    image.removeAttribute('data-diagram')
  }
}

module.exports = prepareDiagrams
