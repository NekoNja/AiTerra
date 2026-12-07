// HTTP 网络层新旧对比(OPTIONS/CORS、GBK 请求体、/ws 首帧和推送、并发):node net-proto.mjs <port> <out.json>
// node b4proto.mjs <port> <out.json>
import fs from 'fs';
const [port, out] = process.argv.slice(2);
const B = `http://127.0.0.1:${port}`;
const nap = ms => new Promise(r => setTimeout(r, ms));
const res = {};
const hdrs = r => Object.fromEntries([...r.headers].filter(([k]) => !/^(date|content-length)$/i.test(k)).sort());

// 1. OPTIONS 预检
{ const r = await fetch(B + '/state', { method: 'OPTIONS' }); res.options = { status: r.status, headers: hdrs(r), body: await r.text() }; }
// 2. 普通 GET/POST 的头
{ const r = await fetch(B + '/keys'); res.get_headers = { status: r.status, headers: hdrs(r) }; }
{ const r = await fetch(B + '/no_such', { method: 'POST', body: '{}' }); res.notfound = { status: r.status, headers: hdrs(r), body: await r.text() }; }
// 3. GBK 编码的请求体:{"name":"铁镐"}
{
  const gbk = Buffer.concat([Buffer.from('{"name":"'), Buffer.from([0xCC, 0xFA, 0xB8, 0xE4]), Buffer.from('"}')]);
  const r = await fetch(B + '/item_info', { method: 'POST', headers: { 'content-type': 'application/json' }, body: gbk });
  res.gbk = { status: r.status, body: await r.text() };
  const r2 = await fetch(B + '/item_info', { method: 'POST', body: Buffer.from([0xFF, 0xFE, 0x7B]) });
  res.garbage = { status: r2.status, body: (await r2.text()).slice(0, 300) };
  const r3 = await fetch(B + '/item_info', { method: 'POST', body: '{"name":' });
  res.badjson = { status: r3.status, body: (await r3.text()).slice(0, 300) };
}
// 4. /ws:首帧 + 推一个事件
{
  const frames = [];
  const ws = new WebSocket(`ws://127.0.0.1:${port}/ws`);
  const ws2 = new WebSocket(`ws://127.0.0.1:${port}/ws`);
  const f2 = [];
  ws.onmessage = e => frames.push(String(e.data));
  ws2.onmessage = e => f2.push(String(e.data));
  await nap(1500);
  // 触发一个事件:/say 会不会推不确定,用 /halt(会推 halted 之类的事件就收,不推也没关系,只比新旧是否一样)
  await fetch(B + '/halt', { method: 'POST', body: '{}' });
  await fetch(B + '/combat', { method: 'POST', body: '{"on":true}' });
  await nap(2500);
  res.ws = { first: frames[0], count_type: frames.map(f => { try { return JSON.parse(f).type; } catch { return 'raw'; } }), second_client_first: f2[0], second_count: f2.length };
  ws.close(); ws2.close();
}
// 5. 并发 20 个请求
{
  const rs = await Promise.all(Array.from({ length: 20 }, (_, i) => fetch(B + '/have', { method: 'POST', body: JSON.stringify({ id: 8 }) }).then(r => r.status)));
  res.concurrent = rs.join(',');
}
fs.writeFileSync(out, JSON.stringify(res, null, 1));
console.log(JSON.stringify(res).slice(0, 1500));
