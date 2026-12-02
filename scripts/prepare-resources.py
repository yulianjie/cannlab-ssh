from pathlib import Path
import gzip, hashlib, shutil, sys
from PIL import Image, ImageDraw

root = Path(__file__).resolve().parent.parent
build = root / 'build'
assets = root / 'assets'
node = Path(sys.argv[1] if len(sys.argv) > 1 else shutil.which('node'))
nodezip = build / 'node.gz'
nodehash = hashlib.sha256(node.read_bytes()).hexdigest()
cached_hash = build / 'node.gz.sha256'
if not nodezip.exists() or not cached_hash.exists() or cached_hash.read_text().strip() != nodehash:
    with node.open('rb') as source, gzip.open(nodezip, 'wb', compresslevel=9) as target:
        shutil.copyfileobj(source, target)
    cached_hash.write_text(nodehash, encoding='ascii')

scale = 4
icon = Image.new('RGBA', (256 * scale, 256 * scale))
draw = ImageDraw.Draw(icon)
draw.ellipse((8*scale,8*scale,248*scale,248*scale), fill='#644edf')
draw.line([(75*scale,70*scale),(41*scale,113*scale),(75*scale,156*scale)], fill='white', width=19*scale, joint='curve')
draw.line([(179*scale,70*scale),(213*scale,113*scale),(179*scale,156*scale)], fill='white', width=19*scale, joint='curve')
draw.line((95*scale,92*scale,160*scale,92*scale), fill='white', width=17*scale)
draw.line((95*scale,133*scale,160*scale,133*scale), fill='white', width=17*scale)
draw.ellipse((156*scale,158*scale,249*scale,251*scale), fill='white')
draw.ellipse((171*scale,173*scale,234*scale,236*scale), fill='#21a46b')
icon = icon.resize((256, 256), Image.Resampling.LANCZOS)
icon.save(assets/'app.png')
icon.save(assets/'app.ico', sizes=[(16,16),(20,20),(24,24),(32,32),(40,40),(48,48),(64,64),(128,128),(256,256)])

sha = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
nodehash, backendhash, dpapihash = sha(node), sha(build/'tunnel.cjs'), sha(root/'resources/dpapi.ps1')
(build/'BuildResources.cs').write_text('''namespace CannlabTunnel {
  static class BuildResources {
    public const string BuildId = "1.1.11-%s";
    public const string NodeHash = "%s";
    public const string BackendHash = "%s";
    public const string DpapiHash = "%s";
  }
}
''' % (backendhash[:12], nodehash, backendhash, dpapihash), encoding='utf-8')
print('Prepared standalone runtime resources; no account data embedded.')
