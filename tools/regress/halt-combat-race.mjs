// /halt 紧跟 /combat on 的竞争(老问题:急停下一帧才执行,会把刚开的战斗切回手动):node halt-combat-race.mjs <port> [次数=20]
const [port, n = 20] = process.argv.slice(2); const B = `http://127.0.0.1:${port}`;
const nap = ms => new Promise(r => setTimeout(r, ms));
const post = (p, b) => fetch(B + p, { method: 'POST', body: JSON.stringify(b) }).then(r => r.json());
let stuck = 0; const seq = [];
for (let i = 0; i < n; i++) {
  await post('/halt', {}); await post('/combat', { on: true }); await nap(400);
  const m = await post('/combat', { view_cap: 'auto' }); const on = m.manual; seq.push(on ? 'M' : '.'); if (on) stuck++;
  await post('/manual', { on: false }); await post('/combat', { on: true }); await nap(300);
}
console.log(`halt→combat 竞争:${n} 次里留在手动 ${stuck} 次 ${seq.join('')}`);
