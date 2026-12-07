// 一批 HTTP 接口新旧回包对比(12-05 去上游代码第 4 批起用:HttpServerSystem 拆分重写后,只读接口的回包要逐字节一致)。
// 用法:
//   node tools/regress/http-diff.mjs dump <端口> <请求表.json> <输出.json>
//     请求表:[{"path":"/probe_cell","body":{"x":900,"y":478}}, {"path":"/item_info","query":"name=木剑"}, …]
//     body 省略 = GET;每条间隔 150ms。
//   node tools/regress/http-diff.mjs diff <旧.json> <新.json>
//     逐条比状态码和回包:原文相同=SAME;JSON 键/顺序/类型不同=FORMAT(算失败);只有值不同=VALUE(列出来人工看,时间/怪的位置会变)
import fs from 'fs';
const [mode, a, b, c] = process.argv.slice(2);
const nap = ms => new Promise(r => setTimeout(r, ms));

if (mode === 'dump') {
  const reqs = JSON.parse(fs.readFileSync(b, 'utf8'));
  const out = [];
  for (const q of reqs) {
    const url = `http://127.0.0.1:${a}${q.path}${q.query ? '?' + q.query : ''}`;
    const opts = q.body === undefined ? {} : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: typeof q.body === 'string' ? q.body : JSON.stringify(q.body) };
    let status = -1, text = '';
    try { const r = await fetch(url, opts); status = r.status; text = await r.text(); } catch (e) { text = 'FETCH_ERROR ' + e; }
    out.push({ path: q.path, query: q.query, body: q.body, status, text });
    await nap(q.wait ?? 150);
  }
  fs.writeFileSync(c, JSON.stringify(out, null, 1));
  console.log(`存了 ${out.length} 条 -> ${c}`);
  process.exit(0);
}
if (mode !== 'diff') { console.log('用法见文件头'); process.exit(2); }

const kind = v => v === null ? 'null' : Array.isArray(v) ? 'array' : typeof v;
function walk(x, y, p, shape, values) {
  const kx = kind(x), ky = kind(y);
  if (kx !== ky) { (kx === 'null' || ky === 'null' ? values : shape).push(`${p}: ${kx} -> ${ky}`); return; }
  if (kx === 'object') {
    const ka = Object.keys(x), kb = Object.keys(y);
    const miss = ka.filter(k => !(k in y)), extra = kb.filter(k => !(k in x));
    if (miss.length) shape.push(`${p}: 少了 ${miss.join(',')}`);
    if (extra.length) shape.push(`${p}: 多了 ${extra.join(',')}`);
    const common = ka.filter(k => k in y);
    if (common.join('|') !== kb.filter(k => k in x).join('|')) shape.push(`${p}: 键顺序变了`);
    for (const k of common) walk(x[k], y[k], `${p}.${k}`, shape, values);
  } else if (kx === 'array') {
    if (x.length !== y.length) values.push(`${p}: 长度 ${x.length} -> ${y.length}`);
    for (let i = 0; i < Math.min(x.length, y.length); i++) walk(x[i], y[i], `${p}[${i}]`, shape, values);
  } else if (x !== y) values.push(`${p}: ${JSON.stringify(x).slice(0, 50)} -> ${JSON.stringify(y).slice(0, 50)}`);
}
const A = JSON.parse(fs.readFileSync(a, 'utf8')), B = JSON.parse(fs.readFileSync(b, 'utf8'));
let same = 0, fmt = 0, val = 0;
for (let i = 0; i < Math.max(A.length, B.length); i++) {
  const x = A[i], y = B[i];
  if (!x || !y || x.path !== y.path) { console.log(`#${i} 请求表对不上`); fmt++; continue; }
  const tag = `#${i} ${x.path}${x.body !== undefined ? ' ' + JSON.stringify(x.body).slice(0, 60) : ''}`;
  if (x.status === y.status && x.text === y.text) { same++; continue; }
  const shape = [], values = [];
  if (x.status !== y.status) shape.push(`状态码 ${x.status} -> ${y.status}`);
  let ja, jb; try { ja = JSON.parse(x.text); jb = JSON.parse(y.text); } catch { }
  if (ja !== undefined && jb !== undefined) walk(ja, jb, '$', shape, values);
  else shape.push(`不是 JSON 或原文不同: ${x.text.slice(0, 80)} | ${y.text.slice(0, 80)}`);
  if (!shape.length && !values.length) shape.push('JSON 等价但原文不同(空白/数字写法/转义)');
  if (shape.length) { fmt++; console.log(`FORMAT ${tag}`); shape.slice(0, 8).forEach(s => console.log('   ' + s)); }
  else { val++; console.log(`VALUE  ${tag}`); values.slice(0, 6).forEach(s => console.log('   ' + s)); }
}
console.log(`共 ${Math.max(A.length, B.length)} 条:SAME ${same},VALUE ${val},FORMAT ${fmt}`);
console.log(fmt ? 'FAIL 有格式差异' : 'PASS 格式一致');
process.exit(fmt ? 1 : 0);
