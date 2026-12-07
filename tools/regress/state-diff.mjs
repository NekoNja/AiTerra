// /state 逐字段对比(12-04 去上游代码第 2 批起用)。换了感知代码以后,用新旧两个包在同一存档同一位置各抓一份比。
// 用法:
//   node tools/regress/state-diff.mjs dump <端口> <输出.json>     抓一份 /state(原文照存)
//   node tools/regress/state-diff.mjs diff <旧.json> <新.json>    比字段:键顺序、缺/多、类型、值
// 值不同不一定是错(时间、怪的位置会变),脚本只列出来;键顺序/缺字段/类型不同才算 FAIL。
import fs from 'fs';
const [mode, a, b] = process.argv.slice(2);

if (mode === 'dump') {
  const res = await fetch(`http://127.0.0.1:${a}/state`);
  const text = await res.text();
  JSON.parse(text);
  fs.writeFileSync(b, text);
  console.log(`存了 ${text.length} 字节 -> ${b}`);
  process.exit(0);
}
if (mode !== 'diff') { console.log('用法见文件头'); process.exit(2); }

const kind = v => v === null ? 'null' : Array.isArray(v) ? 'array' : typeof v;
const shape = [], values = [];
function walk(x, y, path) {
  const kx = kind(x), ky = kind(y);
  if (kx !== ky) {
    // null 和别的类型互换是数据有没有,不是格式变了;只记下来
    if (kx === 'null' || ky === 'null') values.push(`${path}: ${JSON.stringify(x)?.slice(0, 60)} -> ${JSON.stringify(y)?.slice(0, 60)}`);
    else shape.push(`${path}: 类型 ${kx} -> ${ky}`);
    return;
  }
  if (kx === 'object') {
    const ka = Object.keys(x), kb = Object.keys(y);
    const miss = ka.filter(k => !(k in y)), extra = kb.filter(k => !(k in x));
    if (miss.length) shape.push(`${path}: 少了 ${miss.join(',')}`);
    if (extra.length) shape.push(`${path}: 多了 ${extra.join(',')}`);
    const common = ka.filter(k => k in y), orderB = kb.filter(k => k in x);
    if (common.join('|') !== orderB.join('|')) shape.push(`${path}: 键顺序变了 [${common.join(',')}] -> [${orderB.join(',')}]`);
    for (const k of common) walk(x[k], y[k], `${path}.${k}`);
  } else if (kx === 'array') {
    if (x.length !== y.length) values.push(`${path}: 长度 ${x.length} -> ${y.length}`);
    for (let i = 0; i < Math.min(x.length, y.length); i++) walk(x[i], y[i], `${path}[${i}]`);
  } else if (x !== y) values.push(`${path}: ${JSON.stringify(x).slice(0, 60)} -> ${JSON.stringify(y).slice(0, 60)}`);
}
const ta = fs.readFileSync(a, 'utf8'), tb = fs.readFileSync(b, 'utf8');
walk(JSON.parse(ta), JSON.parse(tb), '$');
console.log(`字节 ${ta.length} -> ${tb.length}`);
console.log(`格式差异 ${shape.length} 处`); shape.slice(0, 60).forEach(s => console.log('  ' + s));
console.log(`值差异 ${values.length} 处(前 80 条)`); values.slice(0, 80).forEach(s => console.log('  ' + s));
console.log(shape.length ? 'FAIL 格式不一致' : 'PASS 格式一致');
process.exit(shape.length ? 1 : 0);
