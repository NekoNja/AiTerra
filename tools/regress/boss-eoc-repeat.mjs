// 同一局连打 K 次克苏鲁之眼(不刷怪、出生点),记每次挨打/掉血/用时:node boss-eoc-repeat.mjs <port> <out.json> [K=5]
import fs from 'fs';
const [port, out, K = 5] = process.argv.slice(2);
const B = `http://127.0.0.1:${port}`;
const nap = ms => new Promise(r => setTimeout(r, ms));
async function http(path, body) {
  const opts = body === undefined ? {} : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: JSON.stringify(body) };
  try { const r = await fetch(B + path, opts); const t = await r.text(); try { return JSON.parse(t); } catch { return t; } } catch (e) { return String(e); }
}
const res = [];
await http('/no_spawn', { on: true, clear: true });
for (let k = 0; k < K; k++) {
  await http('/manual', { on: false }); await http('/combat', { on: true });
  for (let i = 0; i < 30; i++) { const s = await http('/state'); const p = s.player || {}; if (!p.dead && p.hp >= (p.max_hp || 400)) break; await nap(1000); }
  await http('/no_spawn', { on: true, clear: true });
  await http('/teleport', { x: 950, y: 478 }); await nap(1500);
  await http('/debug_time', { to: 'night' });
  await http('/debug_item', { id: 43, count: 1 }); await nap(500);
  await http('/use_item', { item: 43 });
  let seen = false, gone = 0, dead = false;
  for (let i = 0; i < 60; i++) {
    await nap(3000);
    const s = await http('/state');
    if (s.player?.dead) dead = true;
    const bosses = (s.enemies || []).filter(n => n && n.boss);
    if (bosses.length) seen = true; else if (seen && ++gone >= 2) break;
  }
  const ps = (await http('/weapon_lab', { op: 'plan_stats' })).fight || {};
  const row = { k, seen, dead, seconds: ps.seconds, hits: ps.hits, hp_lost: ps.hp_lost, end: ps.end };
  res.push(row); console.log(JSON.stringify(row));
  await http('/halt', {}); await nap(3000);
}
fs.writeFileSync(out, JSON.stringify(res, null, 1));
