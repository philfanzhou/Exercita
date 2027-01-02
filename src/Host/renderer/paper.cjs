// A4 dimensions in millimetres. Measure figures and choices inside the hanging number.
const side = 8, top = 28, bottom = 12, indent = 8
const bodyWidth = 210 - 2 * side
const contentWidth = bodyWidth - indent
const bodyHeight = 297 - top - bottom
const serif = '"Noto Serif SC","Noto Serif CJK SC","SimSun","Cambria Math","Segoe UI Symbol",serif'
const sans = '"Microsoft YaHei","Noto Sans CJK SC",sans-serif'
const subjects = ['', '语文', '数学', '英语', '物理', '化学', '生物', '历史', '地理', '政治']
const grades = ['', '一年级', '二年级', '三年级', '四年级', '五年级', '六年级',
  '七年级', '八年级', '九年级', '高一', '高二', '高三']

const styles = `
  @page{size:A4;margin:${top}mm ${side}mm ${bottom}mm}
  *{box-sizing:border-box}
  body{margin:0;font:11.5pt/1.76 ${serif};color:#17292d}
  section{padding:2mm 0 0 ${indent}mm;break-inside:avoid;margin-bottom:5mm}
  strong{display:inline-block;width:${indent}mm;margin-left:-${indent}mm;color:#145c57;font:bold 12.5pt Georgia,serif}
  section:nth-of-type(n+100) strong{font-size:9.5pt}
  .stem,li{white-space:pre-wrap;overflow-wrap:anywhere}
  math{font-family:math}
  img{height:auto;max-width:100%;max-height:230mm;vertical-align:middle;object-fit:contain}
  section>img{display:block;margin:2mm auto;break-inside:avoid}
  .figure-row{display:flex;align-items:center;justify-content:center;gap:6mm;margin:2mm 0;break-inside:avoid}
  .figure-row>img{flex:none}
  .stem.illustrated{display:flow-root;text-wrap:pretty}
  .stem.illustrated>img:first-child{float:right;margin-left:5mm}
  ul{list-style:none;padding:0;margin:2mm 0 0}
  ul:empty{display:none}
  li{margin:1mm 0}
  ul.packed{display:grid;gap:1mm 5mm;align-items:center;grid-template-columns:repeat(var(--columns),minmax(max-content,1fr))}
  ul.packed.single-row{grid-template-columns:repeat(var(--columns),max-content);justify-content:space-between}
  ul.packed li{margin:0;break-inside:avoid}
  .work{height:14mm}
  /* Keep a printable end annotation even when the requested space is zero. */
  .answer-space{display:block;clear:both;min-height:1px}
`

// Chromium repeats these templates in a separate document, without the body styles.
function printTemplates({ questions, subject, practice, title }, escape) {
  const grade = questions[0]?.grade
  const level = questions.every(q => q.grade === grade) ? grades[grade] : ''
  const label = subjects[subject] ? (level || '') + subjects[subject] + '　·　' : ''
  const name = String(title ?? '').trim().replace(/\s+/g, ' ')
  // Long titles may use three lines. Stack the two fields to keep the title clear of the QR.
  const long = name.length > 28
  const size = name.length <= 14 ? 18 : name.length <= 20 ? 13 : name.length <= 60 ? 10.5 : 9
  const common = `
    <style>
      #header,#footer{padding:0!important}
      .paper{position:absolute;left:${side}mm;right:${side}mm;font:9.5pt ${sans};color:#415b59;-webkit-print-color-adjust:exact}
      .line{display:flex;align-items:center;justify-content:space-between}
    </style>`
  const headerTemplate = common + `
    <div class="paper" style="top:6mm;right:${practice ? 38 : side}mm">
      <div class="line" style="height:8.2mm;box-sizing:border-box;padding-bottom:2mm;border-bottom:.7pt solid #40736c">
        <div style='display:flex;align-items:center;gap:2mm;font:bold 11.5pt ${serif};color:#105851;letter-spacing:1.25pt'>
          <svg width="6.4mm" height="5.4mm" viewBox="0 0 32 27">
            <path d="M1 4Q9 3 16 9Q23 3 31 4V22Q23 21 16 26Q9 21 1 22Z" fill="#175a57"/>
            <path d="M16 10V26M5 10L12 12M5 15L12 17M20 12L27 10M20 17L27 15" stroke="white" stroke-width="1.6"/>
          </svg>若愚智库
        </div>
        <span>${label}${practice ? '错题重练' : '作业题单'}</span>
      </div>
      <div class="line" style="height:13.5mm;gap:3mm">
        <div style='font:bold ${size}pt/1.16 ${serif};color:#152c2b;line-break:anywhere'>${escape(name)}</div>
        <div style="display:flex;flex-direction:${long ? 'column' : 'row'};gap:${long ? 1 : 6}mm;white-space:nowrap">
          <span>姓名 <u style="display:inline-block;width:24mm;border-bottom:.55pt solid #738482"></u></span>
          <span>日期 <u style="display:inline-block;width:24mm;border-bottom:.55pt solid #738482"></u></span>
        </div>
      </div>
    </div>`
  const footerTemplate = common + `
    <div class="paper line" style="bottom:6mm;border-top:.45pt solid #bbcac8;padding-top:1.4mm;font-size:8.5pt">
      <div style="margin-left:${practice ? 36 : 0}mm">共 ${questions.length} 题${practice ? '　　拍照时请保留整页' : ''}</div>
      <div><b class="pageNumber"></b> / <span class="totalPages"></span></div>
    </div>`
  return { displayHeaderFooter: true, headerTemplate, footerTemplate }
}

module.exports = { layout: { contentWidth, bodyHeight, bodyWidth, side }, styles, printTemplates }
