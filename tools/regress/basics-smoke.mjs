// 底层小件冒烟回归(12-04 去上游代码第 1 批起用):按键、背包查询、镐力表、挖一格再放回、找平地、事件流。
// 用法:node tools/regress/basics-smoke.mjs <端口>
// 会在人右边 2 格、脚下一行挖掉一格再放一块土回去(测试存档才用)。别连直播的 17878。
const port = process.argv[2];
if (!port) { console.log('要给端口,比如 17882'); process.exit(2); }
const base = `http://127.0.0.1:${port}`;
const nap = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;
async function http(path, body) {
  const opts = body === undefined ? {} : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: JSON.stringify(body) };
  const res = await fetch(base + path, opts);
  const text = await res.text();
  try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
}
function verdict(name, ok, info) {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} ${JSON.stringify(info).slice(0, 300)}`);
}
const feet = async () => (await http('/state')).body.player.feet;
async function until(path, limitSec, busy) {
  for (let i = 0; i < limitSec; i++) { await nap(1000); const r = (await http(path)).body; if (!busy(r)) return r; }
  return null;
}

try {
  const keys = await http('/keys');
  verdict('keys', Array.isArray(keys.body) && keys.body.includes('Jump'), { n: keys.body.length });

  // 先等人站稳:空中按跳本来就跳不起来(12-04 第一次跑碰上人正以最大落速往下掉)
  for (let i = 0; i < 20 && !(await http('/state')).body.player.on_ground; i++) await nap(500);
  const y0 = (await feet())[1];
  const jump = await http('/press', { key: 'Jump', mode: 'hold', frames: 15 });
  await nap(250);
  const y1 = (await feet())[1];
  verdict('press-jump', jump.body.accepted === true && y1 < y0, { dy: y1 - y0 });
  await nap(1500);
  const bad = await http('/press', { key: 'NoSuchKey', mode: 'tap' });
  verdict('press-unknown-key', bad.code < 500, bad.body);

  const have = await http('/have', { id: 2 }), haveName = await http('/have', { name: '土块' });
  verdict('have', have.body.id === 2 && Number.isInteger(have.body.have) && haveName.body.have === have.body.have, have.body);

  const dig = await http('/digtable', {});
  verdict('digtable', dig.body.ok === true, dig.body);

  const flat = await http('/scan_flat', { w: 6, h: 4 });
  verdict('scan_flat', flat.code === 200 && typeof flat.body.found === 'boolean', flat.body);

  const [x, y] = await feet();
  const tx = x + 2, ty = y + 1;
  const before = (await http('/probe_cell', { x: tx, y: ty })).body;
  if (before.has_tile) {
    await http('/mine_tile', { x: tx, y: ty });
    const m = await until('/item_use_status', 20, r => r && r.active);
    const after = (await http('/probe_cell', { x: tx, y: ty })).body;
    verdict('mine_tile', m && after.has_tile === false, { outcome: m && m.outcome, after });
  } else verdict('mine_tile', true, '目标格本来就空,跳过挖');
  await http('/place_at', { item: '土块', world: [tx, ty] });
  const p = await until('/place_at_status', 15, r => r && r.running);
  const placed = (await http('/probe_cell', { x: tx, y: ty })).body;
  verdict('place_at', p && p.outcome === 'done' && placed.has_tile === true, { outcome: p && p.outcome, placed });

  const ev = await http('/events');
  verdict('events', ev.body.ok === true && Array.isArray(ev.body.events), { count: ev.body.count });
} catch (e) { verdict('exception', false, String(e)); }
console.log(failed ? `${failed} 个 FAIL` : '全部 PASS');
process.exit(failed ? 1 : 0);
