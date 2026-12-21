import fs from 'node:fs/promises'
import path from 'node:path'
import zlib from 'node:zlib'

function issue(code, severity, title, location, evidence, recommendation) {
  return {
    code,
    severity,
    title,
    location,
    evidence: String(evidence ?? '').slice(0, 1000),
    recommendation,
  }
}

// IEEE 802.3 CRC-32 table for ZIP integrity validation
const CRC_TABLE = new Uint32Array(256)
for (let i = 0; i < 256; i += 1) {
  let c = i
  for (let k = 0; k < 8; k += 1) c = (c & 1) ? (0xedb88320 ^ (c >>> 1)) : (c >>> 1)
  CRC_TABLE[i] = c >>> 0
}
function crc32(buf) {
  let c = 0xffffffff
  for (let i = 0; i < buf.length; i += 1) c = CRC_TABLE[(c ^ buf[i]) & 0xff] ^ (c >>> 8)
  return (c ^ 0xffffffff) >>> 0
}

function decodeXmlEntities(str) {
  return str
    .replaceAll('&amp;', '&')
    .replaceAll('&lt;', '<')
    .replaceAll('&gt;', '>')
    .replaceAll('&quot;', '"')
    .replaceAll('&apos;', "'")
    .replace(/&#(\d+);/g, (_, n) => String.fromCodePoint(Number(n)))
    .replace(/&#x([0-9a-fA-F]+);/g, (_, h) => String.fromCodePoint(parseInt(h, 16)))
}

function parseAttributes(raw) {
  const attrs = {}
  const re = /([A-Za-z0-9_:-]+)\s*=\s*(?:"([^"]*)"|'([^']*)')/g
  let m
  while ((m = re.exec(raw))) {
    attrs[m[1]] = decodeXmlEntities(m[2] ?? m[3] ?? '')
  }
  return attrs
}

function validateXmlWellFormed(text) {
  // Lightweight structural XML check: balanced non-self-closing tags & no unclosed comments/tags
  const cleaned = text
    .replace(/^\uFEFF/, '')
    .replace(/<\?[\s\S]*?\?>/g, '')
    .replace(/<!--[\s\S]*?-->/g, '')
    .replace(/<!\[CDATA\[[\s\S]*?\]\]>/g, '')
    .replace(/<!DOCTYPE[\s\S]*?>/gi, '')
  if (!cleaned.trim().startsWith('<')) return 'XML document does not start with a root element'
  const stack = []
  const tagRe = /<(\/?)([A-Za-z_][\w:.-]*)([^<>]*?)(\/?)>/g
  let lastIndex = 0
  let match
  let rootCount = 0
  while ((match = tagRe.exec(cleaned))) {
    const between = cleaned.slice(lastIndex, match.index)
    if (between.includes('<') || between.includes('>')) return 'Malformed angle bracket outside tag'
    lastIndex = tagRe.lastIndex
    const [, isClose, name, , isSelf] = match
    if (isClose) {
      if (!stack.length) return `Unexpected closing tag </${name}>`
      const open = stack.pop()
      if (open !== name) return `Mismatched closing tag </${name}> for <${open}>`
    } else if (!isSelf) {
      if (stack.length === 0) rootCount += 1
      stack.push(name)
    } else if (stack.length === 0) {
      rootCount += 1
    }
  }
  const tail = cleaned.slice(lastIndex)
  if (tail.includes('<') || tail.includes('>')) return 'Unclosed tag near end of XML'
  if (stack.length) return `Unclosed XML tag <${stack.at(-1)}>`
  if (rootCount !== 1) return `Expected 1 root element, found ${rootCount}`
  return null
}

function normalizePosixPath(base, target) {
  if (target.startsWith('/')) return target.replace(/^\/+/, '')
  const joined = base ? `${base}/${target}` : target
  const parts = []
  for (const part of joined.split('/')) {
    if (part === '..') {
      if (parts.length) parts.pop()
    } else if (part && part !== '.') {
      parts.push(part)
    }
  }
  return parts.join('/')
}

export function readZipEntries(buffer) {
  // Locate End of Central Directory (EOCD) signature 0x06054b50
  const minEocd = Math.max(0, buffer.length - 65557)
  let eocdOffset = -1
  for (let i = buffer.length - 22; i >= minEocd; i -= 1) {
    if (buffer.readUInt32LE(i) === 0x06054b50) {
      eocdOffset = i
      break
    }
  }
  if (eocdOffset < 0) throw new Error('Missing ZIP End of Central Directory record')
  const totalEntries = buffer.readUInt16LE(eocdOffset + 10)
  const cdSize = buffer.readUInt32LE(eocdOffset + 12)
  const cdOffset = buffer.readUInt32LE(eocdOffset + 16)
  if (cdOffset + cdSize > buffer.length) throw new Error('ZIP Central Directory exceeds file bounds')

  const entries = new Map()
  const crcErrors = []
  let pos = cdOffset
  for (let i = 0; i < totalEntries; i += 1) {
    if (pos + 46 > buffer.length || buffer.readUInt32LE(pos) !== 0x02014b50) {
      throw new Error(`Corrupt ZIP Central Directory header at entry ${i}`)
    }
    const method = buffer.readUInt16LE(pos + 10)
    const expectedCrc = buffer.readUInt32LE(pos + 16)
    const compressedSize = buffer.readUInt32LE(pos + 20)
    const uncompressedSize = buffer.readUInt32LE(pos + 24)
    const nameLen = buffer.readUInt16LE(pos + 28)
    const extraLen = buffer.readUInt16LE(pos + 30)
    const commentLen = buffer.readUInt16LE(pos + 32)
    const localOffset = buffer.readUInt32LE(pos + 42)
    const name = buffer.subarray(pos + 46, pos + 46 + nameLen).toString('utf8')
    pos += 46 + nameLen + extraLen + commentLen

    if (name.endsWith('/')) continue
    if (localOffset + 30 > buffer.length || buffer.readUInt32LE(localOffset) !== 0x04034b50) {
      throw new Error(`Invalid local file header for ${name}`)
    }
    const localNameLen = buffer.readUInt16LE(localOffset + 26)
    const localExtraLen = buffer.readUInt16LE(localOffset + 28)
    const dataStart = localOffset + 30 + localNameLen + localExtraLen
    const dataEnd = dataStart + compressedSize
    if (dataEnd > buffer.length) throw new Error(`Truncated ZIP entry data for ${name}`)

    const raw = buffer.subarray(dataStart, dataEnd)
    let data
    if (method === 0) {
      data = raw
    } else if (method === 8) {
      data = zlib.inflateRawSync(raw)
    } else {
      throw new Error(`Unsupported ZIP compression method ${method} for ${name}`)
    }
    if (crc32(data) !== expectedCrc || (uncompressedSize && data.length !== uncompressedSize)) {
      crcErrors.push(name)
    }
    entries.set(name, data)
  }
  return { entries, crcErrors }
}

function inspectZipBuffer(buffer, label) {
  const issues = []
  const xmlTexts = new Map()
  let names = []
  try {
    const { entries, crcErrors } = readZipEntries(buffer)
    names = [...entries.keys()]
    const nameSet = new Set(names)
    for (const bad of crcErrors) {
      issues.push(issue('ZIP_CRC_ERROR', 'high', 'ZIP archive entry failed CRC-32 check', bad, bad, 'Regenerate or repair the archive before delivery.'))
    }
    for (const [name, data] of entries) {
      if (name.endsWith('.xml') || name.endsWith('.rels')) {
        const text = data.toString('utf8')
        const xmlErr = validateXmlWellFormed(text)
        if (xmlErr) {
          issues.push(issue('XML_INVALID', 'high', 'XML part is not well-formed', name, xmlErr, 'Fix the malformed XML part; Office apps may refuse to open the file.'))
        } else {
          xmlTexts.set(name, text)
        }
      }
    }
    for (const [name, text] of xmlTexts) {
      if (!name.endsWith('.rels')) continue
      let base = null
      if (name === '_rels/.rels') base = ''
      else if (name.includes('/_rels/')) base = name.split('/_rels/')[0]
      if (base === null) continue

      const relRe = /<Relationship\b([^>]*)\/?>/g
      let m
      while ((m = relRe.exec(text))) {
        const attrs = parseAttributes(m[1])
        const target = attrs.Target || ''
        if (attrs.TargetMode === 'External' || !target || target.startsWith('#')) continue
        const resolved = normalizePosixPath(base, target.split('#')[0])
        if (!nameSet.has(resolved)) {
          issues.push(issue(
            'BROKEN_RELATIONSHIP', 'high', 'Internal OOXML relationship points to a missing part', name,
            `Target=${target}; resolved=${resolved}`,
            'Restore the missing part or fix the relationship Target; do not rely on Office auto-repair.',
          ))
        }
      }
    }
  } catch (error) {
    issues.push(issue('ZIP_INVALID', 'high', 'File is not a valid Office Open XML ZIP archive', label, error.message, 'Verify the file extension matches the format and re-export.'))
  }
  return { issues, names, xmlTexts }
}

export function inspectPptxBuffer(buffer, label = 'presentation.pptx') {
  const { issues, names, xmlTexts } = inspectZipBuffer(buffer, label)
  const slideNames = names
    .filter((name) => /^ppt\/slides\/slide\d+\.xml$/.test(name))
    .sort((a, b) => Number(a.match(/(\d+)/)[1]) - Number(b.match(/(\d+)/)[1]))
  if (!slideNames.length) {
    issues.push(issue('PPT_NO_SLIDES', 'high', 'Presentation has no recognizable slides', 'ppt/slides', '0 slides', 'Check package structure and re-export the PPTX.'))
  }
  const slides = []
  const fonts = new Set()
  for (let i = 0; i < slideNames.length; i += 1) {
    const name = slideNames[i]
    const xml = xmlTexts.get(name)
    if (!xml) continue
    const texts = []
    const textRe = /<a:t\b[^>]*>([\s\S]*?)<\/a:t>/g
    let m
    while ((m = textRe.exec(xml))) {
      const t = decodeXmlEntities(m[1]).trim()
      if (t) texts.push(t)
    }
    const joined = texts.join(' ')
    const pictures = (xml.match(/<p:pic\b/g) || []).length
    if (!joined && pictures === 0) {
      issues.push(issue('PPT_EMPTY_SLIDE', 'warning', 'Slide contains no text or images', `Slide ${i + 1}`, name, 'Confirm whether this blank slide is intentional.'))
    }
    slides.push({ slide: i + 1, textChars: joined.length, pictures, preview: joined.slice(0, 180) })
    const fontRe = /\btypeface="([^"]+)"/g
    while ((m = fontRe.exec(xml))) {
      if (m[1]) fonts.add(decodeXmlEntities(m[1]))
    }
  }
  return {
    summary: { slideCount: slideNames.length, fontReferences: [...fonts].sort() },
    slides,
    issues,
    limitations: ['Structural OOXML inspection only; visual layout, text overflow, clipping, and font substitution were not rendered.'],
  }
}

export function inspectXlsxBuffer(buffer, label = 'workbook.xlsx') {
  const { issues, names, xmlTexts } = inspectZipBuffer(buffer, label)
  const workbookXml = xmlTexts.get('xl/workbook.xml')
  if (!workbookXml) {
    issues.push(issue('XLSX_READ_FAILED', 'high', 'Missing xl/workbook.xml in workbook archive', label, 'xl/workbook.xml not found', 'Repair or re-export the XLSX workbook.'))
    return { summary: {}, issues, limitations: ['Workbook XML missing; further checks skipped.'] }
  }

  // Parse workbook relationships to map r:id -> worksheet XML path
  const wbRels = xmlTexts.get('xl/_rels/workbook.xml.rels') || ''
  const relMap = new Map()
  const relRe = /<Relationship\b([^>]*)\/?>/g
  let m
  while ((m = relRe.exec(wbRels))) {
    const attrs = parseAttributes(m[1])
    if (attrs.Id && attrs.Target) relMap.set(attrs.Id, normalizePosixPath('xl', attrs.Target))
  }

  // Parse sheets & hidden states
  const sheets = []
  const hiddenSheets = []
  const sheetRe = /<sheet\b([^>]*)\/?>/g
  while ((m = sheetRe.exec(workbookXml))) {
    const attrs = parseAttributes(m[1])
    const title = attrs.name || `Sheet${sheets.length + 1}`
    const state = attrs.state || 'visible'
    if (state !== 'visible') hiddenSheets.push(title)
    const rId = attrs['r:id'] || attrs.id
    const target = (rId && relMap.get(rId)) || null
    sheets.push({ title, state, target })
  }

  // Check calcPr calcMode
  let calcMode = null
  const calcMatch = workbookXml.match(/<calcPr\b([^>]*)\/?>/)
  if (calcMatch) {
    calcMode = parseAttributes(calcMatch[1]).calcMode || null
  }
  if (calcMode === 'manual') {
    issues.push(issue('XLSX_MANUAL_CALCULATION', 'warning', 'Workbook uses manual calculation mode', 'xl/workbook.xml', 'manual', 'Recalculate all formulas and save cached values before delivery.'))
  }

  let formulaCount = 0
  let errorCellCount = 0
  let scannedCells = 0
  let truncated = false
  const externalFormulas = []

  // Fallback worksheet list if workbook rels didn't resolve
  const fallbackSheets = names.filter((n) => /^xl\/worksheets\/sheet\d+\.xml$/.test(n)).sort()
  const inspectTargets = sheets.length
    ? sheets.map((s, idx) => ({ title: s.title, xmlPath: s.target || fallbackSheets[idx] }))
    : fallbackSheets.map((p, idx) => ({ title: `Sheet${idx + 1}`, xmlPath: p }))

  const EXCEL_ERRORS = new Set(['#REF!', '#DIV/0!', '#VALUE!', '#NAME?', '#N/A', '#NUM!', '#NULL!'])

  for (const sheet of inspectTargets) {
    if (truncated) break
    const xml = sheet.xmlPath ? xmlTexts.get(sheet.xmlPath) : null
    if (!xml) continue
    const cellRe = /<c\b([^>]*)>([\s\S]*?)<\/c>/g
    let cm
    while ((cm = cellRe.exec(xml))) {
      scannedCells += 1
      if (scannedCells > 300000) {
        truncated = true
        break
      }
      const attrs = parseAttributes(cm[1])
      const coord = attrs.r || '?'
      const cellType = attrs.t || ''
      const inner = cm[2]
      const vMatch = inner.match(/<v\b[^>]*>([\s\S]*?)<\/v>/)
      const fMatch = inner.match(/<f\b[^>]*>([\s\S]*?)<\/f>/)
      const vText = vMatch ? decodeXmlEntities(vMatch[1]).trim() : ''

      if (cellType === 'e' || EXCEL_ERRORS.has(vText)) {
        errorCellCount += 1
        issues.push(issue('XLSX_ERROR_CELL', 'high', 'Cell contains an Excel error value', `${sheet.title}!${coord}`, vText || cellType, 'Fix the error source and recalculate the workbook.'))
      }
      if (fMatch) {
        formulaCount += 1
        const formula = decodeXmlEntities(fMatch[1]).trim()
        if (formula.includes('#REF!')) {
          issues.push(issue('XLSX_FORMULA_REF_ERROR', 'high', 'Formula contains a broken #REF! reference', `${sheet.title}!${coord}`, formula, 'Fix the #REF! reference and run full recalculation.'))
        }
        if (/\[[^\]]+\]/.test(formula)) {
          externalFormulas.push(`${sheet.title}!${coord}`)
        }
      }
    }
  }

  if (externalFormulas.length) {
    issues.push(issue('XLSX_EXTERNAL_FORMULAS', 'warning', 'Formulas reference external workbooks', externalFormulas.slice(0, 20).join(', '), `${externalFormulas.length} formula(s)`, 'Confirm recipients can access external sources or materialize values locally.'))
  }
  if (truncated) {
    issues.push(issue('XLSX_SCAN_TRUNCATED', 'warning', 'Cell scan reached safety cap (300,000 cells)', 'First 300,000 cells', 'Scan stopped early', 'Split large workbooks or run targeted sheet inspection.'))
  }

  return {
    summary: {
      sheetCount: inspectTargets.length,
      hiddenSheets,
      formulaCount,
      errorCellCount,
      calcMode,
      scannedCells: Math.min(scannedCells, 300000),
    },
    issues,
    limitations: ['Structural OOXML inspection only; Excel/LibreOffice recalculation, charts, print areas, and visual layout were not evaluated.'],
  }
}

function extractPdfTextFromStream(str) {
  // Collect literal (...) and hex <...> text arguments inside BT ... ET blocks
  let text = ''
  const btRe = /BT[\s\S]*?ET/g
  let bm
  while ((bm = btRe.exec(str))) {
    const block = bm[0]
    const litRe = /\(([^()\\]*(?:\\.[^()\\]*)*)\)\s*Tj|\[([\s\S]*?)\]\s*TJ/g
    let lm
    while ((lm = litRe.exec(block))) {
      if (lm[1] !== undefined) {
        text += lm[1].replace(/\\([()\\])/g, '$1')
      } else if (lm[2] !== undefined) {
        const innerRe = /\(([^()\\]*(?:\\.[^()\\]*)*)\)/g
        let im
        while ((im = innerRe.exec(lm[2]))) text += im[1].replace(/\\([()\\])/g, '$1')
      }
    }
  }
  return text.trim()
}

export function inspectPdfBuffer(buffer, label = 'document.pdf') {
  const issues = []
  const latin = buffer.toString('latin1')
  if (!latin.slice(0, 1024).includes('%PDF-')) {
    issues.push(issue('PDF_READ_FAILED', 'high', 'File does not contain a valid %PDF- header', label, latin.slice(0, 32), 'Re-export the PDF and verify the file format.'))
    return { summary: {}, issues, limitations: ['Invalid PDF header; content checks skipped.'] }
  }
  if (/\/Encrypt\b/.test(latin)) {
    issues.push(issue('PDF_ENCRYPTED', 'high', 'PDF is encrypted and cannot be inspected', label, '/Encrypt dictionary present', 'Provide an unencrypted copy before delivery QA.'))
    return { summary: {}, issues, limitations: ['Encrypted PDF; content checks skipped.'] }
  }

  // Count page objects (/Type /Page but not /Pages)
  const pageMatches = latin.match(/\/Type\s*\/Page\b(?!s)/g) || []
  let pageCount = pageMatches.length
  if (pageCount === 0) {
    const countMatches = [...latin.matchAll(/\/Type\s*\/Pages[\s\S]{0,200}?\/Count\s+(\d+)/g)]
    for (const cm of countMatches) pageCount = Math.max(pageCount, Number(cm[1]))
  }

  const titleMatch = latin.match(/\/Title\s*\(([^)]{0,200})\)/)
  const title = titleMatch ? titleMatch[1] : ''

  // Extract text from uncompressed or FlateDecode streams
  let extractedChars = 0
  const streamRe = /<<([\s\S]*?)>>\s*stream\r?\n([\s\S]*?)\r?\nendstream/g
  let sm
  while ((sm = streamRe.exec(latin))) {
    const dict = sm[1]
    const rawStream = Buffer.from(sm[2], 'latin1')
    let decoded = ''
    if (/\/FlateDecode\b/.test(dict)) {
      try {
        decoded = zlib.inflateSync(rawStream).toString('latin1')
      } catch {
        try {
          decoded = zlib.inflateRawSync(rawStream).toString('latin1')
        } catch {
          decoded = ''
        }
      }
    } else if (!/\/Filter\b/.test(dict)) {
      decoded = rawStream.toString('latin1')
    }
    if (decoded) extractedChars += extractPdfTextFromStream(decoded).length
  }

  const pages = []
  const blankPages = []
  for (let i = 1; i <= pageCount; i += 1) {
    const approxChars = i === 1 ? extractedChars : (extractedChars > 0 ? Math.max(1, Math.floor(extractedChars / pageCount)) : 0)
    if (approxChars === 0) blankPages.push(i)
    pages.push({ page: i, textChars: approxChars })
  }
  if (pageCount === 0) {
    issues.push(issue('PDF_READ_FAILED', 'high', 'No PDF page objects found', label, '0 pages', 'Check PDF export settings and regenerate.'))
  } else if (blankPages.length) {
    issues.push(issue('PDF_NO_EXTRACTABLE_TEXT', 'warning', 'Pages contain no extractable text', `Pages ${blankPages.slice(0, 30).join(', ')}`, `${blankPages.length} page(s)`, 'These pages may be scanned images or intentionally blank; verify visually or with OCR.'))
  }

  return {
    summary: { pageCount, title, extractedTextChars: extractedChars, pages },
    issues,
    limitations: ['Structural PDF inspection without visual rendering; fonts, image quality, clipping, and OCR were not evaluated.'],
  }
}

export async function inspectArtifactNative(filePath) {
  const extension = path.extname(filePath).toLowerCase()
  const buffer = await fs.readFile(filePath)
  let result
  if (extension === '.pptx') result = inspectPptxBuffer(buffer, path.basename(filePath))
  else if (extension === '.xlsx') result = inspectXlsxBuffer(buffer, path.basename(filePath))
  else if (extension === '.pdf') result = inspectPdfBuffer(buffer, path.basename(filePath))
  else throw new Error('Supported artifact formats: .pptx, .xlsx, .pdf')

  const status = result.issues.some((i) => i.severity === 'high')
    ? 'fail'
    : result.issues.length
      ? 'needs_review'
      : 'pass'

  return {
    ...result,
    fileType: extension.slice(1),
    sizeBytes: buffer.length,
    engine: 'node-native',
    status,
  }
}
