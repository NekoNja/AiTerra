// 寻路冒烟回归(12-04 去上游代码第 0 批起用)。连着一个开着的测试游戏跑,不改存档以外的东西。
// 用法:node tools/regress/nav-smoke.mjs <端口> [场景...]
//   不给场景就跑默认一组:backend near far stop halt cost
// 场景:
//   backend      /nav_backend 只剩 nav2:GET 报 nav2:true,{"nav2":false} 要 409
//   near         往东 30 格再走回来,都要 done
//   far          往东 300 格(地表),240 秒内 done
//   to:X:Y       去指定格子(地下目标用,比如 /poi_find 报的生命水晶旁边)
//   stop         起一趟远路,4 秒后 /nav_recede_stop,结果要是 stopped
//   halt         起一趟远路,4 秒后 /halt,结果要是 stopped,人 2 秒内不再挪
//   cost         /path_cost 往东 40 格,要 ok 且 dig/walk 是数
//   poi:名字     /poi_find,打印用时和挖/走格数
// 每个场景打一行 PASS/FAIL,最后汇总;有 FAIL 退出码 1。
// 测试游戏一定用测试存档目录(-tmlsavedirectory),别连直播的 17878。
const port = process.argv[2];
if (!port) { console.log('要给端口,比如 17882'); process.exit(2); }
const scenes = process.argv.slice(3).length ? process.argv.slice(3) : ['backend', 'near', 'far', 'stop', 'halt', 'cost'];
const base = `http://127.0.0.1:${port}`;
const nap = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;

async function http(path, body) {
  const opts = body === undefined ? {} : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: JSON.stringify(body) };
  const res = await fetch(base + path, opts);
  const text = await res.text();
  try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
}
async function feet() { const s = (await http('/state')).body; return { x: s.player.feet[0], y: s.player.feet[1] }; }
async function finished(limitSec) {
  const start = Date.now();
  for (;;) {
    const d = (await http('/nav_recede_done')).body;
    if (d.status !== 'running') return { d, sec: (Date.now() - start) / 1000 };
    if ((Date.now() - start) / 1000 > limitSec) return { d, sec: -1 };
    await nap(1000);
  }
}
function verdict(name, ok, info) {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} ${typeof info === 'string' ? info : JSON.stringify(info)}`);
}
async function travel(name, gx, gy, limit) {
  const from = await feet();
  const go = await http('/nav_recede', { gx, gy });
  const r = await finished(limit);
  const at = await feet();
  verdict(name, go.code === 200 && r.d.status === 'done', { from: [from.x, from.y], goal: [gx, gy], now: [at.x, at.y], sec: r.sec, result: r.d.status, reason: r.d.reason, detail: r.d.detail });
}
async function interrupted(name, how) {
  const p = await feet();
  await http('/nav_recede', { gx: p.x + 200, gy: p.y });
  await nap(4000);
  await (how === 'halt' ? http('/halt', {}) : http('/nav_recede_stop', {}));
  await nap(500);
  const d = (await http('/nav_recede_done')).body;
  const a = await feet(); await nap(2000); const b = await feet();
  verdict(name, d.status !== 'running' && /stop/.test(JSON.stringify(d)) && Math.abs(a.x - b.x) <= 2, { result: d, drift: b.x - a.x });
}

for (const scene of scenes) {
  const [name, a, b] = scene.split(':');
  try {
    if (name === 'backend') {
      const g = await http('/nav_backend'), off = await http('/nav_backend', { nav2: false });
      verdict('backend', g.body.nav2 === true && off.code === 409, { get: g.body, off: off.code });
    } else if (name === 'near') {
      const p = await feet();
      await travel('near-out', p.x + 30, p.y, 60);
      await travel('near-back', p.x, p.y, 60);
    } else if (name === 'far') {
      const p = await feet();
      await travel('far', p.x + 300, p.y, 240);
    } else if (name === 'to') await travel(`to(${a},${b})`, Number(a), Number(b), 300);
    else if (name === 'stop' || name === 'halt') await interrupted(name, name);
    else if (name === 'cost') {
      const p = await feet(); const c = await http('/path_cost', { x: p.x + 40, y: p.y });
      verdict('cost', c.body.ok === true && Number.isInteger(c.body.dig) && Number.isInteger(c.body.walk), c.body);
    } else if (name === 'poi') {
      const t = Date.now(); const r = await http('/poi_find', { what: a });
      verdict(`poi(${a})`, r.code === 200 && r.body.found === true, { ms: Date.now() - t, at: [r.body.x, r.body.y], dig: r.body.dig, walk: r.body.walk });
    } else console.log('不认识的场景', scene);
  } catch (e) { verdict(scene, false, String(e)); }
}
console.log(failed ? `${failed} 个 FAIL` : '全部 PASS');
process.exit(failed ? 1 : 0);
