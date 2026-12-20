// Optional maintainer tool. The checked-in resources are sufficient to build the app.
// Run with lucide 1.8.0 and sharp 0.35.6 available to Node.js.
const fs = require('node:fs')
const path = require('node:path')
const lucide = require('lucide')
const sharp = require('sharp')
const target = path.join(__dirname, '..', 'icons')
const ink = '#425B61', teal = '#086F65'
const colors = {
  MapPin: '#056F67', Zap: '#A25A17', Swords: '#B35348', Palette: '#795494', ShieldCheck: '#416BA0',
  FolderOpen: ink, RefreshCw: ink, Package: ink, Play: 'white', Download: teal, CircleCheck: teal,
  CircleHelp: '#D4F3EE', TriangleAlert: '#9A5414', Gamepad2: ink, Puzzle: ink, Monitor: ink,
  Orbit: '#A0F5DC', ArrowRight: teal
}

function svg(name, color, tile) {
  const nodes = lucide[name].map(([tag, attrs]) =>
    `<${tag} ${Object.entries(attrs).map(([k,v]) => `${k}="${v}"`).join(' ')}/>`).join('')
  const bg = tile ? '<rect x="-4" y="-4" width="32" height="32" rx="8" fill="#103E42" stroke="none"/>' : ''
  return Buffer.from(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="${tile ? '-4 -4 32 32':'0 0 24 24'}"
    stroke="${color}" color="${color}" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"
    fill="none" width="512" height="512">${bg}${nodes}</svg>`)
}
async function generate() {
  fs.mkdirSync(target, {recursive:true})
  for (const [name,color] of Object.entries(colors)) {
    await sharp(svg(name,color,false)).resize(name === 'Orbit' ? 160 : 96).png().toFile(path.join(target, name+'.png'))
  }
  const sizes = [16,24,32,48,64,128,256]
  const raw = svg('Orbit', colors.Orbit, true)
  const header = Buffer.alloc(6 + sizes.length * 16)
  header.writeUInt16LE(1, 2)
  header.writeUInt16LE(sizes.length, 4)
  let offset = header.length
  const data = [header]
  for (const [index,size] of sizes.entries()) {
    const bytes = await sharp(raw).resize(size).png().toBuffer()
    data.push(bytes)
    const i = 6 + 16 * index
    header[i] = header[i+1] = size % 256
    header.writeUInt16LE(1, i+4)
    header.writeUInt16LE(32, i+6)
    header.writeUInt32LE(bytes.length, i+8)
    header.writeUInt32LE(offset, i+12)
    offset += bytes.length
  }
  fs.writeFileSync(path.join(target, 'Mio.ico'), Buffer.concat(data))
}
generate().catch(e => { console.error(e); process.exitCode = 1 })
