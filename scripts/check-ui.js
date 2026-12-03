// Kiểm tra nhanh GitLabMR/ui.html trước khi build / tag: 1 lỗi JS làm trắng cả app (v1.9.11 đã dính).
//   node scripts/check-ui.js      -> thoát mã 1 nếu có lỗi
const fs = require('fs'), path = require('path'), vm = require('vm');
const file = path.join(__dirname, '..', 'GitLabMR', 'ui.html');
const html = fs.readFileSync(file, 'utf8');
const errs = [];

// 1. Cú pháp từng khối <script>
let n = 0;
for (const m of html.matchAll(/<script>([\s\S]*?)<\/script>/g)) {
  n++;
  try { new vm.Script(m[1], { filename: `ui.html#script${n}` }); }
  catch (e) { errs.push(`script ${n}: ${e.message}`); }
}
if (!n) errs.push('không thấy khối <script> nào');

// 2. Thẻ div đóng / mở khớp nhau (bỏ phần script + comment)
const body = html.replace(/<script>[\s\S]*?<\/script>/g, '').replace(/<!--[\s\S]*?-->/g, '');
const open = (body.match(/<div[\s>]/g) || []).length, close = (body.match(/<\/div>/g) || []).length;
if (open !== close) errs.push(`div không khớp: ${open} mở / ${close} đóng`);

// 3. id trùng nhau trong phần HTML (getElementById sẽ lấy nhầm)
const seen = new Map();
for (const m of body.matchAll(/\sid="([^"]+)"/g)) seen.set(m[1], (seen.get(m[1]) || 0) + 1);
for (const [id, c] of seen) if (c > 1) errs.push(`id trùng: #${id} (${c} lần)`);

// 4. Mọi $('#id') trong script phải có id tương ứng trong HTML (bỏ id tạo động trong script)
const dyn = new Set([...html.matchAll(/id="([^"$]+)"/g)].map(m => m[1]));
const miss = new Set();
for (const m of html.matchAll(/\$\('#([A-Za-z][\w-]*)'\)/g)) if (!dyn.has(m[1])) miss.add(m[1]);
if (miss.size) errs.push('$(\'#id\') không có trong HTML: ' + [...miss].join(', '));

if (errs.length) { console.error('ui.html LỖI:\n - ' + errs.join('\n - ')); process.exit(1); }
console.log(`ui.html OK (${n} script, ${open} div, ${seen.size} id)`);
