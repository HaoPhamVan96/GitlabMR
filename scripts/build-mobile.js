// Dựng bản điện thoại (PWA) từ BẢN SAO của GitLabMR/ui.html – không sửa file gốc, bản desktop không đổi gì.
//   node scripts/build-mobile.js            -> publish/mobile/ (index.html, manifest, sw.js, icon)
// GitHub Pages: .github/workflows/pages.yml chạy script này rồi đưa publish/mobile lên.
const fs = require('fs'), path = require('path'), vm = require('vm');
const root = path.join(__dirname, '..');
const read = f => fs.readFileSync(path.join(root, f), 'utf8');
const out = path.join(root, 'publish', 'mobile');

let html = read('GitLabMR/ui.html');
const version = (/<Version>([^<]+)<\/Version>/.exec(read('GitLabMR/GitLabMR.csproj')) || [])[1] || '';

// Cầu nối: ui.html gọi window.external (Photino) -> bản sao gọi window.GLMR (mobile/backend.js)
const n = (html.match(/window\.external/g) || []).length;
if (!/window\.external\?\.sendMessage/.test(html) || !/window\.external\?\.receiveMessage/.test(html))
  throw new Error(`ui.html: không thấy window.external?.sendMessage / receiveMessage (${n} chỗ) – kiểm tra lại cầu nối trước khi dựng bản mobile`);
html = html.replace(/window\.external/g, 'window.GLMR');

const head = `
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,viewport-fit=cover,interactive-widget=resizes-content">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="mobile-web-app-capable" content="yes">
<meta name="apple-mobile-web-app-status-bar-style" content="default">
<meta name="apple-mobile-web-app-title" content="GitLab MR">
<meta name="theme-color" content="#f4f5f7" media="(prefers-color-scheme: light)">
<meta name="theme-color" content="#16171b" media="(prefers-color-scheme: dark)">
<link rel="manifest" href="manifest.webmanifest">
<link rel="apple-touch-icon" href="icon.png">
<link rel="icon" href="icon.png">`;
if (!html.includes('<meta charset="utf-8">')) throw new Error('ui.html: không thấy <meta charset> để chèn thẻ mobile');
html = html.replace('<meta charset="utf-8">', '<meta charset="utf-8">' + head);

// CSS mobile chèn SAU style gốc để ghi đè
const css = read('mobile/mobile.css');
const i = html.indexOf('</style>');
if (i < 0) throw new Error('ui.html: không thấy </style>');
html = html.slice(0, i + 8) + `\n<style>\n${css}\n</style>` + html.slice(i + 8);

// backend chạy TRƯỚC script của ui.html (ui gọi receiveMessage + send('ready') ngay khi chạy)
const js = read('mobile/backend.js');
new vm.Script(js, { filename: 'mobile/backend.js' }); // lỗi cú pháp thì dừng luôn
const s = html.indexOf('<script>');
if (s < 0) throw new Error('ui.html: không thấy <script>');
const sw = `if('serviceWorker' in navigator)addEventListener('load',()=>navigator.serviceWorker.register('sw.js').catch(()=>{}));`;
html = html.slice(0, s) + `<script>window.GLMR_VERSION=${JSON.stringify(version)};\n${js}\n${sw}</script>\n` + html.slice(s);

fs.rmSync(out, { recursive: true, force: true });
fs.mkdirSync(out, { recursive: true });
fs.writeFileSync(path.join(out, 'index.html'), html);
fs.copyFileSync(path.join(root, 'GitLabMR', 'assets', 'icon.png'), path.join(out, 'icon.png'));
fs.mkdirSync(path.join(out, 'vendor'));
for (const f of ['jsQR.js', 'jsQR.LICENSE']) fs.copyFileSync(path.join(root, 'mobile', 'vendor', f), path.join(out, 'vendor', f)); // đọc QR (Apache-2.0), chỉ tải khi bấm Quét
fs.writeFileSync(path.join(out, 'manifest.webmanifest'), JSON.stringify({
  name: 'GitLab MR', short_name: 'GitLab MR', start_url: './', scope: './', display: 'standalone',
  background_color: '#f4f5f7', theme_color: '#4f5bd5', lang: 'vi',
  icons: [{ src: 'icon.png', sizes: '1024x1024', type: 'image/png', purpose: 'any' }],
}, null, 2));
// Service worker: ưu tiên mạng (luôn lấy bản mới), mất mạng thì mở bản đã lưu. Không đụng request tới GitLab.
fs.writeFileSync(path.join(out, 'sw.js'), `const C='glmr-${version}';
self.addEventListener('install',e=>{self.skipWaiting();e.waitUntil(caches.open(C).then(c=>c.addAll(['./','index.html','icon.png','manifest.webmanifest'])));});
self.addEventListener('activate',e=>e.waitUntil(caches.keys().then(k=>Promise.all(k.filter(x=>x!==C).map(x=>caches.delete(x)))).then(()=>self.clients.claim())));
self.addEventListener('fetch',e=>{const u=new URL(e.request.url);if(e.request.method!=='GET'||u.origin!==location.origin)return;
e.respondWith(fetch(e.request).then(r=>{const cp=r.clone();caches.open(C).then(c=>c.put(e.request,cp));return r;}).catch(()=>caches.match(e.request).then(r=>r||caches.match('index.html'))));});
`);
console.log(`OK -> ${path.relative(root, out)} (v${version})`);
