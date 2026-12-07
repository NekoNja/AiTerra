// 动作场景新旧包对比(第 3 批起用;出生点大战斗场地,先 /no_spawn 清怪):node action-scenarios.mjs <port> <out.json>,ONLY=步骤名前缀 只跑指定步骤
// 出生点大战斗场地:平台行 449/459/469,地面实心从 479 起(站地面脚 y=478),绳在 x=930
import fs from 'fs';
const [port, out] = process.argv.slice(2);
const B = `http://127.0.0.1:${port}`;
const nap = ms => new Promise(r => setTimeout(r, ms));
async function http(path, body) {
  const opts = body === undefined ? {} : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: JSON.stringify(body) };
  try { const r = await fetch(B + path, opts); const t = await r.text(); try { return { code: r.status, body: JSON.parse(t) }; } catch { return { code: r.status, body: t }; } }
  catch (e) { return { code: -1, body: String(e) }; }
}
const st = async () => (await http('/state')).body;
const feet = async () => (await st()).player.feet;
const have = async n => (await http('/have', { name: n })).body.have;
async function tp(x, y) { await http('/teleport', { x, y }); await nap(1500); }
async function poll(path, sec, busy = r => r && (r.outcome === 'running' || r.running === true || r.active === true)) {
  let r; const t0 = Date.now();
  for (let i = 0; i < sec * 2; i++) { await nap(500); r = (await http(path)).body; if (!busy(r)) break; }
  return { status: r, secs: +((Date.now() - t0) / 1000).toFixed(1) };
}
const res = {};
const ONLY = process.env.ONLY ? process.env.ONLY.split(",") : null;
async function step(name, fn) {
  if (ONLY && !ONLY.some(o => name.startsWith(o))) return;
  process.stdout.write(name + ' ... ');
  try { res[name] = await fn(); } catch (e) { res[name] = { error: String(e) }; }
  await http('/halt', {}); await nap(1500);
  console.log(JSON.stringify(res[name]).slice(0, 400));
}
const pick = (o, keys) => { if (!o || typeof o !== 'object') return o; const r = {}; for (const k of keys) if (k in o) r[k] = o[k]; return r; };
const K = ['outcome', 'reason', 'running', 'active', 'placed', 'mined', 'built', 'n', 'done', 'detail', 'stage', 'phase'];

await http('/debug_time', { to: 'noon' });
await http('/manual', { on: false }); await http('/combat', { on: true });

await step('pillar', async () => {
  await tp(950, 478); const d0 = await have('土块');
  const a = await http('/pillar', { item: '土块', n: 5 }); const p = await poll('/pillar_status', 30);
  return { start: a.body.accepted, ...pick(p.status, K), feet: await feet(), used: d0 - await have('土块') };
});
await step('pillar_roof_stuck', async () => {
  await tp(955, 468); // 平台 459 在头顶 9 格内,n=12 会顶到
  const a = await http('/pillar', { item: '土块', n: 12 }); const p = await poll('/pillar_status', 20);
  return { start: a.body.accepted, ...pick(p.status, K), feet: await feet() };
});
await step('drop', async () => {
  await tp(960, 448); const a = await http('/drop'); const p = await poll('/drop_status', 30);
  return { start: a.body.accepted, reason: a.body.reason, ...pick(p.status, K), feet: await feet() };
});
await step('hop_up', async () => {
  await tp(962, 478); const a = await http('/hop_up', { row: 469, col: 962 }); const p = await poll('/hop_up_status', 30);
  return { start: a.body.accepted, reason: a.body.reason, ...pick(p.status, K), feet: await feet() };
});
await step('settle', async () => {
  await tp(900, 478); const a = await http('/settle', { col: 906 }); const p = await poll('/settle_status', 20);
  return { start: a.body.accepted, ...pick(p.status, K), feet: await feet() };
});
await step('rope_ladder', async () => {
  await tp(970, 478); const r0 = await have('绳');
  const a = await http('/rope_ladder', { item: '绳', n: 8 }); const p = await poll('/rope_ladder_status', 40);
  return { start: a.body.accepted, ...pick(p.status, K), feet: await feet(), used: r0 - await have('绳') };
});
await step('bridge_on_ground', async () => {
  await tp(980, 478); const w0 = await have('木平台');
  const a = await http('/bridge', { item: '木平台', dir: 'right', n: 6, on_ground: true });
  const p = await poll('/bridge_status', 60);
  return { start: a.body.accepted, row: a.body.row, from_x: a.body.from_x, ...pick(p.status, K), feet: await feet(), used: w0 - await have('木平台') };
});
await step('bridge_continue', async () => {
  const a = await http('/bridge', { continue: true, n: 4 }); const p = await poll('/bridge_status', 60);
  return { start: a.body.accepted, row: a.body.row, from_x: a.body.from_x, ...pick(p.status, K), feet: await feet() };
});
await step('platform_down', async () => {
  await tp(910, 478); const a = await http('/platform_down', { down: 6, item: '木平台' }); const p = await poll('/platform_down_status', 60);
  return { start: a.body.accepted, to: a.body.to, ...pick(p.status, K), feet: await feet() };
});
await step('mine_down', async () => {
  await tp(920, 478); const a = await http('/mine', { dir: 'down', target_wx: 920, target_wy: 484 }); const p = await poll('/mine_status', 40);
  return { start: a.code, ...pick(p.status, K), feet: await feet() };
});
await step('mine_right', async () => {
  const f = await feet(); const a = await http('/mine', { dir: 'right', target_wx: f[0] + 4, target_wy: f[1] }); const p = await poll('/mine_status', 40);
  return { start: a.code, ...pick(p.status, K), feet: await feet() };
});
await step('mine_tile_and_place_back', async () => {
  await tp(890, 478); await http('/mine_tile', { x: 892, y: 479 });
  const m = await poll('/item_use_status', 20);
  const gone = (await http('/probe_cell', { x: 892, y: 479 })).body.has_tile;
  await http('/place_at', { item: '土块', world: [892, 479] }); const p = await poll('/place_at_status', 15);
  const back = (await http('/probe_cell', { x: 892, y: 479 })).body.has_tile;
  return { mine: pick(m.status, K), gone: !gone, place: pick(p.status, K), back };
});
await step('place_at_midair', async () => {
  await tp(890, 478); await http('/place_at', { item: '土块', world: [893, 474] }); const p = await poll('/place_at_status', 15);
  return { ...pick(p.status, K), cell: (await http('/probe_cell', { x: 893, y: 474 })).body.has_tile };
});
await step('place_anywhere_torch', async () => {
  await tp(886, 478); const t0 = await have('火把');
  const a = await http('/place_anywhere', { item: '火把' }); const p = await poll('/place_anywhere_status', 20);
  return { start: a.body.accepted, ...pick(p.status, K), used: t0 - await have('火把') };
});
await step('place_anywhere_at', async () => {
  const a = await http('/place_anywhere', { item: '土块', world: [884, 478] }); const p = await poll('/place_anywhere_status', 20);
  return { start: a.body.accepted, reason: a.body.reason, ...pick(p.status, K), cell: (await http('/probe_cell', { x: 884, y: 478 })).body.has_tile };
});
await step('place_walls_no_item', async () => {
  const a = await http('/place_walls', { item: '木墙', cells: [[886, 476], [887, 476]] });
  return { code: a.code, body: a.body };
});
await step('walk_place', async () => {
  await tp(900, 478);
  const a = await http('/walk_place', { dest_x: 896, targets: [{ x: 898, y: 478, item: '土块' }, { x: 899, y: 478, item: '土块' }] });
  const p = await poll('/walk_place_status', 30);
  return { start: a.body.accepted, ...pick(p.status, K), c1: (await http('/probe_cell', { x: 898, y: 478 })).body.has_tile, c2: (await http('/probe_cell', { x: 899, y: 478 })).body.has_tile };
});
await step('halt_mid_pillar', async () => {
  await tp(945, 478);
  await http('/pillar', { item: '土块', n: 8 }); await nap(600);
  const h = await http('/halt', {}); await nap(800);
  const s = (await http('/pillar_status')).body;
  const again = await http('/pillar', { item: '土块', n: 1 }); const p = await poll('/pillar_status', 15);
  return { halt: h.code, after_halt: pick(s, K), again: again.body.accepted, again_end: pick(p.status, K) };
});
await step('fight', async () => {
  await http('/fight', {}); const a1 = (await http('/fight_active')).body;
  await http('/fight', { active: false }); const a2 = (await http('/fight_active')).body;
  return { on: a1.active, off: a2.active };
});
await step('house_legacy', async () => {
  await tp(1000, 478);
  const a = await http('/build_house', { legacy: true, rooms: 1, dir: 1, x: 1000, y: 478 });
  const p = await poll('/build_house_status', 90, r => r && (r.outcome === 'running' || r.running === true || r.state === 'running'));
  const stop = await http('/build_house_stop', {}); const s2 = (await http('/build_house_status')).body;
  return { start: typeof a.body === 'object' ? pick(a.body, ['accepted', 'ok', 'reason', 'error']) : a.body, end: pick(p.status, [...K, 'width', 'state']), secs: p.secs, after_stop: pick(s2, [...K, 'state']) };
});
await step('treasure', async () => {
  await tp(1016, 516);
  const a = await http('/collect_treasure', { x: 1020, y: 518 }); const p = await poll('/collect_treasure_status', 90);
  return { start: a.body, ...pick(p.status, K), secs: p.secs, feet: await feet() };
});
await step('shop_state_money', async () => {
  const a = await http('/shop_state'); return { code: a.code, money: a.body && a.body.money };
});
await http('/halt', {});
fs.writeFileSync(out, JSON.stringify(res, null, 1));
console.log('写到', out);
