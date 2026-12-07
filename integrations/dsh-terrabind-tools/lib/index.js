// dsh-terrabind-tools（公开版）— 把 Ai terra（AiTerra）模组的本机 HTTP 接口包成 DeepSeek Harness 工具（tb_*）。
//
// 分工：模组负责全部游戏能力（感知、寻路、挖、建、战斗、钓鱼…），在 127.0.0.1 上开 HTTP 接口；
// 插件只管三件事：
//   1. 把接口包成模型好用的工具，参数和回包都是中文人话；
//   2. 长任务（走路、挖矿、盖房…）在工具里等一会儿，没做完就交给事件循环，不让模型自己 sleep 轮询；
//   3. 游戏事件按重要性折叠后附在工具结果末尾，回包默认精简，省 token。
// 模型只调这些工具，不直接碰 HTTP。
import crypto from 'node:crypto';
import { spawn } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineTool } from '@deepseek-ai/dsh-tools';

export const name = 'terrabind-tools';
export const inject = ['tools'];

// ---------------------------------------------------------------------------
// 连哪个游戏。优先级：插件配置 base / port > 环境变量 AITERRA_BASE / AITERRA_PORT > 默认 127.0.0.1:17878。
// 联机时每个 AI 客户端开自己的端口（一键联机脚本按 17878、17879… 往上分），运行中可以用 tb_connect 切换。
// ---------------------------------------------------------------------------
const DEFAULT_PORT = 17878;
function baseFrom(cfg = {}) {
  const fromPort = (p) => {
    const n = Number(p);
    return Number.isInteger(n) && n > 0 && n < 65536 ? `http://127.0.0.1:${n}` : null;
  };
  const base = (typeof cfg.base === 'string' && cfg.base.trim()) || fromPort(cfg.port)
    || (process.env.AITERRA_BASE || '').trim() || fromPort(process.env.AITERRA_PORT)
    || `http://127.0.0.1:${DEFAULT_PORT}`;
  return base.replace(/\/+$/, '');
}
let BASE = baseFrom();

async function tb(path, payload = null, timeout = 15000) {
  // 刚进世界的头几秒,感知快照还没生成,只读接口回 503 snapshot_pending;只读请求等一下重试,别直接报错
  for (let attempt = 0; ; attempt++) {
    const res = await fetch(BASE + path, {
      method: payload ? 'POST' : 'GET',
      headers: payload ? { 'content-type': 'application/json' } : {},
      body: payload ? JSON.stringify(payload) : undefined,
      signal: AbortSignal.timeout(timeout),
    });
    const text = await res.text();
    if (!payload && res.status === 503 && attempt < 5 && /snapshot_pending/.test(text)) { await sleep(800); continue; }
    if (!res.ok) throw new Error(`${path} -> HTTP ${res.status}: ${httpErrText(text)}`);
    try { return JSON.parse(text); } catch { return { _raw: text }; }
  }
}

// 非 2xx 的回包翻成一行人话：模组的错误回包是 JSON，中文常被转义成 \uXXXX，只截原文前几百字时原因往往被截掉。
// 先把 error/reason/detail/usage/hint/note 这些字段拼在前面，原文附在后面（总长 1500 字以内）
function httpErrText(text) {
  let j = null;
  try { j = JSON.parse(text); } catch { /* 不是 JSON:原样截 */ }
  if (!j || typeof j !== 'object') return String(text).slice(0, 1500);
  const show = (v) => (v == null ? '' : typeof v === 'string' ? v : JSON.stringify(v));
  const parts = [];
  const seen = new Set();
  for (const k of ['error', 'reason', 'detail', 'why', 'usage', 'hint', 'note', 'message']) {
    const s = show(j[k]);
    if (!s || seen.has(s)) continue;
    seen.add(s);
    parts.push(k === 'error' ? s : `${k}: ${s}`);
  }
  const head = parts.join(' | ');
  const raw = JSON.stringify(j);
  const out = head ? (raw.length <= 400 || head.length >= 1200 ? head : `${head}  原文:${raw}`) : raw;
  return out.slice(0, 1500);
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// ---------------------------------------------------------------------------
// 事件流。模组把「值得醒来的事」记进 /events（递增 seq，可长轮询），这里统一消费：
//   · 每个 tb_* 返回时把期间发生的事件附在结果末尾（游标前进，不重复）；
//   · tb_wait 长轮询等下一条事件，代替 sleep 后再看 /state 的轮询；
//   · 自动推送（可选，默认关）：没有工具在跑时，把值得醒来的事件推进会话，模型不用自己等。
// 为什么要这一层：模型发完一个长动作后如果自己 sleep 固定秒数再看，要么动作早就结束了人站着发呆，
// 要么还没结束白看一次；事件来了立刻回话两头都省。
// ---------------------------------------------------------------------------
const EVENTS_TAIL_ON_FIRST = 8;
const PUSH_COALESCE_MS = 2000;
const PUSH_MIN_GAP_MS = 6000;
// 会话正在跑（模型在想、在写）时推进去的消息只会排队，几条一叠就是一串排队消息。
// 所以一般事件先攒着，每隔这么久问一次会话空没空，空了一次推完；一直不空最多攒这么久，之后用插话（steer）送
const PUSH_BUSY_RECHECK_MS = 5000;
const PUSH_HOLD_MAX_MS = 15 * 60000;
// 这几种会话在跑也插话进去，tb_wait 也会被它们打断：死了、boss 出现/打完/消失、血低、危险、
// 游戏里有人说话（player_chat，联机时好及时回话）、夜间 boss 天亮前打不完、模组判断「闲下来了」（idle）
const STEER_TYPES = new Set(['died', 'boss_spawned', 'boss_gone', 'boss_defeated', 'boss_fight_end', 'hp_low', 'hazard', 'player_chat', 'boss_dawn_risk', 'idle']);
// 「游戏从暂停回来了」只有停了这么久才值得叫醒；切个窗口停两秒的不算
const RESUME_WAKE_MS = 60000;
// 无条件值得叫醒的类型。task_done / nav_done 另算：只有模型自己用 noWait 发出的那个动作结束才叫醒，
// 砍树内部每棵树的 item_use、每段寻路、闲着时自动捡东西/抓虫的那些，只附在下一次结果里——
// 不然一次砍树就能把模型叫醒好几次，每次都是一轮完整的模型调用
const WAKE_ALWAYS = new Set(['boss_dawn_risk', 'boss_loot_dropped', 'boss_regroup', 'died', 'respawned', 'boss_spawned', 'boss_gone', 'boss_defeated', 'boss_fight_end', 'inventory_full',
  'npc_moved_in', 'dusk_soon', 'hp_low', 'hazard', 'survival', 'world_event', 'log_sentinel',
  // 撒旦军队：每波开始、水晶血掉到一半/四分之一、人死了、回到站位、子弹不够
  'dd2', 'player_chat', 'teammate_died',
  // 看到被困的 NPC（哥布林、巫师、机械师、发型师…）：走远了它会消失，要马上去救
  'bound_npc_seen',
  // 背包里多了宝藏袋（模组不自动开，模型自己决定什么时候开）
  'boss_bag',
  // 联机补给：东西送到了（该重做刚才缺料的事）、队友缺东西但没自动送（要自己决定）
  'supply_arrived', 'teammate_needs',
  // 狩猎连着寻路失败/被关住；直通车下面是岩浆、挂在绳上等水桶
  'hunt_stuck', 'hellevator_wait_water',
  // 交接时对方/自己背包满、睡觉被叫醒、陨石落地、全图重新同步后的陨石复查
  'teammate_bag_full', 'trade_bag_full', 'sleep_woken', 'meteor_landed', 'meteor_rescan',
  // 打肉山时平台不够退（short 打不完 / final 快到头还打不完 / end 到头了）
  'wof_platform']);

// annotate 已经看到结束、但还没被消费（pending 里还挂着）的任务：后面的步骤别再归给它
const ended = new Set();
const ev = {
  cursor: null,       // 下次 /events 的 since；null = 还没对过表
  inflight: 0,        // 正在执行的 tb_* 数，>0 时事件归工具结果，pusher 不碰
  sessionId: null,    // 最近调过 tb_* 的会话，事件推给它
  watch: false,       // 自动推送开关（插件配置 push / 环境变量 AITERRA_PUSH / tb_watch），默认关
  listWarned: false,  // 问不到会话状态只记一次
  controller: null,   // sessionController，宿主给了才有
  // 模型用 noWait 发出、还没结束的任务名（harvest/stash/build_house…）。重新 add 时清掉「已结束」标记，见 annotate
  pending: new (class extends Set { add(k) { ended.delete(k); return super.add(k); } })(),
  navPending: false,  // 模型用 noWait 发出的导航还没结束
  lastPushAt: 0,
  disposed: false,
  log: (m) => { try { console.log('[terrabind-tools] ' + m); } catch {} },
};

function isWake(e) {
  const d = e.data || {};
  if (e.type === 'task_done') return ev.pending.has(d.task);
  // 宏任务里的每段寻路（annotate 判成 inner）不算模型自己发的那趟导航
  if (e.type === 'nav_done') return ev.navPending && e._kind !== 'inner';
  if (e.type === 'game_resumed') return (d.paused_ms || 0) >= RESUME_WAKE_MS;
  return WAKE_ALWAYS.has(e.type);
}

// tb_wait 阻塞时用户发来新消息就把等待打断：不然用户说的话要等 tb_wait 自己到时间（最长几分钟）才被看到。
// 只认用户自己发的（source.kind === 'user'），插件自己推进去的事件消息（开头是「[AiTerra 事件」）不算
const inboxWakers = new Map();   // 会话 id → Set<(why) => void>
function onInbox(agentId, payload) {
  // 用户说了话就算新的一轮，重复调用守卫清零
  try { if (agentId) repeatStreaks.delete(agentId); } catch {}
  try {
    const set = agentId && inboxWakers.get(agentId);
    if (!set || !set.size) return;
    const msg = (payload && payload.message) || {};
    const kind = msg.source && msg.source.kind;
    const text = (msg.content || []).map((c) => (c && c.text) || '').join('');
    if (kind === 'user' && !/^\[AiTerra 事件/.test(text)) for (const fn of [...set]) fn('用户发来了新消息');
  } catch { /* 读不懂就不打断 */ }
}

// 重复调用守卫。宿主自带的重复守卫只拦「参数一模一样」的调用，模型把 seconds 45→42→44 换着填就绕过去了；
// 连着十来次 tb_wait 之后输出容易退化（每轮只回一个字）。这里用 ctx.tools.guard 看所有工具调用：
// 只读/等待类工具连着调 REPEAT_MAX 次后，下一次直接拒，换参数也算同一个；中间调过任何别的工具、或用户发了新消息，就清零
const REPEAT_GUARDED = new Set(['tb_wait', 'tb_grid', 'tb_observe', 'tb_events', 'tb_nav_status', 'tb_situation', 'tb_loadout', 'tb_combat_log', 'tb_watch']);
let REPEAT_MAX = Number(process.env.TB_REPEAT_MAX) || 3;
const repeatStreaks = new Map();   // 会话 id → {name, n}
function repeatGuard(exec) {
  try {
    const name = exec && exec.name;
    if (!name) return undefined;
    const id = (exec.agent && exec.agent.id) || 'default';
    const st = repeatStreaks.get(id);
    if (st && st.name === name) {
      if (REPEAT_GUARDED.has(name) && REPEAT_MAX > 0 && st.n >= REPEAT_MAX) {
        return `${name} 已经连着调了 ${st.n} 次（换参数也算同一个），这次不执行。先换一个不同的动作：tb_grid 看周围、tb_nav 换位置、tb_call path=/chat 在游戏里说句话，或者结束这一轮说一句现状；调过别的工具后 ${name} 就放行。${name === 'tb_wait' ? 'boss 战里用 tb_wait types=boss_end 一次等到打完。' : ''}`;
      }
      st.n++;
    } else repeatStreaks.set(id, { name, n: 1 });
  } catch { /* 守卫自己出错不拦 */ }
  return undefined;
}

// 宿主 list() 里每个会话带 running:true 在跑、false 空着。问不到（老版本没有、超时）返回 null，按老办法直接推
async function sessionRunning() {
  try {
    const r = await ev.controller.list({}, AbortSignal.timeout(3000));
    const me = ((r && r.items) || []).find((s) => s.sessionId === ev.sessionId);
    return me ? !!me.running : null;
  } catch (e) {
    if (!ev.listWarned) { ev.listWarned = true; ev.log('问不到会话状态，按老办法推：' + (e && e.message)); }
    return null;
  }
}

// 事件被谁消费了（附进工具结果或推进会话）都要过一遍这里，把等着的任务销掉
function notePending(list) {
  for (const e of list || []) {
    const d = e.data || {};
    if (e.type === 'task_done') {
      // 自己发的任务结束了：记下来。结束事件跟着别的工具结果先带回去了、模型没看见又去 tb_wait，开头直接告诉它（见 tb_wait）
      if (e._pend) ev.lastOwnDone = { task: d.task, outcome: d.outcome, reason: d.reason || '', t: e.t || Date.now(), told: false };
      ev.pending.delete(d.task); ev.pendingAt.delete(d.task);
    }
    else if (e.type === 'nav_done' && e._kind !== 'inner') ev.navPending = false;
  }
}

async function fetchEvents({ since = null, timeoutMs = 0, limit = 100, signal } = {}) {
  const q = new URLSearchParams();
  if (since !== null && since !== undefined) q.set('since', String(since));
  if (timeoutMs > 0) q.set('timeout_ms', String(Math.min(timeoutMs, 30000)));
  q.set('limit', String(limit));
  const ctl = new AbortController();
  const timer = setTimeout(() => ctl.abort(), (timeoutMs > 0 ? Math.min(timeoutMs, 30000) : 0) + 8000);
  const onAbort = () => ctl.abort();
  if (signal) { if (signal.aborted) onAbort(); else signal.addEventListener('abort', onAbort, { once: true }); }
  try {
    const res = await fetch(`${BASE}/events?${q}`, { signal: ctl.signal });
    const text = await res.text();
    if (!res.ok) throw new Error(`/events -> HTTP ${res.status}: ${text.slice(0, 200)}`);
    return JSON.parse(text);
  } finally {
    clearTimeout(timer);
    if (signal) signal.removeEventListener('abort', onAbort);
  }
}

// 第一次只对表，不把插件启动前的旧事件灌给模型
async function ensureCursor() {
  if (ev.cursor !== null) return;
  const r = await fetchEvents({ limit: EVENTS_TAIL_ON_FIRST });
  ev.cursor = r.now_seq ?? 0;
}

// 非阻塞：拿走游标之后的全部事件（一页 500 条，翻到拿完，最多 8 页）
async function drainEvents(signal) {
  await ensureCursor();
  const { events, next } = await fetchAll(ev.cursor, signal);
  if (next > ev.cursor) ev.cursor = next;
  annotate(events);
  notePending(events);
  return events;
}

// 换了连接的游戏（tb_connect、联机切客户端）：事件序号是另一个进程的，游标和在等的任务全部作废
function resetEventState() {
  ev.cursor = null;
  ev.pending.clear(); ev.pendingAt.clear();
  ev.navPending = false; ev.navSeen = false; ev.navGoal = null; ev.navT0 = 0;
  ev.running.clear(); ev.seen.clear(); ended.clear();
  ev.claim = null; ev.lastOwnDone = null;
}

function hhmmss(ms) {
  const d = new Date(ms);
  return [d.getHours(), d.getMinutes(), d.getSeconds()].map((n) => String(n).padStart(2, '0')).join(':');
}
const posText = (p) => (Array.isArray(p) ? `(${p[0]}, ${p[1]})` : '');
const itemsText = (items) => Object.entries(items || {}).map(([k, v]) => `${k}x${v}`).join(' · ') || '无';

// ---------------------------------------------------------------------------
// 事件聚合。
// 一个长任务内部会产生大量事件（宝石农场每放一颗宝石果就有「导航到了 / 开始 item_use / item_use 结束」三行），
// 原样附上去，期间事件很快就占掉工具结果的大半、每次调用的输入都跟着涨。按「相邻同类型」合并也不行，一交错就断。
// 所以分三档，跟先后顺序无关:
//   · 关键事件(死亡、Boss、血低、背包满、顶层任务结束、自己发的导航到没到…)按时间一条条列;
//   · 内部步骤(item_use / settle 这类原语、宏任务里的每段寻路)按所属任务折成计数,没成的带原因;
//   · 环境噪音(来怪、掉血、战斗日志、捡东西、短暂停)整段各一行。
// 整段有字数预算;关键事件太多时先留紧急的,再从新到旧填,略掉的给出 seq,能用 /events?since= 翻原始记录。
// ---------------------------------------------------------------------------
// 原语任务:别的任务拿它们当步骤用,结束事件一律折成计数(模型自己点名等着的除外)
const STEP_TASKS = new Set(['item_use', 'settle', 'hop_up', 'drop', 'walk_place', 'place', 'place_anywhere', 'pillar',
  'rope_ladder', 'rope_down', 'platform_down', 'place_walls', 'mine',
  // 坐晶塔/买晶塔也会被寻路、模板盖房拿来当步骤用(远路自动坐塔),自己没点名就别叫醒
  'pylon_go', 'pylon_buy']);
// 模组 TaskWatcher 里其余的任务都是宏任务(自己寻路、挥工具、重试)。tb_call 直接 POST 这些路径时也记成「等它结束」
const MACRO_TASKS = new Set(['mimic_summon', 'harvest', 'stash', 'collect_treasure', 'build_house', 'recall', 'fish', 'catch_bait', 'bomb_orb',
  'hellevator', 'bridge', 'sky_road', 'storage_room', 'fish_farm', 'excavate', 'wof_summon', 'wof_prep',
  'angler', 'angler_auto', 'deck', 'hell_deck', 'bridge_start', 'house_plan', 'sell', 'gem_farm', 'arena_build', 'dd2',
  // 盖床房、引世纪之花、右键物块、模板盖房、回家存。结束事件万一丢了,tb_wait 写任务名时还会隔 30 秒查一次 /xxx_status 兜底
  'spawn_house', 'plantera_lure', 'tile_use', 'build_template', 'home_stash',
  // tb_loot 转后台后等 loot_go
  'loot_go',
  // 放晶塔/工作站、重铸、站桩、清箱子、神庙、龙蛋、陨石、种树、帮挖直通车、救 NPC、开袋子、给东西、仙人掌、南瓜、守点、钩挖、空岛。
  // 不记成「在等」的话,任务做完了 tb_wait 也不会被叫醒,只能干等到超时
  'place_station', 'reforge', 'farm', 'chest_purge', 'temple_mode', 'chillet_egg', 'meteor', 'plant_trees', 'hell_help',
  'rescue_npc', 'open_bags', 'give', 'cactus', 'pumpkin', 'guard', 'hook_dig', 'sky_climb', 'sky_side']);
// 接口路径和任务名不一样的(tb_call 发它时记成在等哪个任务)
const PATH_TASK = { pylon_place: 'place_station', mine_item: 'harvest', place_at: 'place' };
// 自己发出的任务这么久没见结束就不再当「在等」(结束事件丢了也别一直挂着,以后同名的内部步骤乱叫醒)
const PENDING_TTL_MS = 30 * 60000;
ev.pendingAt = new Map();   // 任务名 → 发出时间
// tb_call 发了一个模组接单(accepted:true)、但插件不认识名字的任务:接下来 3 秒内第一个开始的顶层任务就是它
ev.claim = null;
function addPending(task) { ev.pending.add(task); ev.pendingAt.set(task, Date.now()); }
const OK_OUTCOMES = new Set(['done', 'placed', 'removed', 'used', 'ok', 'arrived']);
const URGENT_TYPES = new Set(['died', 'respawned', 'boss_spawned', 'boss_gone', 'boss_defeated', 'boss_fight_end', 'boss_loot_dropped', 'hp_low', 'hazard', 'inventory_full', '_gap',
  // 和模组 EventBus.Urgent 对齐:期间事件字数超了也先留这些
  'hunt_stuck', 'bound_npc_seen', 'hellevator_wait_water',
  'teammate_bag_full', 'trade_bag_full', 'sleep_woken',
  'wof_platform']);
const COMBAT_KIND = { start: '开打', end: '收手', dodge_on: '走位', dodge_off: '走位放手', target: '换目标', nav_pause: '让路', recall: '回城' };
const EVENTS_BUDGET = 2000;          // 一段期间事件最多这么多字
const KEY_ROOM_MIN = 700;            // 噪音行再多也给关键事件留这么多
const RUNNING_STALE_MS = 45 * 60000; // 宏任务开始后这么久没见结束就当丢了(插件中途重开、事件被挤掉)
const PAGE = 500;                    // 模组 /events 一页最多 500
const MAX_PAGES = 8;

ev.running = new Map();   // 正在跑的宏任务 → 开始时间(事件时间)
ev.seen = new Map();      // seq → {kind, owner, pend};pusher 先偷看、工具后取走,同一条只判一次
ev.navSeen = false;       // 这次 noWait 导航的结束事件已经认领过

// 按事件顺序判每条是关键(key)、宏任务开始(start)、原语步骤(step)还是宏任务里的寻路(inner)。
// 会改 ev.running,所以同一 seq 只判一次
function annotate(list) {
  for (const e of list || []) {
    const memo = e.seq === undefined ? null : ev.seen.get(e.seq);
    if (memo) { e._kind = memo.kind; e._owner = memo.owner; e._pend = memo.pend; continue; }
    const d = e.data || {};
    const t = e.t || Date.now();
    for (const [k, t0] of ev.running) if (t - t0 > RUNNING_STALE_MS) ev.running.delete(k);
    // 归哪个宏任务:最近开始还没结束的那个;插件中途重开没见到开始的,退一步用模型正在等的宏任务
    const owner = ev.running.size ? [...ev.running.keys()].pop() : ([...ev.pending].find((k) => MACRO_TASKS.has(k) && !ended.has(k)) || '');
    let kind = 'key';
    let pend = false;
    if (e.type === 'task_started' || e.type === 'task_done') {
      const task = String(d.task || '');
      for (const [k, t0] of ev.pendingAt) if (Date.now() - t0 > PENDING_TTL_MS) { ev.pendingAt.delete(k); ev.pending.delete(k); }
      // 认领 tb_call 刚发的那件:发出前后 3 秒内第一个开始的、不是零碎步骤的任务
      const c = ev.claim;
      if (e.type === 'task_started' && c && !c.used && t >= c.t0 - 300 && t <= c.t0 + 3000 && !STEP_TASKS.has(task)) {
        c.used = true;
        addPending(task);
        ev.log(`认领 ${c.path} 发起的任务 ${task}`);
      }
      pend = ev.pending.has(task);
      if (STEP_TASKS.has(task) && !pend) kind = 'step';
      else if (e.type === 'task_started') { ev.running.set(task, t); ended.delete(task); kind = 'start'; }
      else { ev.running.delete(task); ended.add(task); }
    } else if (e.type === 'nav_done') {
      // 只有模型自己 noWait 发出(或等超时转后台)的那趟算关键。阻塞式 tb_nav 的结果工具里已经有了;
      // 宏任务里的每段、闲时自动捡东西/追怪的寻路都折成计数(没通的带原因)
      // 【只认这一趟的】:tb_halt 停掉旧导航后,旧那趟 stopped 的 nav_done 会晚一帧才发,
      // 要是被当成新那趟的结果认领了,新那趟到了反而算 inner,tb_wait types=nav_done 会干等到超时。
      // 所以发出这趟之前的不算,有 requested 坐标的还要对得上
      const req = Array.isArray(d.requested) ? d.requested : null;
      const mine = (!ev.navT0 || t >= ev.navT0 - 200)
        && (!ev.navGoal || !req || (Number(req[0]) === Number(ev.navGoal[0]) && Number(req[1]) === Number(ev.navGoal[1])));
      if (ev.navPending && !ev.navSeen && mine) { ev.navSeen = true; pend = true; }
      else kind = 'inner';
    }
    e._kind = kind; e._owner = owner; e._pend = pend;
    if (e.seq !== undefined) ev.seen.set(e.seq, { kind, owner, pend });
  }
  if (ev.seen.size > 6000) {
    let drop = ev.seen.size - 4000;
    for (const k of ev.seen.keys()) { if (drop-- <= 0) break; ev.seen.delete(k); }
  }
  return list;
}

// 游标之前的事件被模组的环形缓冲(1024 条)挤掉了:seq 不连续就说出来,别装作「没有新事件」
function withGap(before, list) {
  if (before === null || before === undefined || !list.length || typeof list[0].seq !== 'number') return list;
  const lost = list[0].seq - before - 1;
  if (lost <= 0) return list;
  return [{ type: '_gap', t: list[0].t, data: { lost,
    text: `事件缓冲溢出：前面丢了 ${lost} 条（游戏里事件太多，模组只留最近 1024 条），中间可能有没看到的结束或死亡，拿不准就 tb_observe 看一眼` } }, ...list];
}

// 从 since 往后一页页拿完(不动游标)。返回拿到的事件和下一个游标
async function fetchAll(since, signal) {
  const events = [];
  let next = since;
  for (let page = 0; page < MAX_PAGES; page++) {
    const r = await fetchEvents({ since: next, limit: PAGE, signal });
    const list = withGap(next, r.events || []);
    events.push(...list);
    if (typeof r.next === 'number' && r.next > next) next = r.next;
    if ((r.events || []).length < PAGE) break;
  }
  return { events, next };
}

// 来怪、掉血、捡东西、战斗日志、短暂停:只汇总,不单独叫醒等待
function isNoise(e) {
  const t = String(e.type);
  if (t === 'threat' || t === 'hurt' || t === 'picked_up' || t === 'hello' || t.startsWith('log_')) return true;
  if (t === 'game_resumed') return ((e.data || {}).paused_ms || 0) < RESUME_WAKE_MS;
  return false;
}

// ---------------------------------------------------------------------------
// 回包精简:长时间游玩时上下文涨得很快,boss 战里连着十几次几乎一样的长回包还会让模型输出退化。
// 期间事件默认折叠:捡东西只列稀有的,钱合成一个总数、杂物只报件数;战斗日志计数不出(tb_combat_log 点名看);
// 来怪只在同时 >20 只时展开;掉血只在单次 >150 或累计 >30% 血时展开;反复出现的同类事件只留最后一条
// ---------------------------------------------------------------------------
const COIN_VALUE = { 铜币: 1, 银币: 100, 金币: 10000, 铂金币: 1000000 };
// 杂物:方块、凝胶、火把、木材、种子、常见怪物材料、平台/墙/绳、矿石。不在这里的都当稀有列名字(宁可多列,不漏)
const JUNK_RE = /凝胶$|块$|火把$|荧光棒$|木材$|^(红木|乌木|暗影木|珍珠木|针叶木|棕榈木|灰烬木|云|雨云|雪云|蛛网|椎骨|毒刺|腐肉|骨头|晶状体|羽毛|蘑菇|发光蘑菇|毒蘑菇|藤蔓|绳|橡实|蜘蛛牙|尖刺|尖球|破布|黑曜石|仙人掌|南瓜|干草|蜂巢|蜂蜜块|丝绸|木箭|火枪子弹)$|平台$|墙$|种子$|矿$/;
const pickupIsJunk = (name) => JUNK_RE.test(String(name).replace(/[（(].*$/, ''));
function moneyText(copper) {
  if (!copper) return '';
  const parts = [];
  const p = Math.floor(copper / 1000000), g = Math.floor(copper / 10000) % 100, s = Math.floor(copper / 100) % 100, c = copper % 100;
  if (p) parts.push(`${p}铂`); if (g) parts.push(`${g}金`); if (s) parts.push(`${s}银`); if (c && !p && !g) parts.push(`${c}铜`);
  return parts.join('') || '0铜';
}
// 反复出现的同类关键事件只留最后一条(+次数)。这些不折:死活、boss、聊天、任务/导航结束、丢事件提示…
const FOLD_KEEP = new Set(['died', 'respawned', 'boss_spawned', 'boss_gone', 'boss_defeated', 'boss_fight_end', 'boss_loot_dropped', 'boss_bag',
  'player_chat', 'task_done', 'nav_done', '_gap', 'teammate_died', 'bound_npc_seen', 'npc_moved_in', 'meteor_landed', 'wof_platform', 'dd2', 'idle']);
const THREAT_EXPAND = 20;       // 同时超过这么多只才展开来怪明细
const HURT_EXPAND_HIT = 150;    // 单次掉血超过这么多才展开
const HURT_EXPAND_PCT = 0.3;    // 或者累计掉血超过血上限的这么多
let moveAdviceAt = 0;   // tb_wait 位移提示里「tb_wait 不会停人」上次说的时间
// 真人玩家在游戏里的角色名(正则,插件配置 humanNames 或环境变量 TB_HUMAN_NAMES)。
// tb_wait types=boss_end 时只有这些人的游戏聊天能打断(联机时另一个 AI 在 boss 战里说话不叫醒你);没配就谁说话都打断
let HUMAN_RE = humanRe(process.env.TB_HUMAN_NAMES);
function humanRe(src) {
  if (!src || !String(src).trim()) return null;
  try { return new RegExp(String(src), 'i'); } catch { return null; }
}
const CHAT_HINT = '（回话用 tb_call path=/chat body={"text":"..."}；两句至少隔 12 秒）';

const spanText = (a, b) => (!b || a === b ? hhmmss(a) : `${hhmmss(a)}–${hhmmss(b)}`);
function topN(m, n, fmt) {
  const arr = [...m].sort((x, y) => y[1] - x[1]);
  const s = arr.slice(0, n).map(fmt).join(' · ');
  return arr.length > n ? `${s} 等 ${arr.length} 种` : s;
}
const inc = (m, k, n = 1) => m.set(k, (m.get(k) || 0) + n);

function fmtEvents(list, budget = EVENTS_BUDGET, opts = {}) {
  annotate(list);
  let chatHinted = false;   // 「回话用 tb_call /chat…」一段里只写一次
  const key = [];                 // {t, seq, prio, text}
  const steps = new Map();        // 所属宏任务('' = 零散动作) → 计数
  const openStarts = new Map();   // 宏任务开始了、这段里还没见结束
  let threat = null, hurt = null, pick = null, combat = null, resumed = null;
  const logs = new Map();         // 其它 log_*:type → {n, t0, t1, last}
  const bucket = (owner, t) => {
    let b = steps.get(owner);
    if (!b) steps.set(owner, b = { t0: t, t1: t, done: new Map(), fail: new Map(), navOk: 0, navFail: 0, navWhy: new Map() });
    b.t1 = t;
    return b;
  };
  for (const e of list) {
    const d = e.data || {};
    const t = e.t || Date.now();
    switch (e.type) {
      case 'hello': continue;
      case 'task_started':
        if (e._kind === 'start') openStarts.set(d.task, e);
        continue;
      case 'task_done':
        if (e._kind === 'step') {
          const b = bucket(e._owner, t);
          if (OK_OUTCOMES.has(d.outcome)) inc(b.done, `${d.task} ${d.outcome}`);
          else inc(b.fail, `${d.task} ${d.outcome}${d.reason ? `（${String(d.reason).slice(0, 40)}）` : ''}`);
          continue;
        }
        openStarts.delete(d.task);
        key.push({ t, seq: e.seq, type: e.type, prio: e._pend ? 2 : 3, text: fmtEvent(e) });
        continue;
      case 'nav_done':
        if (e._kind === 'inner') {
          const b = bucket(e._owner, t);
          if (d.done) b.navOk++; else { b.navFail++; inc(b.navWhy, d.result || '?'); }
          continue;
        }
        key.push({ t, seq: e.seq, type: e.type, prio: e._pend ? 2 : 3, text: fmtEvent(e) });
        continue;
      case 'threat':
        threat ||= { n: 0, t0: t, max: 0, names: new Map(), close: null };
        threat.n++; threat.t1 = t; threat.last = d;
        threat.max = Math.max(threat.max, d.count || 0);
        if (d.nearest) inc(threat.names, d.nearest);
        // 模型要知道「怪多远」才好决定先清怪还是先干活:记这段里贴得最近的那次
        if (typeof d.dist_tiles === 'number' && (!threat.close || d.dist_tiles < threat.close.dist_tiles)) threat.close = { ...d, t };
        continue;
      case 'hurt':
        hurt ||= { n: 0, t0: t, lost: 0, min: null, from: new Map(), maxHit: 0 };
        hurt.n++; hurt.t1 = t; hurt.lost += d.lost || 0; hurt.last = d;
        hurt.maxHit = Math.max(hurt.maxHit, d.lost || 0);
        if (typeof d.hp === 'number') hurt.min = hurt.min === null ? d.hp : Math.min(hurt.min, d.hp);
        // hurt 里的 from 是谁打的;老版本模组没有就不列
        if (d.from) inc(hurt.from, d.from, d.lost || 0);
        continue;
      case 'picked_up':
        pick ||= { t0: t, items: new Map(), junk: new Map(), copper: 0 };
        pick.t1 = t;
        for (const [k, v] of Object.entries(d.items || {})) {
          if (COIN_VALUE[k]) pick.copper += COIN_VALUE[k] * v;
          else if (pickupIsJunk(k)) inc(pick.junk, k, v);
          else inc(pick.items, k, v);
        }
        continue;
      case 'log_combat': {
        combat ||= { n: 0, t0: t, kinds: new Map() };
        combat.n++; combat.t1 = t;
        const k = String(d.msg || '').split(/\s/)[0];
        inc(combat.kinds, COMBAT_KIND[k] || k || '?');
        continue;
      }
      case 'game_resumed':
        if (!isNoise(e)) break;   // 停了一分钟以上的算关键
        resumed ||= { n: 0, ms: 0 };
        resumed.n++; resumed.ms += d.paused_ms || 0;
        continue;
      default:
        if (String(e.type).startsWith('log_')) {
          let g = logs.get(e.type);
          if (!g) logs.set(e.type, g = { n: 0, t0: t });
          g.n++; g.t1 = t; g.last = d.msg;
          continue;
        }
    }
    let text = e.type === '_gap' ? `${hhmmss(t)} ${d.text}` : fmtEvent(e);
    if (e.type === 'player_chat' && !chatHinted) { chatHinted = true; text += CHAT_HINT; }
    key.push({ t, seq: e.seq, type: e.type, prio: URGENT_TYPES.has(e.type) ? 1 : 3, text });
  }
  // 同类关键事件(boss 换位、队友血低、保命反射、护士回城的各阶段…)出现两次以上只留最后一条,带次数和起止时间
  {
    const groups = new Map();
    for (const k of key) if (k.type && !FOLD_KEEP.has(k.type)) { let g = groups.get(k.type); if (!g) groups.set(k.type, g = []); g.push(k); }
    for (const g of groups.values()) {
      if (g.length < 2) continue;
      const last = g[g.length - 1];
      for (const k of g) if (k !== last) k.drop = true;
      last.text += `（同类共 ${g.length} 条，${spanText(g[0].t, last.t)}）`;
    }
    for (let i = key.length - 1; i >= 0; i--) if (key[i].drop) key.splice(i, 1);
  }
  for (const [task, e] of openStarts) key.push({ t: e.t, seq: e.seq, prio: 3, text: `${hhmmss(e.t)} 开始 ${task}（还在跑）` });
  key.sort((a, b) => (a.seq ?? -1) - (b.seq ?? -1));

  const head = [];
  for (const [owner, b] of steps) {
    const parts = [];
    if (b.done.size) parts.push(topN(b.done, 4, ([k, n]) => `${k}×${n}`));
    if (b.navOk || b.navFail) parts.push(`寻路 ${b.navOk + b.navFail} 段${b.navFail ? `（没通 ${b.navFail}：${topN(b.navWhy, 2, ([k, n]) => `${k}×${n}`)}）` : ''}`);
    if (b.fail.size) parts.push(`没成 ${[...b.fail.values()].reduce((s, n) => s + n, 0)} 次：${topN(b.fail, 3, ([k, n]) => `${k}×${n}`)}`);
    head.push(`· ${spanText(b.t0, b.t1)} ${owner ? `${owner} 内部步骤` : '零散动作'}：${parts.join('；')}`);
  }
  const tail = [];
  const full = !!opts.full;
  if (hurt) {
    const maxHp = hurt.last.max_hp || 0;
    const big = hurt.maxHit > HURT_EXPAND_HIT || (maxHp > 0 && hurt.lost > maxHp * HURT_EXPAND_PCT);
    if (big || full) tail.push(`· ${spanText(hurt.t0, hurt.t1)} 掉血 ${hurt.n} 次共 ${hurt.lost}${hurt.from.size ? `（${topN(hurt.from, 4, ([k, v]) => `${k} ${v}`)}）` : ''}${hurt.n > 1 && hurt.min !== null ? `，最低 ${hurt.min}` : ''}，现在 ${hurt.last.hp}/${hurt.last.max_hp}`);
    else tail.push(`· 掉血共 ${hurt.lost}，现在 ${hurt.last.hp}/${hurt.last.max_hp}`);
  }
  if (threat) {
    const c = threat.close;
    if (threat.max > THREAT_EXPAND || full) {
      const closeText = c && c.dist_tiles < threat.last.dist_tiles ? `；最近贴到 ${c.dist_tiles} 格（${hhmmss(c.t)} ${c.nearest}）` : '';
      tail.push(`· ${spanText(threat.t0, threat.t1)} 来怪提示 ${threat.n} 条，最多同时 ${threat.max} 只（${topN(threat.names, 3, ([k]) => k)}），最后：${threat.last.nearest} 在 ${threat.last.dist_tiles} 格外，共 ${threat.last.count} 只${closeText}`);
    } else tail.push(`· 来怪最多同时 ${threat.max} 只${c ? `，最近贴到 ${c.dist_tiles} 格` : ''}`);
  }
  // 战斗日志计数默认不出(「收手×N 开打×N」每轮都差不多,没信息量),要看用 tb_combat_log
  if (combat && full) tail.push(`· ${spanText(combat.t0, combat.t1)} 战斗日志 ${combat.n} 条：${topN(combat.kinds, 5, ([k, n]) => `${k}×${n}`)}（细节 tb_combat_log）`);
  if (pick) {
    const junkN = [...pick.junk.values()].reduce((a, b) => a + b, 0);
    const rare = pick.items.size ? `稀有：${topN(pick.items, 8, ([k, v]) => `${k}x${v}`)}` : '';
    const rest = [pick.copper ? `钱 +${moneyText(pick.copper)}` : '', junkN ? `杂物 ${junkN} 件${full ? `（${topN(pick.junk, 6, ([k, v]) => `${k}x${v}`)}）` : ''}` : ''].filter(Boolean).join('、');
    tail.push(rare ? `· ${spanText(pick.t0, pick.t1)} 捡到 ${rare}${rest ? `；另有${rest}` : ''}` : `· 捡了${rest}`);
  }
  for (const [type, g] of logs) tail.push(`· ${spanText(g.t0, g.t1)} [${type.slice(4)}] ${g.n > 1 ? `${g.n} 条，最后一条：` : ''}${String(g.last || '').slice(0, 120)}`);
  if (resumed) tail.push(`· 游戏短暂停了 ${resumed.n} 次共 ${Math.round(resumed.ms / 1000)} 秒（切窗口）`);

  // 关键事件按预算挑:紧急的全留,再从新到旧填
  const fixed = [...head, ...tail].reduce((s, l) => s + l.length + 1, 0);
  const room = Math.max(budget - fixed, KEY_ROOM_MIN);
  const lines = key.map((k) => ({ ...k, line: '· ' + k.text.slice(0, 300) }));
  let keyLines = lines;
  let note = '';
  if (lines.reduce((s, l) => s + l.line.length + 1, 0) > room) {
    const keep = new Set();
    let used = 120;   // 给略过说明留位置
    for (const l of [...lines].sort((a, b) => a.prio - b.prio || (b.seq ?? 0) - (a.seq ?? 0))) {
      if (l.prio > 1 && used + l.line.length + 1 > room) continue;
      keep.add(l); used += l.line.length + 1;
    }
    const dropped = lines.filter((l) => !keep.has(l));
    keyLines = lines.filter((l) => keep.has(l));
    const seqs = dropped.map((l) => l.seq).filter((s) => typeof s === 'number');
    if (dropped.length) {
      note = `· （字数有限，略了 ${dropped.length} 条普通事件${seqs.length ? `，seq ${Math.min(...seqs)}–${Math.max(...seqs)}；要看原始记录 tb_call path=/events?since=${Math.min(...seqs) - 1}&limit=50` : ''}）`;
    }
  }
  return [...head, ...keyLines.map((l) => l.line), ...(note ? [note] : []), ...tail].join('\n');
}

function fmtEvent(e, inside = null) {
  const d = e.data || {};
  const t = hhmmss(e.t);
  switch (e.type) {
    case 'idle': {
      const lt = d.last_task || {};
      const last = lt.task ? `上一件:${lt.task} ${lt.result || lt.outcome || ''}${lt.reason ? `(${String(lt.reason).slice(0, 40)})` : ''}。` : '';
      const where = [d.layer, d.biome].filter(Boolean).join(' ');
      return `${t} 闲了 ${d.idle_s ?? '?'} 秒(第 ${d.nth ?? 1} 次)。${last}在 ${where}${d.home_dist != null ? `,离家 ${d.home_dist} 格` : ''},背包空 ${d.free_slots ?? '?'} 格,血 ${d.hp_pct ?? '?'}% 魔 ${d.mana_pct ?? '?'}%。→ ${d.hint || '去目标表挑事做'}`;
    }
    case 'task_started':
      return inside && !MACRO_TASKS.has(d.task) ? `${t} ${inside} 内部：开始 ${d.task}` : `${t} 开始 ${d.task}`;
    case 'task_done':
      if (inside && !MACRO_TASKS.has(d.task)) return `${t} ${inside} 内部：${d.task} ${d.outcome}${d.reason ? `（${d.reason}）` : ''}`;
      return `${t} ${d.task} 结束：${d.outcome}${d.reason ? `（${d.reason}）` : ''}${d.pos ? `，人在 ${posText(d.pos)}` : ''}`;
    case 'nav_done':
      if (inside) return `${t} ${inside} 内部寻路${d.done ? '到了' : `没通（${d.result}），它自己会换路`} ${posText(d.goal)}`;
      return `${t} 导航${d.done ? '到了' : '停了'}：${d.result}${d.detail ? `，${d.detail}` : ''}，目标 ${posText(d.goal)}`;
    case 'hurt': return `${t} 掉血 ${d.lost}，现在 ${d.hp}/${d.max_hp}`;
    case 'threat': return `${t} 有怪进入 60 格：${d.nearest} 在 ${d.dist_tiles} 格外，共 ${d.count} 只`;
    case 'hazard': return `${t} 危险：${d.kind}`;
    case 'world_event': return `${t} 世界：${d.event}${d.active === false ? ' 结束' : ''}`;
    case 'survival': return `${t} 保命反射：${JSON.stringify(d).slice(0, 160)}`;
    case 'died': return `${t} 死了，${d.respawn_s} 秒后复活，死在 ${posText(d.pos)}`;
    case 'respawned': return `${t} 复活了，在 ${posText(d.pos)}，生命 ${d.hp}`;
    case 'boss_spawned': return `${t} Boss 出现：${d.name}，${d.dist_tiles} 格外，血 ${d.life}/${d.life_max}`;
    case 'boss_gone': return `${t} Boss 消失：${d.name}，${d.likely_killed ? '打死了' : `离开时还有 ${d.last_life}/${d.life_max} 血（脱战或跑了）`}${d.others_left ? `，场上还剩 ${d.others_left} 个 boss` : ''}`;
    case 'boss_defeated': return `${t} 【boss 打死了】${d.text || d.name}`;
    // 夜间 boss 估计天亮前打不完
    case 'boss_dawn_risk': return `${t} 【${d.final ? '天亮前最后提醒' : '天亮前可能打不完'}】${d.message}。${d.advice}`;
    case 'boss_fight_end': return `${t} 【这场 boss 战结束】${d.result === 'killed' ? '全部打死' : d.result === 'fled' ? 'boss 跑了/脱战，没打死' : '打死了一部分'}（${(d.bosses || []).map((b) => `${b.name}${b.killed ? '✓' : '✗'}`).join('、')}，打了 ${d.duration_s} 秒${d.me_dead ? '，你现在是死的' : ''}）。${d.result === 'fled' ? '' : '等 boss_loot_dropped 去捡袋子。'}`;
    case 'supply_arrived': return `${t} 队友送的东西到了：${d.reason}${d.asked ? `（之前要的：${d.asked}）` : ''}，可以重做刚才缺料的事了`;
    case 'teammate_needs': return `${t} 队友「${d.from}」缺 ${(d.needs || []).map((x) => `${x.name}x${x.count}`).join('、')}，没自动送（${d.reason}）；你能给的：${(d.can_give || []).map((x) => `${x.name}x${x.count}`).join('、') || '无'}。要给就 tb_call path=/give`;
    case 'auto_supply': return `${t} 队友「${d.from}」缺东西，已经自动去送 ${(d.can_give || []).map((x) => `${x.name}x${x.count}`).join('、')}`;
    case 'need_sent': return `${t} 已向队友要 ${(d.items || []).map((x) => `${x.name}x${x.count}`).join('、')}（${d.why}），队友闲着会自己送来`;
    case 'teammate_died': return `${t} 队友「${d.from}」死了，死在 ${posText(d.pos)}`;
    case 'teammate_hp_low': return `${t} 队友「${d.from}」血低：${d.hp}/${d.max_hp}，离你 ${d.dist} 格`;
    case 'bound_npc_seen': return `${t} 看到被困的「${d.name}」在 (${(d.at || []).join(',')})，离你 ${d.dist} 格。去救：tb_call path=/rescue_npc body={"who":${d.who}}（自己寻路过去、对话解救，结束有 task_done task=rescue_npc）`;
    // 狩猎卡住(why=boxed_in 被关在小空腔 / same_target 同一只怪去不了 / streak 连着失败)。hint 是模组写好的人话
    case 'hunt_stuck': {
      const why = { boxed_in: '人像被关住了', same_target: '同一只怪一直去不了', streak: '连着寻路失败' }[d.why] || d.why || '';
      const cooled = Array.isArray(d.cooled) && d.cooled.length ? `，先不追 ${d.cooled.join('、')}${d.cool_s ? ` ${d.cool_s} 秒` : ''}` : '';
      const tail = d.relocating ? '，已在换刷怪点' : '';
      return `${t} 【狩猎卡住】${why}（连着 ${d.streak ?? '?'} 次${d.target ? `，目标 ${d.target}` : ''}${d.pos ? `，人在 ${posText(d.pos)}` : ''}${cooled}${tail}）。${d.hint || (d.last_fail ? `最后一次：${d.last_fail}` : '')}`;
    }
    // 直通车下面是岩浆、身上没水桶,挂在绳上等(最多 seconds 秒),给了桶自动续挖
    case 'hellevator_wait_water': return `${t} 【直通车等水桶】挂在绳上（${d.row ?? '?'} 行）等水桶，最多 ${d.seconds ?? 180} 秒${d.asked ? `，已向队友要 ${d.asked}` : ''}。${d.detail || '给我水桶/空桶（tb_call path=/give）就自动续挖'}`;
    // 给东西时对方背包放不下。给的一方不扔、每半秒看对方背包,腾够了自动接着给,最多等 wait_s 秒
    case 'teammate_bag_full': return `${t} 【对方背包满】要给「${d.to}」${d.item}x${d.count}，它只放得下 ${d.room ?? 0} 个（空 ${d.free_slots ?? 0} 格，还要腾 ${d.need_slots ?? '?'} 格）。东西先留在你身上，它腾出格子会自动接着给，最多等 ${d.wait_s ?? 90} 秒${d.human ? '；对方是真人玩家，在游戏聊天里跟他说一声要腾格子' : ''}；不给了就 tb_call path=/give_stop`;
    case 'trade_bag_full': return `${t} 【你背包满了，收不下】「${d.from}」要给你 ${d.item}x${d.count}，你只放得下 ${d.room ?? 0} 个（空 ${d.free_slots ?? 0} 格），要再腾 ${d.need_slots ?? '?'} 格：tb_stash 存箱子、/drop 扔没用的或存虚空袋。腾够了它会自动接着给（最多等 90 秒）`;
    // 睡觉中 boss 来了/有人拿着召唤物/入侵开始,AI 自己起床、时间不再加速
    case 'sleep_woken': return `${t} 【起床了】${d.reason}（现在 ${d.clock}）。睡觉会让时间加速，有 boss 或要召 boss 时别再 /sleep`;
    case 'meteor_landed': {
      const where = d.center ? `坑在 ${posText(d.center)}，${d.tiles} 格陨石` : d.x != null ? `落在 (${d.x},${d.y})` : '位置还没扫到';
      return `${t} 【陨石落了】${where}${d.dist != null ? `，离你 ${d.dist} 格${d.dir ? `（${d.dir}）` : ''}` : ''}。${d.note || '/meteor 看坑，/meteor {"dig":true} 去挖'}`;
    }
    case 'meteor_rescan': {
      const n = d.nearest;
      return `${t} 陨石复查（重新同步全图后）：${d.craters ? `${d.craters} 个坑共 ${d.tiles} 格${n ? `，最近的在 ${posText(n.center)}、${n.tiles} 格、离你 ${n.dist} 格` : ''}` : '还是没有陨石块'}。${d.note || ''}`;
    }
    // 打肉山估算平台够不够退。模组每场 short/final/end 各最多报一次
    case 'wof_platform': {
      const head = { short: '【肉山：平台不够】', final: '【肉山：快到头还打不完】', end: '【肉山：平台到头了】' }[d.kind] || '【肉山平台】';
      const nums = d.kind === 'end' ? '' : `（还能退 ${d.room_cells ?? '?'} 格、约 ${d.secs_to_end ?? '?'} 秒到头；${d.dps > 0 ? `团队每秒 ${d.dps}、还要 ${d.kill_sec >= 0 ? d.kill_sec + ' 秒' : '很久'}` : '秒伤还没测出来'}）`;
      return `${t} ${head}${d.message || ''}${nums}。${d.advice || ''}——先打着看，别急着放弃`;
    }
    case 'boss_loot_dropped': return `${t} boss 掉了 ${d.name}，在 (${(d.tile||[]).join(',')})，离你 ${d.dist} 格。去捡：tb_call path=/boss_loot body={"op":"go"}（袋子和旁边的灵魂一起捡，完了有 task_done(task=loot_go)）`;
    case 'boss_regroup': return `${t} boss 都跑去 ${d.to} 那边了，${d.ok ? '已经自动传过去' : '想传过去但没传成：' + d.result}`;
    case 'boss_bag': return `${t} 背包里有 ${d.bags} 个宝藏袋（${(d.names || []).join('、')}），空格 ${d.inventory_free}。${d.inventory_free >= 6 ? '开袋：tb_call path=/open_bags body={"what":"boss"}' : '空格不够，先 tb_stash 再 tb_call path=/open_bags'}`;
    case 'accessory_equipped': return `${t} 新饰品栏自动戴上了 ${d.name}（${d.why}）`;
    case 'npc_rescued': return `${t} 救出了 ${d.name}，它之后会住进有空房的地方`;
    case 'bag_supply': return `${t} 缺的东西先从自己虚空袋里取了：${(d.items || []).map((x) => `${x.name}x${x.count}`).join('、')}${(d.still_need || []).length ? `；还缺 ${d.still_need.map((x) => `${x.name}x${x.count}`).join('、')}，已跟队友要` : ''}`;
    case 'player_chat': return `${t} 队友「${d.from}」在游戏聊天里说：${d.text}`;
    case 'npc_moved_in': return `${t} NPC 入住：${d.name}`;
    case 'inventory_low': return `${t} 背包只剩 ${d.free} 格`;
    case 'inventory_full': return `${t} 背包满了`;
    case 'picked_up': return `${t} 捡到 ${itemsText(d.items)}`;
    case 'dusk_soon': return `${t} 快天黑了（约 ${d.seconds_real} 秒）${d.surface ? '，人在地表' : ''}`;
    case 'hp_low': return `${t} 血低于 35%：${d.hp}/${d.max_hp}`;
    case 'game_resumed': return `${t} 游戏从暂停回来了（停了 ${Math.round((d.paused_ms || 0) / 1000)} 秒）`;
    case 'instruction': return `${t} 游戏内指令：${d.text}`;
    case 'dd2': {
      const c = d.crystal_max ? `水晶 ${d.crystal}/${d.crystal_max}` : '';
      if (d.kind === 'wave') return `${t} 撒旦军队：第 ${d.wave} 波开始，${c}`;
      if (d.kind === 'crystal') return `${t} 撒旦军队：${d.note || '水晶掉血'}，${c}`;
      if (d.kind === 'dead') return `${t} 撒旦军队：人死了（第 ${d.deaths} 次），${c}，复活后会自己回去`;
      if (d.kind === 'return') return `${t} 撒旦军队：复活后回到站位（第 ${d.returns} 次）`;
      if (d.kind === 'medal') return `${t} 撒旦军队：水晶身上掉了 ${d.on_ground} 枚奖章，去捡`;
      if (d.kind === 'ammo') return `${t} 撒旦军队：${d.gun} 只剩 ${d.left} 发子弹，七波不够用`;
      // 联机判输赢(水晶动画 ai[1] / 原版公告),打完自己在水晶 40 格内捡护卫奖章
      if (d.kind === 'result') return `${t} 撒旦军队：判出${d.outcome === 'won' ? '【打赢了】' : d.outcome === 'lost' ? '【输了】' : '结果'}（${d.by || ''}）${d.note ? '，' + d.note : ''}。等原版动画放完会自己捡奖章，不用手动 loot_go`;
      return `${t} 撒旦军队：${d.kind} ${c}`;
    }
    case 'hello': return `${t} 事件通道已连上`;
    default:
      if (String(e.type).startsWith('log_')) return `${t} [${e.type.slice(4)}] ${d.msg}`;
      return `${t} ${e.type} ${JSON.stringify(d).slice(0, 160)}`;
  }
}

// 所有 tb_* 都从这里注册:记会话、计数在飞、结果末尾附上期间事件
// schema 写死 type:'integer' 时,模型偶尔把数字发成字符串("2864"),被宿主拦下报 "x" must be an integer,只能原样重发。
// 所有用 tool() 注册的工具:顶层 integer 字段统一改成 oneOf integer/string(和 tb_wait.seconds、tb_mine_item.item 一样的写法),
// 执行前把数字字符串转回数字;不是数字的字符串直接回一句说明,不往下发
function looseIntParams(params) {
  const intKeys = [];
  if (!params || typeof params !== 'object') return { params, intKeys };
  const out = {};
  for (const [k, v] of Object.entries(params)) {
    if (v && typeof v === 'object' && v.type === 'integer') {
      const { type, ...rest } = v;
      out[k] = { ...rest, oneOf: [{ type: 'integer' }, { type: 'string' }] };
      intKeys.push(k);
    } else out[k] = v;
  }
  return { params: out, intKeys };
}
function coerceInts(args, intKeys) {
  if (!args || !intKeys.length) return { args, bad: null };
  const a = { ...args };
  for (const k of intKeys) {
    const v = a[k];
    if (typeof v !== 'string') continue;
    const s = v.trim();
    if (s === '') { delete a[k]; continue; }
    const n = Number(s);
    if (!Number.isFinite(n)) return { args: a, bad: `${k} 要是整数，收到的是 ${JSON.stringify(v)}` };
    a[k] = Math.round(n);
  }
  return { args: a, bad: null };
}

function tool(opts) {
  const run = opts.execute;
  const { params: looseParams, intKeys } = looseIntParams(opts.parameters);
  return defineTool({
    ...opts,
    parameters: looseParams,
    async execute(rawArgs, exec) {
      const { args, bad } = coerceInts(rawArgs, intKeys);
      if (bad) return TEXT(`${opts.name}：参数不对，${bad}（写数字，例如 2864）`);
      if (exec && exec.agent && exec.agent.id) ev.sessionId = exec.agent.id;
      // 先对表再干活:不然第一次调用期间发生的事会被「对表」直接跳过
      try { await ensureCursor(); } catch { /* 游戏不在线,结果里就没有事件 */ }
      ev.inflight++;
      let out;
      try { out = await run.call(this, args, exec); }
      finally { ev.inflight--; }
      try {
        const evs = await drainEvents(exec && exec.signal);
        const evText = evs.length ? fmtEvents(evs) : '';
        if (evText && out && typeof out.text === 'string') out = { ...out, text: `${out.text}\n\n期间事件：\n${evText}` };
      } catch { /* 事件读不到不影响结果 */ }
      return out;
    },
  });
}

// 没有工具在跑时盯着事件流,值得醒来的推进会话。有工具在跑就不碰(事件归那个工具的结果)。
// 会话自己在跑(没调工具,在想或在写)时也不推:攒着,空了一次推完;死了/Boss/血低这种插话进去
async function pusher() {
  let peek = null;
  let heldSince = 0;
  while (!ev.disposed) {
    try {
      // 自动推送默认关(会话里会多出一串事件消息,有的人不喜欢);打开:插件配置 push: true、环境变量 AITERRA_PUSH=1 或 tb_watch on=true。
      // 关着时事件照样附在每个 tb_* 结果的「期间事件」里,tb_wait 也照样能等到
      if (!ev.watch) { await sleep(2000); continue; }
      if (!ev.sessionId || !ev.controller) { await sleep(1000); continue; }
      const wakes = isWake;
      await ensureCursor();
      const since = Math.max(ev.cursor, peek ?? ev.cursor);
      const r = await fetchEvents({ since, timeoutMs: 20000 });
      if (ev.disposed) break;
      const fresh = annotate((r.events || []).filter((e) => e.seq > ev.cursor));
      const next = typeof r.next === 'number' ? r.next : since;
      if (!fresh.length) { peek = Math.max(next, since); continue; }
      if (ev.inflight > 0) { peek = next; continue; }
      if (!fresh.some(wakes)) { peek = next; continue; }
      await sleep(PUSH_COALESCE_MS);
      const gap = Date.now() - ev.lastPushAt;
      if (gap < PUSH_MIN_GAP_MS) await sleep(PUSH_MIN_GAP_MS - gap);
      if (ev.inflight > 0 || !ev.sessionId) { peek = next; continue; }
      const all = await fetchAll(ev.cursor);
      const list = annotate(all.events);
      // 合并窗口里可能有工具跑过、把触发那条事件连同游标一起带走了。剩下的要是没一条值得叫醒,就别推
      if (!list.length || !list.some(wakes)) { peek = all.next; continue; }
      const running = await sessionRunning();
      const urgent = list.some((e) => STEER_TYPES.has(e.type));
      if (running === true && !urgent) {
        if (!heldSince) heldSince = Date.now();
        if (Date.now() - heldSince < PUSH_HOLD_MAX_MS) {
          // 游标不动、peek 清掉:下一轮从游标重读,攒着的事件一起带上
          peek = null;
          await sleep(PUSH_BUSY_RECHECK_MS);
          continue;
        }
      }
      // 攒多了不按条数砍(关键的也可能被砍掉),fmtEvents 自己按重要性和字数预算挑
      const text = [
        `[AiTerra 事件 · 自动推送 ${hhmmss(Date.now())}]${running === true ? '（你正在忙，这是插话）' : ''}`,
        fmtEvents(list),
        await whereNow(),
        '（这是游戏事件通知，不是人说的话。按内容决定下一步并直接行动；没什么要做就一句话说明现状。）',
      ].filter(Boolean).join('\n');
      await ev.controller.prompt(
        { sessionId: ev.sessionId, requestId: crypto.randomUUID(), mode: running === true ? 'steer' : 'queue', content: [{ type: 'text', text }] },
        AbortSignal.timeout(10000),
      );
      if (all.next > ev.cursor) ev.cursor = all.next;
      notePending(list);
      peek = null;
      heldSince = 0;
      ev.lastPushAt = Date.now();
    } catch (e) {
      const msg = String((e && e.message) || e);
      if (!/ECONNREFUSED|fetch failed|aborted/i.test(msg)) ev.log('推送出错：' + msg);
      if (/not-found|not found|disposed/i.test(msg)) ev.sessionId = null;
      await sleep(3000);
    }
  }
}

// 系统提示里的一小段:怎么用事件循环。最要紧的几条写进系统提示,比只写在长手册里靠谱
const LOOP_RULES = [
  '## 泰拉瑞亚事件循环（用 tb_* 工具时）',
  '- 会持续一段时间的动作（tb_nav、tb_chop、tb_mine_vein、tb_stash、盖房、炸珠子等）优先传 noWait=true 发出，然后用 tb_wait 等结束事件。绝不要用 shell 的 sleep / Start-Sleep、也不要自己轮询 /state 或 /nav2/status 来等。',
  '- 每个 tb_* 结果末尾的「期间事件」是这段时间游戏里发生的事（动作结束、导航到达/失败、掉血、来怪、死亡、Boss、背包满、天黑）。先看它再决定下一步。任务内部的每一步、来怪、掉血、捡东西、战斗日志已经折成一行计数，不用再为它们单独查状态。',
  '- tb_wait 的 types 可以直接写任务名（例如 types=arena_build 或 types=gem_farm），只在那个任务结束时返回，比 types=task_done 准（task_done 是随便哪个任务结束都算，包括闲时自动回城这类）。死亡、Boss 出现/打完/消失、血低、危险、游戏里有人说话会提前打断等待；用户发来新消息也会马上打断。一般 seconds=60~90，最多 120；长任务到时间没结束会带一行进度心跳，看一眼再接着等。types 写了任务名时 seconds 最多 300。',
  '- **boss 战用 tb_wait types=boss_end**：一直等到这场打完或 boss 跑了才回（最多 300 秒），中途只有你自己死了、真人玩家在游戏里说话、用户发消息会叫醒；队友血低、boss 换位、保命反射、护士回城都折进摘要。别一轮轮 40 秒地等，连发十来次几乎一样的回包会让输出变差。',
  '- 只读/等待类工具（tb_wait、tb_grid、tb_observe、tb_events、tb_loadout…）同一个连着调 3 次后，第 4 次会被拒，换参数也算同一个：先换个动作（tb_nav、tb_call /chat 说句话…）或结束这一轮。',
  '- 回包默认是短版：期间事件里捡东西只列稀有的（钱合成一个数、杂物只报件数），战斗日志不列（要看 tb_combat_log），来怪/掉血不多时各一行；tb_grid 默认一行敌人概况，tb_observe 默认短版，tb_loadout 30 分钟内再调只回变化，/hunt 回包去掉零值和明细。要全量都加 full=true（tb_wait、tb_grid、tb_observe、tb_loadout、tb_call 都认）。',
  '- 背包空几格看结果末尾的「背包空 N 格」（tb_observe 也有），别自己数 /state 的 items：那里只列有东西的格子。',
  '- 事件默认不会自动推送到对话里（插件配置 push: true 或 tb_watch on=true 才推）。要等动作结束、boss 出现/打完，用 tb_wait；每个 tb_* 结果末尾的「期间事件」也会带上这段时间发生的事。',
  '- 游戏连不上（报 ECONNREFUSED / fetch failed）：游戏没开、没进世界，或者端口不对。tb_connect 看现在连的哪个端口；联机时每个 AI 客户端端口不同。',
  '- 同一个动作连续失败两次就换办法。tb_craft 要多件直接传 amount，不要连调。',
].join('\n');
const LOOP_RULES_ORDER = 62;

// signal 是 dsh 的取消信号：用户点停止时，这里最多 500ms 就退出来，
// 不再像以前那样等满超时（等满的话整个 turn 都会挂在深度求索中）。
async function waitDone(path, timeoutMs, signal) {
  const t0 = Date.now();
  while (Date.now() - t0 < timeoutMs) {
    if (signal?.aborted) return { done: false, aborted: true };
    await sleep(500);
    if (signal?.aborted) return { done: false, aborted: true };
    try {
      const d = await tb(path, null, 5000);
      if (d.done || (d.outcome && d.outcome !== 'running')) return d;
    } catch { /* 接口短暂不可用，继续等 */ }
  }
  return { done: false, timeout: true };
}

// 导航的等待比其它任务更讲究：游戏暂停时角色根本不动，等下去只是干耗。
// 所以顺带查 /nav2/status，游戏一暂停就立刻返回。
async function waitNav(timeoutMs, signal) {
  const t0 = Date.now();
  while (Date.now() - t0 < timeoutMs) {
    if (signal?.aborted) return { done: false, aborted: true };
    await sleep(500);
    if (signal?.aborted) return { done: false, aborted: true };
    try {
      const [d, job] = await Promise.all([
        tb('/nav_recede_done', null, 5000),
        tb('/nav2/status', null, 5000).catch(() => null),
      ]);
      if (d.done || (d.outcome && d.outcome !== 'running')) return d;
      if (job && job.paused && job.pause_reason === 'game') return { done: false, paused: 'game' };
    } catch { /* 接口短暂不可用，继续等 */ }
  }
  return { done: false, timeout: true };
}

const TEXT = (text) => ({ text });

const TEXT_OUT = {
  schema: { type: 'object', additionalProperties: true, properties: { text: { type: 'string', required: true } } },
  render: (_args, v) => [{ type: 'text', text: v.text }],
};

// 工具定义上的硬超时上限(harness 杀调用用),不是我们等的时长
const NAV_WAIT_MS = 300000;
// 阻塞式调用最多只等这么久,没完【不杀任务】,交给事件循环——结束时推送 task_done / nav_done。
// 等太久整轮就挂死,模型看起来像卡住;超时把任务停掉的话,一趟长路就白走了
const NAV_GO_WAIT_MS = 20000;
const TASK_BLOCK_MS = 30000;
const HANDOFF_NOTE = (what, status) => `**继续在后台干**，结束时会推送 ${what} 的 task_done 事件（想原地等就 tb_wait types=task_done；中途看数字 tb_call GET ${status}）`;

// 脚所在格，tb_nav 的 gx、gy 要的就是这个。pos 是碰撞箱左上角，用它算出来的行比脚高 2 格
function feetOf(st) {
  const p = st.player || {};
  if (Array.isArray(p.feet)) return { x: p.feet[0], y: p.feet[1] };
  const pos = p.pos || {};
  return { x: Math.floor((pos.x || 0) / 16), y: Math.floor(((pos.y || 0) + (p.height || 42) - 1) / 16) };
}

// 背包 0–49 格里空着的格数。/state 只列有东西的格子,所以只能「50 减去占了的」,
// 不能数「名字为空的」——那样永远是 0,会一直以为背包满了
function freeSlots(st) {
  const items = st && st.equipment && st.equipment.items;
  if (!Array.isArray(items)) return null;
  return 50 - new Set(items.filter((i) => i && i.slot >= 0 && i.slot <= 49 && i.name).map((i) => i.slot)).size;
}

async function whereNow() {
  try {
    const st = await tb('/state', null, 5000);
    const f = feetOf(st);
    const free = freeSlots(st);
    return `现在脚在 (${f.x}, ${f.y})，生命 ${st.player?.hp}/${st.player?.max_hp}${free === null ? '' : `，背包空 ${free} 格${free < 5 ? '（快满了，先 tb_stash）' : ''}`}${await mateLine()}`;
  } catch {
    return '现在位置读不到';
  }
}

// 联机:队友一行。【只在队友情况变了才附】(远近分档、血低没低、在干什么/打算/死活),
// 没变就不附,省 token。单机或读不到 /team 就什么都不加
let lastMateSig = '';
async function mateLine() {
  let team;
  try { team = await tb('/team', null, 3000); } catch { return ''; }
  const mates = (team && Array.isArray(team.teammates)) ? team.teammates : [];
  if (!mates.length) return '';
  // 队友行每次都附会很占地方。远近只分 50/200 两道线;血只分「低于 30%」和「不低」两档(boss 战里血每几秒一个样);
  // doing 里的寻路、在打怪这种几秒一变的段不算,数字也不算(「寻路 离目标 25 格」)
  const band = (d) => (d < 50 ? '近' : d < 200 ? '中' : '远');
  const doingSig = (d) => String(d || '').split(/;\s*/).filter((x) => x && !/^寻路|^在打怪/.test(x)).join(';').replace(/\d+/g, '#');
  const sig = mates.map((m) => [m.name, m.dead, band(m.dist), m.hp * 10 < Math.max(1, m.max_hp) * 3, doingSig(m.doing), m.intent].join('|')).join(';');
  if (sig === lastMateSig) return '';
  lastMateSig = sig;
  return '\n' + mates.map((m) => `队友「${m.name}」${m.dead ? '死了，等复活' : `(${m.feet[0]}, ${m.feet[1]}) 离你 ${m.dist} 格 血 ${m.hp}/${m.max_hp}`}`
    + `${m.doing ? `，在干：${m.doing}` : ''}${m.intent ? `，打算：${m.intent}` : ''}`).join('\n');
}

// 走到一格。noWait 也走 /nav_recede，不走 /nav2/go：那条路氧气保护一接管任务就取消了，不会接着走，
// 也没有行号修正。换气后的任务 id 还会变，所以状态也不按 id 查
async function navTo(gx, gy, { noWait, noDig, signal } = {}) {
  await tb('/nav_recede', { gx, gy, no_dig: !!noDig });
  ev.navSeen = false;   // 新的一趟:它的 nav_done 还没认领
  ev.navGoal = [gx, gy]; ev.navT0 = Date.now();   // 认领时对坐标,旧导航晚到的 nav_done 不算
  if (noWait) { ev.navPending = true; return `导航到 (${gx}, ${gy})：已出发。到了或失败会有 nav_done 事件（自动推送或 tb_wait 等），也可以 tb_nav_status 看进度`; }
  const d = await waitNav(NAV_GO_WAIT_MS, signal);
  if (d.aborted) {
    // 工具层放弃时必须显式停掉，否则 nav_recede 会在游戏里一直自己走
    try { await tb('/nav_recede_stop'); } catch {}
    return `导航到 (${gx}, ${gy})：**已取消**，${await whereNow()}`;
  }
  if (d.paused) {
    try { await tb('/nav_recede_stop'); } catch {}
    return `导航到 (${gx}, ${gy})：**游戏暂停了（大概率你在操作），角色没在动，已停止寻路**。切回游戏窗口再发一次，${await whereNow()}`;
  }
  if (d.timeout) {
    // 没到不代表走不到。人还在走,别停;到了或失败会有 nav_done 事件
    ev.navPending = true;
    return `导航到 (${gx}, ${gy})：${NAV_GO_WAIT_MS / 1000} 秒还在走，**继续在后台走**，到了或失败会推送 nav_done（想原地等就 tb_wait types=nav_done），${await whereNow()}`;
  }
  if (!d.done) {
    return `导航到 (${gx}, ${gy})：**没走完**，${await whereNow()}（${JSON.stringify(d)}）`;
  }
  return `导航到 (${gx}, ${gy})：到了，${await whereNow()}（${JSON.stringify(d)}）`;
}

// 砍树和挖矿都是发一次、等 mod 自己干完。等不到就叫停，别让它在后面一直干
async function runHarvest(path, payload, label, signal) {
  const { noWait, ...body } = payload || {};
  const r = await tb(path, body);
  if (r.ok === false) return TEXT(`${label}：没开始（${JSON.stringify(r)}）`);
  if (noWait) { ev.pending.add('harvest'); return TEXT(`${label}：已开始，在后台干。结束时会来一条 harvest 的 task_done 事件（自动推送或 tb_wait 等），也可以 tb_call GET /harvest_status 看进度`); }
  const d = await waitDone('/harvest_status', TASK_BLOCK_MS, signal);
  if (d.aborted) { try { await tb('/harvest_stop', {}); } catch {} return TEXT(`${label}：**已取消**，${await whereNow()}`); }
  if (d.timeout) { ev.pending.add('harvest'); return TEXT(`${label}：${TASK_BLOCK_MS / 1000} 秒还没干完，${HANDOFF_NOTE('harvest', '/harvest_status')}，${await whereNow()}`); }
  const gained = Object.entries(d.gained || {}).map(([k, v]) => `${k}x${v}`).join(' · ') || '无';
  const lines = [
    `${label}：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}）`,
    `完成 ${d.finished} 个，跳过 ${d.skipped} 个，还剩 ${d.left} 格，没捡到 ${d.drops_left} 件`,
    `获得 ${gained}`,
    await whereNow(),
  ];
  if (String(d.reason || '').match(/inventory_full|背包放不下/)) lines.push('背包满了，用 tb_stash 收进箱子再继续');
  return TEXT(lines.join('\n'));
}

async function runStash(path, payload, label, signal) {
  const { noWait, ...body } = payload || {};
  const r = await tb(path, body);
  if (r.ok === false) return TEXT(`${label}：没开始（${r.error}）`);
  if (noWait) { ev.pending.add('stash'); return TEXT(`${label}：已开始，在后台干。结束时会来一条 stash 的 task_done 事件（自动推送或 tb_wait 等），也可以 tb_call GET /stash_status 看进度`); }
  const d = await waitDone('/stash_status', TASK_BLOCK_MS, signal);
  if (d.aborted) { try { await tb('/stash_stop', {}); } catch {} return TEXT(`${label}：**已取消**，${await whereNow()}`); }
  if (d.timeout) { ev.pending.add('stash'); return TEXT(`${label}：${TASK_BLOCK_MS / 1000} 秒还没干完，${HANDOFF_NOTE('stash', '/stash_status')}，${await whereNow()}`); }
  const moved = Object.entries(d.moved || {}).map(([k, v]) => `${k}x${v}`).join(' · ') || '无';
  return TEXT([
    `${label}：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}）`,
    `搬了 ${moved}`,
    `用了 ${d.chests} 个箱子，背包现在空 ${d.free} 格`,
    await whereNow(),
  ].join('\n'));
}

// 【回家存】:野外的箱子不是自己的,下次也找不到;存回家里的箱子,用魔镜回城比跑回去快。
// 模组的 /home_stash:魔镜回城 → 背包存进出生点附近的箱子 → 宠物里的也取出来存进去
async function runHomeStash(payload, signal) {
  const { noWait, keep, radius, all, only } = payload || {};
  const body = { keep: keep || '', radius: radius || 40, all: !!all };
  if (only) body.only = only;   // 只存点名的(快捷栏里点名的也存)
  let r;
  try { r = await tb('/home_stash', body); } catch (e) { return TEXT(`回家存箱：没开始（${e.message}）`); }
  if (r.ok === false || r.accepted === false) return TEXT(`回家存箱：没开始（${r.error || r.reason || JSON.stringify(r)}）。身上没魔镜/回忆药水就先补；真要存在身边的箱子用 here=true`);
  if (noWait) { ev.pending.add('home_stash'); return TEXT('回家存箱：已用魔镜回城，在后台存。tb_wait types=home_stash 等结束（30 秒查一次状态），也可以 tb_call GET /home_stash_status 看'); }
  const d = await waitDone('/home_stash_status', 60000, signal);
  if (d.aborted) { try { await tb('/home_stash_stop', {}); } catch {} return TEXT(`回家存箱：**已取消**，${await whereNow()}`); }
  if (d.timeout) { ev.pending.add('home_stash'); return TEXT(`回家存箱：60 秒还没存完，继续在后台存，tb_wait types=home_stash 等，${await whereNow()}`); }
  const tip = /no_chest_nearby/.test(String(d.reason || '')) ? '（回城点附近 40 格没箱子：出生点是不是设在了别处的床，比如世纪之花场地？在家里站着用 here=true 存）' : '';
  return TEXT([
    `回家存箱：${d.outcome === 'done' ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}）${tip}`,
    `存了 ${d.stash_rounds ?? 0} 轮，从宠物取出 ${d.from_pet ?? 0} 个；${d.stash || ''}`,
    '人现在在家，要回原来的地方用 tb_nav 走回去',
    await whereNow(),
  ].join('\n'));
}

// tb_observe 默认短版。关键物品 = 进度相关、要记格子号的那些
const KEY_ITEM_RE = /魂|锭|钥匙|宝藏袋|治疗药水|蜂蜜|生命水晶|生命果|水晶碎块|独角兽角|妖精尘|黑晶状体|恶魔之心|史莱姆王冠|可疑|蠕虫诱饵|血腥脊椎|憎恶之蜂|机械|巫毒|血泪|战旗|海盗地图|雪球|南瓜月|霜月|徽章|碎片|召唤|晶塔|以太水晶|回忆药水|魔镜|虫洞药水/;
function summarizeShort(st) {
  const p = st.player || {};
  const w = st.world || {};
  const eq = st.equipment || {};
  const held = eq.held_item || {};
  const items = eq.items || [];
  const f = feetOf(st);
  const hot = items.filter((i) => i.slot >= 0 && i.slot <= 9).map((i) => `${i.slot}:${i.name}x${i.stack}`).join(' · ');
  const bag = items.filter((i) => i.slot >= 10 && i.slot <= 49 && i.name);
  const key = bag.filter((i) => KEY_ITEM_RE.test(i.name));
  const free = freeSlots(st);
  const ground = (st.dropped_items || []).map((i) => ({ ...i, gx: Math.floor((i.pos?.x || 0) / 16), gy: Math.floor((i.pos?.y || 0) / 16) }));
  let groundCopper = 0;
  const groundRare = [];
  for (const i of ground) {
    if (COIN_VALUE[i.name]) groundCopper += COIN_VALUE[i.name] * (i.stack || 1);
    else if (!pickupIsJunk(i.name)) groundRare.push(i);
  }
  groundRare.sort((a, b) => Math.hypot(a.gx - f.x, a.gy - f.y) - Math.hypot(b.gx - f.x, b.gy - f.y));
  const groundTxt = [groundRare.slice(0, 6).map((i) => `${i.name}x${i.stack}@(${i.gx},${i.gy})`).join(' · '), groundCopper ? `钱 ${moneyText(groundCopper)}` : ''].filter(Boolean).join('；');
  return [
    `生命 ${p.hp}/${p.max_hp}  魔力 ${p.mana}/${p.max_mana}  防御 ${p.defense ?? '-'}  脚 (${f.x}, ${f.y})  ${p.biome ?? '-'}  ${w.clock ?? '-'}${w.day === false ? ' 夜里' : ''}`,
    ...(p.auto_combat === false ? ['自动战斗**关着，用 tb_call path=/combat body={"on":true} 打开**'] : []),
    `手持 ${held.name ?? '-'}（热键 ${eq.selected_slot ?? '-'}）  热键栏 ${hot || '空'}`,
    `背包空 ${free ?? '-'} 格${free !== null && free < 5 ? '（快满了，先 tb_stash）' : ''}；关键物品 ${key.map((i) => `${i.slot}:${i.name}x${i.stack}`).join(' · ') || '无'}（其余 ${bag.length - key.length} 格略，full=true 看全部）`,
    `地上稀有 ${groundTxt || '无'}${ground.length ? `（地上共 ${ground.length} 件）` : ''}${p.auto_loot === false ? `（**${p.auto_loot_note || '自动拾取关着'}**）` : ''}`,
  ].join('\n');
}

// tb_grid 默认一行(41×41 字符画很占 token,平时只要知道附近的敌人)
function gridLine(g, f) {
  const npcs = (g.npcs || []).map((n) => {
    const dx = (n.tileX ?? 0) - f.x, dy = (n.tileY ?? 0) - f.y;
    const dir = `${dx < -2 ? '左' : dx > 2 ? '右' : ''}${dy < -2 ? '上' : dy > 2 ? '下' : ''}` || '贴身';
    return { n, d: Math.round(Math.hypot(dx, dy)), dir };
  }).sort((a, b) => a.d - b.d);
  if (!npcs.length) return `脚 (${f.x}, ${f.y})，附近没敌人（地形字符画 full=true）`;
  const show = npcs.slice(0, 5).map(({ n, d, dir }) => `${n.typeName} ${d} 格${dir}${n.lifeMax > 0 ? `（血 ${Math.round((n.life * 100) / n.lifeMax)}%）` : ''}`).join('、');
  return `脚 (${f.x}, ${f.y})，附近敌人 ${npcs.length} 只，最近 ${npcs[0].d} 格：${show}${npcs.length > 5 ? ' 等' : ''}（地形字符画 full=true）`;
}

// tb_loadout 30 分钟内再调只回和上次比变了的几项。按「【xx】」一行一项比,一项里是「、」分开的清单就只列增减
const LOADOUT_DIFF_MS = 30 * 60000;
let lastLoadout = null;   // {text, t}
function loadoutDiff(text, full) {
  const prev = lastLoadout;
  lastLoadout = { text, t: Date.now() };
  if (full || !prev || Date.now() - prev.t > LOADOUT_DIFF_MS) return text;
  const split = (t) => {
    const m = new Map();
    for (const line of t.split('\n').map((l) => l.trim()).filter(Boolean)) {
      const h = (line.match(/^【[^】]+】/) || [line.slice(0, 12)])[0];
      m.set(m.has(h) ? h + '#' + m.size : h, line);
    }
    return m;
  };
  const a = split(prev.text), b = split(text);
  const out = [];
  for (const [h, line] of b) {
    const old = a.get(h);
    if (old === line) continue;
    if (old === undefined) { out.push(`+ ${line}`); continue; }
    const toks = (l) => l.slice(h.length).split(/[、;；]/).map((x) => x.trim()).filter(Boolean);
    const ot = new Set(toks(old)), nt = new Set(toks(line));
    const gone = [...ot].filter((x) => !nt.has(x)), added = [...nt].filter((x) => !ot.has(x));
    const delta = `${h} ${[...gone.map((x) => `-${x}`), ...added.map((x) => `+${x}`)].join(' ')}`;
    out.push(delta.length < line.length ? delta : line);
  }
  for (const h of a.keys()) if (!b.has(h)) out.push(`- ${h}（没了）`);
  const when = hhmmss(prev.t);
  if (!out.length) return `盘点和上次（${when}）一样，没变化（全文 tb_loadout full=true）`;
  return `和上次盘点（${when}）比，变了 ${out.length} 项，其余 ${b.size - out.length} 项没变（全文 tb_loadout full=true）：\n${out.join('\n')}`;
}

// /hunt 回包精简。nav_fail_log 只留总数 + 按原因分类 + hint(recent 明细去掉);
// 其余字段去掉零值(false/0/空串/空数组/null),关着的子模块(撤退、锚点、优先表、扫帚)只写「关」,清单最多 3 条;禁挖半径、刷怪框数字这种固定配置去掉。
// 不精简的话整段 JSON 截到 3000 字时,recent 一长,后面的击杀数、每分钟击杀、清场列表全被截掉
const HUNT_DROP = new Set(['no_dig_radius', 'range']);
const HUNT_SUB_OFF = new Set(['retreat', 'anchor', 'priority', 'broom']);
const HUNT_KEEP = new Set(['ok', 'on', 'state', 'kills', 'kills_per_min', 'minutes']);   // 零也要给:狩猎开着却一只没打到是有用的信息
function pruneZero(v, depth = 0) {
  if (Array.isArray(v)) {
    const arr = v.map((x) => pruneZero(x, depth + 1)).filter((x) => x !== undefined);
    if (!arr.length) return undefined;
    return arr.length > 3 ? [...arr.slice(0, 3), `…共 ${arr.length} 条`] : arr;
  }
  if (v && typeof v === 'object') {
    const o = {};
    for (const [k, x] of Object.entries(v)) {
      if (HUNT_DROP.has(k)) continue;
      if (HUNT_SUB_OFF.has(k) && x && typeof x === 'object' && x.on === false) { o[k] = '关'; continue; }
      if (depth <= 1 && HUNT_KEEP.has(k)) { o[k] = x; continue; }
      const y = pruneZero(x, depth + 1);
      if (y !== undefined) o[k] = y;
    }
    return Object.keys(o).length ? o : undefined;
  }
  if (v === false || v === 0 || v === '' || v === null || v === undefined) return undefined;
  return v;
}
function compactHunt(r) {
  const o = JSON.parse(JSON.stringify(r));
  for (const h of [o, o.hunt].filter((x) => x && typeof x === 'object')) {
    const n = h.nav_fail_log;
    if (n && typeof n === 'object') {
      const by = Object.entries(n.by_verdict || {}).sort((x, y) => y[1] - x[1]).map(([k, v]) => `${k}×${v}`).join(' ');
      h.nav_fail_log = n.fails ? `去不了 ${n.fails} 次${n.bug_suspects ? `（疑似 bug ${n.bug_suspects}）` : ''}${by ? `：${by}` : ''}${n.hint ? `。${n.hint}` : ''}` : '';
    }
  }
  const p = pruneZero(o) || {};
  return `${JSON.stringify(p).slice(0, 3000)}
（零值字段、寻路失败明细、禁挖半径、刷怪框数字略了，要原样回包 tb_call path=/hunt full=true）`;
}

function summarize(st) {
  const p = st.player || {};
  const w = st.world || {};
  const eq = st.equipment || {};
  const held = eq.held_item || {};
  // 格子号要写出来：tb_hold 按它拿，背包 10 号以后的东西以前根本显示不到
  const list = (from, to) => (eq.items || []).filter((i) => i.slot >= from && i.slot <= to)
    .map((i) => `${i.slot}:${i.name}x${i.stack}`).join(' · ');
  const f = feetOf(st);
  return [
    `生命 ${p.hp}/${p.max_hp}  魔力 ${p.mana}/${p.max_mana}  防御 ${p.defense ?? '-'}`,
    `脚所在格 (${f.x}, ${f.y})  生物群系 ${p.biome ?? '-'}  着地 ${p.on_ground}`,
    `自动战斗 ${p.auto_combat === false ? '**关着，用 tb_call path=/combat body={"on":true} 打开**' : p.auto_combat ? '开' : '-'}`,
    `时间 ${w.clock ?? '-'}  白天 ${w.day}  困难模式 ${w.hardmode}`,
    `手持 ${held.name ?? '-'}（热键 ${eq.selected_slot ?? '-'}）`,
    wornText(eq.worn),
    `热键栏 ${list(0, 9) || '空'}`,
    `背包 ${list(10, 49) || '空'}`,
    `背包空格 ${freeSlots(st) ?? '-'} 个（少于 5 个时用 tb_stash 收进箱子，不要等满）`,
    `地上的掉落物 ${droppedText(st.dropped_items, f)}${p.auto_loot === false ? `（**${p.auto_loot_note || '自动拾取关着'}**）` : '（闲着时怪物掉的会自动去捡，只走现成的路）'}`,
    ...(p.spawn ? [`重生点 ${p.spawn.text}`] : []),
    ...(p.last_heal ? [`最近喝治疗药 ${p.last_heal.ago_s} 秒前 ${p.last_heal.who} 喝了 ${p.last_heal.item}，回 ${p.last_heal.healed} 血；药水病还剩 ${p.potion_sickness_s ?? 0} 秒`] : []),
  ].join('\n');
}

// 穿戴分头/身/腿/饰品写,一眼看出缺哪件。
// worn 的 slot 就是 armor 格号:0 头 1 身 2 腿 3~9 饰品;空格写「空」,名字取不到写 #id
function wornText(worn) {
  const list = worn || [];
  const at = (s) => list.find((i) => i.slot === s);
  const nm = (i) => (i && (i.full_name || i.name || `#${i.id}`)) || '空';
  const acc = list.filter((i) => i.slot >= 3).map(nm);
  return `穿戴 头 ${nm(at(0))} · 身 ${nm(at(1))} · 腿 ${nm(at(2))} · 饰品 ${acc.join('、') || '无'}`;
}

// 地上的东西以前全列(一屏 18 条),现在只列离脚最近的 8 件,其余报个数
function droppedText(items, f) {
  const list = (items || []).map((i) => ({ ...i, gx: Math.floor((i.pos?.x || 0) / 16), gy: Math.floor((i.pos?.y || 0) / 16) }));
  if (!list.length) return '无';
  list.sort((a, b) => Math.hypot(a.gx - f.x, a.gy - f.y) - Math.hypot(b.gx - f.x, b.gy - f.y));
  const shown = list.slice(0, 8).map((i) => `${i.name}x${i.stack}@(${i.gx},${i.gy})`).join(' · ');
  return list.length > 8 ? `${shown} 等共 ${list.length} 件（最近的 8 件）` : shown;
}

// ---------------------------------------------------------------------------
// 一键联机：调开源仓库里的 tools/mp/start-mp.ps1（1 个专用服务器 + N 个 AI 客户端，可选再开一个真人窗口）。
// 脚本自己负责找 tModLoader、给每个进程分存档目录和端口、建角色、等 AI 进世界；
// 插件只负责找到脚本、传参数、把输出整理好，并在开好后把自己切到其中一个 AI 客户端的端口。
// 脚本是 PowerShell 写的，用 Steam 版 tModLoader，只支持 Windows。
// ---------------------------------------------------------------------------
const mp = { script: '', root: '' };
const PLUGIN_DIR = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
function mpScriptPath() {
  const cands = [
    mp.script,
    process.env.AITERRA_MP_SCRIPT,
    // 插件放在开源仓库的 integrations/dsh-terrabind-tools/ 下时,脚本就在仓库的 tools/mp/
    path.resolve(PLUGIN_DIR, '..', '..', 'tools', 'mp', 'start-mp.ps1'),
    // 仓库按 README 克隆到 ModSources/AiTerra 时
    path.join(os.homedir(), 'Documents', 'My Games', 'Terraria', 'tModLoader', 'ModSources', 'AiTerra', 'tools', 'mp', 'start-mp.ps1'),
  ];
  for (const c of cands) if (c && existsSync(c)) return c;
  return null;
}
// PowerShell 单引号字符串:里面的 ' 写成 ''
const psq = (v) => `'${String(v).replace(/'/g, "''")}'`;
// pairs: [['-AiCount', 2], ['-Human', true], ['-AiNames', ['A', 'B']]]。true = 开关参数,false/null/'' 不传。
// 用 -Command 而不是 -File:-File 传不了 string[](AiNames 会变成一整个字符串)
function runMpScript(pairs, { timeoutMs = 120000, signal } = {}) {
  return new Promise((resolve) => {
    if (process.platform !== 'win32') { resolve({ ok: false, code: null, out: '一键联机脚本只支持 Windows（PowerShell + Steam 版 tModLoader）。其它系统请照仓库 MULTIPLAYER.md 手动开服务器和客户端，再用 tb_connect 连 AI 客户端的端口。' }); return; }
    const script = mpScriptPath();
    if (!script) { resolve({ ok: false, code: null, out: '找不到一键联机脚本 start-mp.ps1。插件放在 AiTerra 仓库的 integrations/dsh-terrabind-tools/ 下时会自动找到仓库里的 tools/mp/start-mp.ps1；放在别处时在插件配置写 mpScript: <脚本完整路径>，或设环境变量 AITERRA_MP_SCRIPT。' }); return; }
    const all = [...pairs];
    if (mp.root && !all.some(([k, v]) => k === '-Root' && v)) all.push(['-Root', mp.root]);
    const argText = all.map(([k, v]) => {
      if (v === true) return k;
      if (v === false || v === null || v === undefined || v === '') return '';
      if (Array.isArray(v)) return v.length ? `${k} ${v.map(psq).join(',')}` : '';
      return `${k} ${psq(v)}`;
    }).filter(Boolean).join(' ');
    const cmd = `[Console]::OutputEncoding = [Text.Encoding]::UTF8; & ${psq(script)} ${argText}`;
    let out = '';
    let done = false;
    const child = spawn('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', cmd], { windowsHide: true });
    const finish = (r) => { if (done) return; done = true; clearTimeout(timer); if (signal) signal.removeEventListener('abort', onAbort); resolve({ script, ...r }); };
    const onAbort = () => { try { child.kill(); } catch {} finish({ ok: false, code: null, aborted: true, out }); };
    const timer = setTimeout(() => { try { child.kill(); } catch {} finish({ ok: false, code: null, timeout: true, out }); }, timeoutMs);
    if (signal) { if (signal.aborted) { onAbort(); return; } signal.addEventListener('abort', onAbort, { once: true }); }
    child.stdout.on('data', (b) => { out += b.toString('utf8'); });
    child.stderr.on('data', (b) => { out += b.toString('utf8'); });
    child.on('error', (e) => finish({ ok: false, code: null, out: `${out}\n启动 PowerShell 失败：${e.message}` }));
    child.on('close', (code) => finish({ ok: code === 0, code, out }));
  });
}
// 脚本开好后写的 <Root>\mp-last.json:{World, ServerPort, Ai:[{Dir, Name, Http, Bot, Player}], Human}
function mpRootDir() {
  return mp.root || path.join(os.homedir(), 'Documents', 'My Games', 'Terraria', 'AiTerra-MP');
}
function readMpLast() {
  try {
    const f = path.join(mpRootDir(), 'mp-last.json');
    if (!existsSync(f)) return null;
    const j = JSON.parse(readFileSync(f, 'utf8').replace(/^\uFEFF/, ''));
    const ai = Array.isArray(j.Ai) ? j.Ai : (j.Ai ? [j.Ai] : []);
    return { ...j, Ai: ai };
  } catch { return null; }
}
// 输出只留最后几十行,PowerShell 的报错块(CategoryInfo 这类)去掉
function tailLines(text, n = 30) {
  const lines = String(text || '').replace(/\r/g, '').split('\n').map((l) => l.trimEnd())
    .filter((l) => l && !/^\s*(\+ |CategoryInfo|FullyQualifiedErrorId|At line:|所在位置)/.test(l));
  return (lines.length > n ? ['…', ...lines.slice(-n)] : lines).join('\n');
}
// 从启动输出里认出每个 AI 客户端的名字和 HTTP 地址
function parseMpClients(text) {
  const list = [];
  const re = /^AI(\d+) pid \d+: character '([^']*)'.*?HTTP (http:\/\/[^\s]+)/gm;
  let m;
  while ((m = re.exec(String(text || '').replace(/\r/g, '')))) list.push({ k: Number(m[1]), name: m[2], base: m[3].replace(/\/+$/, '') });
  return list;
}
// 换连接的游戏:换 BASE、清事件状态,再问一下 /team 确认那边有人在世界里
async function switchBase(base) {
  BASE = base.replace(/\/+$/, '');
  resetEventState();
  lastMateSig = '';
  lastLoadout = null;
  return probeBase();
}
async function probeBase() {
  try {
    const t = await tb('/team', null, 3000);
    const me = (t && t.me) || {};
    const f = Array.isArray(me.feet) ? me.feet : null;
    const inWorld = f && f[0] > 10 && f[1] > 10;
    const mates = Array.isArray(t && t.teammates) ? t.teammates.length : 0;
    return `${BASE}：${inWorld ? `连上了，角色「${me.name || '?'}」在 (${f[0]}, ${f[1]})` : '模组在线，但角色还没进世界（在主菜单或正在加入）'}${mates ? `，世界里还有 ${mates} 个队友` : ''}`;
  } catch (e) {
    return `${BASE}：连不上（${String((e && e.message) || e).slice(0, 120)}）。游戏没开、没进世界，或者这个端口不是开了「AI 客户端」的那个窗口`;
  }
}

export function apply(ctx, config = {}) {
  // 插件配置(cordis.patch.yml 里这个插件那一行的 config:),都可以不写,见 README
  config = config || {};
  BASE = baseFrom(config);
  if (config.humanNames) HUMAN_RE = humanRe(config.humanNames);
  ev.watch = config.push === true || /^(1|true|on|yes)$/i.test(String(process.env.AITERRA_PUSH || ''));
  if (Number.isFinite(Number(config.repeatMax)) && config.repeatMax !== undefined && config.repeatMax !== null) REPEAT_MAX = Number(config.repeatMax);
  if (typeof config.mpScript === 'string' && config.mpScript.trim()) mp.script = config.mpScript.trim();
  if (typeof config.mpRoot === 'string' && config.mpRoot.trim()) mp.root = config.mpRoot.trim();
  ev.log(`连 ${BASE}${ev.watch ? '，自动推送开' : ''}`);

  // 会话控制器:有它才能把事件推进收件箱。没有也行,事件照样附在工具结果里、tb_wait 照样能等
  try {
    ctx.inject(['sessionController'], (sctx) => {
      ev.controller = sctx.sessionController;
      ev.log('sessionController 已接上,事件可以推进会话');
    });
  } catch (e) { ev.log('接不到 sessionController：' + (e && e.message)); }

  // 系统提示里挂一段事件循环的用法。每个会话挂一次,挂过的(同名)会抛,吞掉
  // 顺带听收件箱:tb_wait 等着的时候用户发来新消息,要能马上把等待打断(见 inboxWakers)
  const inboxHooked = new WeakSet();
  // 工具手册(插件目录的 MANUAL.md)默认放进系统提示词;配置 manual: false 不放(比如你已经把它写进自己的 AGENTS.md)
  let manualText = '';
  if (config.manual !== false) {
    try { manualText = readFileSync(path.join(PLUGIN_DIR, 'MANUAL.md'), 'utf8').trim(); } catch (e) { ev.log('读不到 MANUAL.md，手册不进系统提示词：' + (e && e.message)); }
  }
  try {
    ctx.inject(['agents', 'systemPrompt'], (actx) => {
      const mount = (agent) => {
        try {
          agent.ctx.systemPrompt.section({ name: 'terrablind-event-loop', order: LOOP_RULES_ORDER, text: LOOP_RULES });
        } catch { /* 已挂过 */ }
        if (manualText) {
          try { agent.ctx.systemPrompt.section({ name: 'terrablind-manual', order: LOOP_RULES_ORDER + 1, text: manualText }); } catch { /* 已挂过 */ }
        }
        try {
          if (!inboxHooked.has(agent) && agent.ctx && typeof agent.ctx.on === 'function') {
            inboxHooked.add(agent);
            agent.ctx.on('agent/inbox/inserted', (payload) => onInbox(agent.id || (agent.session && agent.session.id), payload));
          }
        } catch { /* 宿主没有这个事件就算了,tb_wait 照旧等满 */ }
      };
      try { for (const a of actx.agents.list() || []) mount(a); } catch {}
      try { actx.on('agent/created', (payload) => { if (payload && payload.agent) mount(payload.agent); }); } catch {}
    });
  } catch (e) { ev.log('系统提示段挂不上：' + (e && e.message)); }

  try { ctx.effect(() => () => { ev.disposed = true; }); } catch {}
  pusher().catch((e) => ev.log('pusher 退出：' + (e && e.message)));

  ctx.inject(['tools'], (tctx) => {
    try { tctx.tools.guard(repeatGuard); } catch (e) { ev.log('重复调用守卫挂不上：' + (e && e.message)); }
    // ---- 事件循环三件:等、看、开关 ----
    // 等点名的宏任务时,隔一阵读一次它的 /<任务>_status:超时返回带一行进度(心跳),
    // 两次心跳数字没动就说可能卡了;状态接口说已经结束、却没收到 task_done(事件被挤掉)就直接返回。
    // 长任务几分钟没消息时分不清是活着还是卡了;有条进度心跳就能一边等一边判断要不要停掉重发
    const lastProgress = new Map();   // 任务 → {sig, since}:这组数字从什么时候起就没变过
    const PROGRESS_POLL_MS = Number(process.env.TB_PROGRESS_POLL_MS) || 30000;   // 环境变量只给离线测试用
    const STUCK_MS = Number(process.env.TB_STUCK_MS) || 60000;                    // 这么久数字一点没动才算可能卡了
    async function progressOf(task) {
      let s;
      try { s = await tb(`/${task}_status`, null, 4000); } catch { return null; }
      if (!s || typeof s !== 'object' || s._raw !== undefined) return null;
      const site = s.site || {};
      const pct = s.progress_pct ?? site.progress_pct;
      const phase = s.phase_cn || s.phase || '';
      const nums = [];
      const num = (k, label) => { if (typeof s[k] === 'number' && s[k] > 0) nums.push(`${label} ${s[k]}`); };
      num('placed', '已放'); num('dug', '挖了'); num('finished', '完成'); num('left', '还剩'); num('skipped', '跳过');
      num('ropes', '绳'); num('torches', '火把'); num('deaths', '死了');
      if (Array.isArray(s.sold) && s.sold.length) nums.push(`卖了 ${s.sold.length} 样`);
      if (s.gained_text && s.gained_text !== '0铜') nums.push(`进账 ${s.gained_text}`);
      if (typeof s.seconds === 'number' && s.seconds > 0) nums.push(`用时 ${s.seconds} 秒`);
      const running = s.running === true || s.outcome === 'running';
      // 有些任务(开宝箱、钓鱼)没有 placed/dug 这类计数字段,只看计数的话签名永远不变,会误报「几千秒一点没动」。
      // 所以拿整份状态(去掉只会自己涨的计时字段)当签名,任何字段变了就算有进展;
      // 两次查之间隔太久(不是同一段等待里连着查的)就从这次重新算
      const sigObj = { ...s };
      for (const k of ['seconds', 'elapsed', 'elapsed_s', 'age_s', 'time', 'tick', 'stall_s', 'idle_s', 'minutes', 'left_s']) delete sigObj[k];
      const sig = JSON.stringify(sigObj);
      const now = Date.now();
      let prev = lastProgress.get(task);
      if (!prev || prev.sig !== sig || now - prev.seen > PROGRESS_POLL_MS * 2 + 10000) lastProgress.set(task, prev = { sig, since: now, seen: now });
      prev.seen = now;
      const still = now - prev.since;
      const log = Array.isArray(s.log) && s.log.length ? `；最后一条日志：${String(s.log[s.log.length - 1]).slice(0, 60)}` : '';
      const head = running ? `${task} 还在跑` : `${task} 状态接口说已经 ${s.outcome || '停了'}${s.reason ? `（${String(s.reason).slice(0, 60)}）` : ''}`;
      const stuck = running && still >= STUCK_MS ? `。**已经 ${Math.round(still / 1000)} 秒一点没动**，可能卡住了：看日志或 tb_observe，必要时停掉重发` : '';
      return { running, text: `${head}${pct !== undefined ? `，进度 ${pct}%` : ''}${phase ? `，${phase}` : ''}${nums.length ? `，${nums.join('、')}` : ''}${log}${stuck}` };
    }

    tctx.tools.register(defineTool({
      name: 'tb_wait',
      description: '【boss 战用 types=boss_end：一直等到这场 boss 打完/跑了（boss_fight_end）才回，seconds 默认也是最多 300，一场 boss 一两次就够；期间只有你自己死了、真人玩家在游戏里说话、用户发新消息会提前叫醒，队友血低、boss 换位、保命反射、护士回城这些都折进摘要】等游戏里下一件值得处理的事：任务结束、导航到达或失败、死亡、Boss 出现或消失、血低、背包满、天黑、NPC 入住、游戏停了一分钟以上又回来…；来怪、掉血、捡东西、战斗日志、任务内部的小步骤不会叫醒你，只汇总带回。发出 noWait=true 的动作后用它等结果，代替任何 Start-Sleep 轮询。没等到最多等 seconds 秒（默认 60，最多 120；types 写了 boss_end 或任务名时最多 300）。游戏暂停或失焦时立刻返回并说明，别继续等。types 可选，逗号分隔，写事件类型（task_done、nav_done、died…）或任务名（arena_build、gem_farm、harvest…，等那个任务结束）；只有这些到了才返回，但死亡、Boss 出现/打完/消失、血低、危险、游戏里有人说话总会提前打断，用户发来新消息也会马上打断。写了任务名时，到时间还没结束会带一行进度（百分比、阶段、已放/已挖、最后一条日志），一分钟以上没进展会提醒可能卡了。一般用 60~90，最多 120。期间别的事件折成摘要一并带回（捡东西只列稀有的、钱合成一个数；来怪、掉血不多时各一行；战斗日志不列，要看用 tb_combat_log；full=true 给全量摘要）。同一个只读/等待工具连着调 3 次后第 4 次会被拒，先换个动作（tb_grid、tb_nav、在游戏里说句话…）。',
      parameters: {
        // 写死 integer 时模型偶尔发成 '45' 或 45.0 被宿主拦下,只能重发。数字、数字字符串都认,下面取整
        seconds: { oneOf: [{ type: 'number' }, { type: 'string' }], description: '最多等多少秒，默认 60，最多 120；types=boss_end 时默认 300；写了任务名时最多 300' },
        types: { type: 'string', description: '只等这些事件类型或任务名，逗号分隔，可选，例如 nav_done、arena_build；boss 战写 boss_end（打完/跑了才回）' },
        full: { type: 'boolean', description: '期间事件给全量摘要（捡到的杂物、战斗日志计数、来怪/掉血明细），默认 false' },
      },
      timeoutMs: 330000,
      output: TEXT_OUT,
      async execute(args, exec) {
        if (exec && exec.agent && exec.agent.id) ev.sessionId = exec.agent.id;
        try { await ensureCursor(); }
        catch (e) { return TEXT(`游戏接口连不上（${BASE}，${String((e && e.message) || e).slice(0, 80)}）。游戏开着、进了世界才有事件可等`); }
        const want = new Set(String(args.types || '').split(',').map((s) => s.trim()).filter(Boolean));
        // boss 战里 tb_wait 每次几秒就被「队友血低 / boss 换位 / 保命反射」叫醒,连发十来次回包几乎一样,输出容易退化。
        // types=boss_end:一直等到这场打完(boss_fight_end)才回,上限 300 秒,这些都折进摘要
        const bossEnd = want.has('boss_end') || want.has('boss');
        if (bossEnd) { want.delete('boss_end'); want.delete('boss'); }
        const longOk = bossEnd || [...want].some((k) => MACRO_TASKS.has(k));
        const secs = Math.round(Number(args.seconds ?? (bossEnd ? 300 : 60)));
        const total = Math.min(Math.max(Number.isFinite(secs) ? secs : 60, 1), longOk ? 300 : 120) * 1000;
        const deadline = Date.now() + total;
        const fullEv = args.full === true || args.full === 'true';
        // tb_wait 只是等事件,不会停人。地下狩猎/护卫/没停的导航这些后台的东西照样带着人走,
        // 返回里写清「等的这段时间人从哪走到哪、后台在跑什么」,别以为自己站着在等
        let pos0 = null;
        try { pos0 = feetOf(await tb('/state', null, 4000)); } catch {}
        // 等待期间每 10 秒记一次 /team 的 doing(模组侧 doing 里寻路写明「为 home_stash…」),
        // 加上期间事件里开始/结束过的任务名,返回时全列出来:只看返回那一刻的话,看不出是谁把人带走的
        const collected = [];
        const seenDoing = new Map();   // 规整后的 doing 片段 → 最后一次看到的时间
        const seenTasks = new Set();
        let lastSample = 0;
        const normDoing = (d) => String(d || '').split(/;\s*/).map((s) => {
          const nav = s.match(/^寻路→\([^)]*\)(\([^)]*\))?/);
          if (nav) return nav[1] ? `寻路${nav[1]}` : '寻路';
          return s.startsWith('寻路 ') ? '寻路' : s.trim();
        }).filter((s) => s && s !== '闲着');
        const sampleDoing = async (force = false) => {
          if (!force && Date.now() - lastSample < 10000) return '';
          lastSample = Date.now();
          try {
            const t = await tb('/team', null, 3000);
            const d = String((t && t.me && t.me.doing) || '');
            for (const s of normDoing(d)) { seenDoing.delete(s); seenDoing.set(s, Date.now()); }
            return d;
          } catch { return ''; }
        };
        const doing0 = await sampleDoing(true);
        let bossSeen = /Boss .+在场/.test(doing0);
        let bossGrace = 0;   // 打死公告 / 最后一只 boss_gone 到了:再等几秒 boss_fight_end,一起带回
        const whereW = async () => {
          let note = '';
          try {
            const st = await tb('/state', null, 4000);
            const f = feetOf(st);
            const moved = pos0 ? Math.max(Math.abs(f.x - pos0.x), Math.abs(f.y - pos0.y)) : 0;
            const doing = await sampleDoing(true);
            for (const e of collected) if ((e.type === 'task_started' || e.type === 'task_done') && e.data && e.data.task) seenTasks.add(String(e.data.task));
            const bgAll = [...seenDoing.keys()].slice(-6).join(' | ');
            const tasksTxt = seenTasks.size ? `；期间开始/结束过的任务：${[...seenTasks].join('、')}` : '';
            // 位移提示只报 >20 格的;boss 战里是走位,不报;「tb_wait 不会停人…」那句 10 分钟只说一次
            const inBoss = /Boss .+在场/.test(doing);
            // 这段里自己发的导航到了/失败了:人是自己那趟导航带走的,不算「人自己走了」
            const ownNav = collected.some((e) => e._pend && e.type === 'nav_done');
            if (moved > 20 && !inBoss && !ownNav) {
              const advise = Date.now() - moveAdviceAt > 600000;
              if (advise) moveAdviceAt = Date.now();
              note = `**等的时候人自己从 (${pos0.x}, ${pos0.y}) 走到了 (${f.x}, ${f.y})**——${bgAll ? `后台：${bgAll}` : '没看到后台任务（多半是之前发的导航还在走）'}${tasksTxt}${advise ? '。tb_wait 不会停人，要原地等先 tb_halt（狩猎用 tb_call path=/hunt body={"on":false} 关）' : ''}\n`;
            }
            else if (normDoing(doing).length) note = `（后台：${doing}${tasksTxt}）\n`;
            else if (tasksTxt) note = `（${tasksTxt.slice(1)}）\n`;
          } catch {}
          return note + await whereNow();
        };
        // 刚发的任务在上一个工具返回前就做完了(结束事件已经附在那个结果里),模型没注意又来等:
        // 30 秒内又来 tb_wait:不等,直接说它已经结束了
        const lo = ev.lastOwnDone;
        if (lo && !lo.told && Date.now() - lo.t < 30000 && !ev.pending.size && !ev.navPending) {
          lo.told = true;
          return TEXT(`**你发的 ${lo.task} 已经结束了（${hhmmss(lo.t)}）：${lo.outcome}${lo.reason ? `（${String(lo.reason).slice(0, 120)}）` : ''}**，不用再等，${OK_OUTCOMES.has(lo.outcome) ? '接着做下一步' : '看原因决定重试还是换办法'}
${await whereW()}`);
        }
        // 等到了没有:内部步骤只有点名任务名才算;task_done / nav_done 只认顶层的;紧急的总算
        const hit = (e) => {
          const d = e.data || {};
          if (bossEnd) {
            if (e.type === 'boss_spawned') bossSeen = true;
            if (e.type === 'boss_fight_end') return true;
            if ((e.type === 'boss_defeated' || (e.type === 'boss_gone' && !d.others_left)) && !bossGrace) bossGrace = Date.now() + 6000;
            if (e.type === 'died' || e.type === 'boss_dawn_risk') return true;
            if (e.type === 'player_chat') return HUMAN_RE ? HUMAN_RE.test(String(d.from || '')) : true;
            if ((e.type === 'task_done' || e.type === 'nav_done') && e._pend && !e._kind?.startsWith('inner')) return true;
            if (e.type === 'task_done' && want.has(String(d.task || ''))) return true;
            return want.has(e.type) && !STEER_TYPES.has(e.type);
          }
          if (STEER_TYPES.has(e.type)) return true;
          if (e.type === 'task_done' && want.has(String(d.task || ''))) return true;
          // 自己发出的任务结束、自己发的导航到没到,
          // 不管 types 写的是什么都叫醒(内部步骤不算:它们不在 pending 里)
          if ((e.type === 'task_done' || e.type === 'nav_done') && e._pend) return true;
          if (e._kind === 'step' || e._kind === 'inner' || e._kind === 'start') return false;
          if (!want.size) return !isNoise(e);
          return want.has(e.type);
        };
        // (collected 挪到前面声明了,whereW 要用)
        const evText = () => (collected.length ? fmtEvents(collected, EVENTS_BUDGET, { full: fullEv }) : '');
        const bossHead = () => (bossEnd ? `（boss_end：${bossSeen ? '' : '开始时和期间都没看到 boss 在场；'}等了 ${Math.round((Date.now() - (deadline - total)) / 1000)} 秒）\n` : '');
        // 点了名的宏任务(arena_build、gem_farm…),加上自己发出、还没结束的宏任务:隔 30 秒查一次状态接口。
        // 结束事件丢了、或老版本模组不推时,状态接口说停了就马上返回,不干等满
        const tasks = [...new Set([...want, ...ev.pending])].filter((k) => MACRO_TASKS.has(k) && k !== 'hell_help').slice(0, 3);
        // 第一次 1 秒后就查:结束事件可能在 tb_wait 开始前已经被推送或别的工具取走,
        // 只靠事件就要干等满;状态接口说已经停了就马上返回
        let nextPoll = Date.now() + 1000;
        // 用户发来新消息 → 打断等待(不然要等到 tb_wait 自己到时间才看得到)
        const agentId = exec && exec.agent && exec.agent.id;
        const waitCtl = new AbortController();
        let woke = null;
        const waker = (why) => { if (!woke) { woke = why; waitCtl.abort(); } };
        const onCancel = () => waitCtl.abort();
        if (exec && exec.signal) { if (exec.signal.aborted) waitCtl.abort(); else exec.signal.addEventListener('abort', onCancel, { once: true }); }
        if (agentId) { if (!inboxWakers.has(agentId)) inboxWakers.set(agentId, new Set()); inboxWakers.get(agentId).add(waker); }
        const wokeText = async () => `**${woke}，先停下等待去处理**${tasks.length ? `（${tasks.join('、')} 还在后台跑，处理完再 tb_wait 接着等）` : ''}${collected.length ? '\n' + evText() : ''}\n${await whereW()}`;
        // 等的时候也算「有工具在跑」:不然 pusher 会跟这里抢同一段事件、重复推送
        ev.inflight++;
        try {
          while (true) {
            const left = deadline - Date.now();
            if (left <= 0) break;
            if (woke) return TEXT(await wokeText());
            if (bossEnd && bossGrace && Date.now() >= bossGrace) return TEXT(`${bossHead()}**boss 打死了/走了，没等到整场总结（boss_fight_end）**\n${evText()}\n${await whereW()}`);
            if (bossEnd && !bossSeen && Date.now() - (deadline - total) > 30000) return TEXT(`${bossHead()}**30 秒没看到 boss，不在 boss 战里就别用 boss_end 干等**${collected.length ? '\n' + evText() : ''}\n${await whereW()}`);
            await sampleDoing();   // 每 10 秒记一次 /team doing(谁在带人走)
            if (tasks.length && Date.now() >= nextPoll) {
              nextPoll = Date.now() + PROGRESS_POLL_MS;
              for (const task of tasks) {
                const p = await progressOf(task);
                if (p && !p.running) {
                  ev.pending.delete(task);
                  return TEXT(`**没收到 ${task} 的结束事件，但${p.text.slice(task.length + 1)}**（事件可能被挤掉了，按状态接口为准）\n${evText()}\n${await whereW()}`);
                }
              }
            }
            if (exec && exec.signal && exec.signal.aborted) return TEXT(`等待已取消。${collected.length ? '\n' + evText() : ''}`);
            let r;
            let slice = tasks.length ? Math.min(left, 10000, Math.max(nextPoll - Date.now(), 1000)) : Math.min(left, 10000);
            if (bossGrace) slice = Math.max(500, Math.min(slice, bossGrace - Date.now()));
            try { r = await fetchEvents({ since: ev.cursor, timeoutMs: slice, limit: PAGE, signal: waitCtl.signal }); }
            catch (e) {
              if (woke) return TEXT(await wokeText());
              if (exec && exec.signal && exec.signal.aborted) return TEXT(`等待已取消。${collected.length ? '\n' + evText() : ''}`);
              return TEXT(`等事件时游戏接口断了（${String((e && e.message) || e).slice(0, 80)}）。${collected.length ? '\n' + evText() : ''}`);
            }
            const list = annotate(withGap(ev.cursor, r.events || []));
            if (typeof r.next === 'number' && r.next > ev.cursor) ev.cursor = r.next;
            notePending(list);
            collected.push(...list);
            const got = list.find(hit);
            if (got) {
              const early = want.size && STEER_TYPES.has(got.type) && !want.has(got.type) ? '**等的那个还没到，先被这件事打断了：**\n' : '';
              // 自己发的任务结束了:第一行就说清是哪件、结果怎样(做完了就接着做下一步,别再原地等)
              const gd = got.data || {};
              const own = got._pend && got.type === 'task_done'
                ? `**你发的 ${gd.task} 结束了：${gd.outcome}${gd.reason ? `（${String(gd.reason).slice(0, 120)}）` : ''}**${OK_OUTCOMES.has(gd.outcome) ? '，接着做下一步' : '，看原因决定重试还是换办法'}\n`
                : got._pend && got.type === 'nav_done'
                  ? `**你发的导航结束了：${gd.done ? '到了' : `没到（${gd.result || gd.reason || '?'}）`}**\n` : '';
              const bossDone = bossEnd && got.type === 'boss_fight_end' ? '**这场 boss 战结束了**\n' : '';
              return TEXT(`${bossHead()}${bossDone}${own}${early}${evText()}\n${await whereW()}`);
            }
            // 寻路规划这类重活一帧能卡 1~4 秒,主线程停一会儿不等于暂停,误报「游戏没在跑」会让模型白白停下。
            // 要主线程停 ≥5 秒,并且隔 1.5 秒再问一次还停着,才算真暂停
            if (r.paused && (r.since_tick_ms || 0) >= 5000) {
              let still = true;
              try {
                await new Promise((res) => setTimeout(res, 1500));
                const r2 = await fetchEvents({ limit: 1, signal: waitCtl.signal });
                still = !!r2.paused && (r2.since_tick_ms || 0) >= 5000;
              } catch (e) { if (woke) return TEXT(await wokeText()); }
              if (still) return TEXT(`游戏没在跑（主线程 ${Math.round((r.since_tick_ms || 0) / 1000)} 秒没动，大概率暂停或失焦），等也白等，切回游戏窗口再试。${collected.length ? '\n' + evText() : ''}\n${await whereW()}`);
            }
          }
        } finally {
          ev.inflight--;
          if (agentId && inboxWakers.has(agentId)) inboxWakers.get(agentId).delete(waker);
          if (exec && exec.signal) exec.signal.removeEventListener('abort', onCancel);
        }
        // 心跳:等的任务还没结束,报一行进度
        const beats = [];
        for (const task of tasks) {
          const p = await progressOf(task);
          if (p && !p.running) { ev.pending.delete(task); return TEXT(`**没收到 ${task} 的结束事件，但${p.text.slice(task.length + 1)}**（事件可能被挤掉了，按状态接口为准）\n${evText()}\n${await whereW()}`); }
          if (p) beats.push(`进度：${p.text}`);
        }
        return TEXT(`${bossHead()}${Math.round(total / 1000)} 秒内没有${bossEnd ? ' boss 战结束' : want.size ? '等的那类' : '值得处理的'}事件。${beats.length ? '\n' + beats.join('\n') : ''}${collected.length ? '\n期间其它事件：\n' + evText() : ''}\n${await whereW()}`);
      },
    }));

    tctx.tools.register(defineTool({
      name: 'tb_events',
      description: '看自上次以来游戏里发生了什么（不等、不动人）。每个 tb_* 结果末尾已经自带期间事件，所以一般只在想单独看一眼时用。',
      parameters: {},
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args, exec) {
        if (exec && exec.agent && exec.agent.id) ev.sessionId = exec.agent.id;
        const list = await drainEvents(exec && exec.signal);
        return TEXT((list.length && fmtEvents(list)) || '没有新事件');
      },
    }));

    tctx.tools.register(defineTool({
      name: 'tb_watch',
      description: '开关事件自动推送（默认关，on=true 打开；也可以在插件配置里写 push: true）。关着时用 tb_wait 等事件。开着时，你空下来的间隙里重要事件（你用 noWait 发出的动作结束、你发的导航到达/失败、死亡、Boss、背包满、天黑、卡住、游戏暂停超过一分钟后回来）会作为「[AiTerra 事件 · 自动推送]」消息送到当前会话；你正在忙时一般事件先攒着，死亡/Boss/血低会插话进来。动作内部的小步骤（每棵树、每段路）和闲时自动行为不叫醒你，只附在下次结果里。不给 on 只看状态。',
      parameters: {
        on: { type: 'boolean', description: 'true 开，false 关，可选' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args, exec) {
        if (exec && exec.agent && exec.agent.id) ev.sessionId = exec.agent.id;
        if (typeof args.on === 'boolean') ev.watch = args.on;
        else if (args.on === 'true' || args.on === 'false') ev.watch = args.on === 'true';
        return TEXT(`事件推送 ${ev.watch ? '开' : '关'}；${ev.controller ? '会话通道正常' : '宿主没给会话控制器，推不了，只能用 tb_wait'}；推给会话 ${ev.sessionId || '（还没有）'}；事件游标 ${ev.cursor ?? '未对表'}；等结束的动作 ${[...ev.pending].join('、') || '无'}${ev.navPending ? '、导航' : ''}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_observe',
      description: '读取当前玩家状态。默认短版：生命、魔力、脚所在格、群系、时间、手持、热键栏（带格子号）、背包空几格、背包里的关键物品（魂、锭、钥匙、宝藏袋、召唤物、治疗药…带格子号）、地上的稀有掉落。full=true 给全量（穿戴、背包每一格、地上每件、重生点、最近喝药）。脚所在格可以直接填给 tb_nav。',
      parameters: {
        full: { type: 'boolean', description: 'true 给全量（背包每格、穿戴、地上每件掉落），默认 false 短版' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const st = await tb('/state');
        return TEXT(args && (args.full === true || args.full === 'true') ? summarize(st) : summarizeShort(st));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_grid',
      description: '看周围。默认一行：脚所在格、附近敌人几只、最近几只的距离和方位（上下左右）、血量。full=true 才给 41×41 格地形字符画（. 空气 # 实心 w 墙 T 树 = 平台 ~ 水 O 矿物 ! 陷阱），规划路线、找矿物时用。站在一格上时，脚在它上面一行，gy 填脚那一行。',
      parameters: {
        full: { type: 'boolean', description: 'true 给 41×41 地形字符画，默认 false 只给一行敌人概况' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const [g, st] = await Promise.all([tb('/perception_grid', null, 8000), tb('/state', null, 8000)]);
        const f = feetOf(st);
        if (!(args && (args.full === true || args.full === 'true'))) return TEXT(gridLine(g, f));
        const head = [
          `脚所在格 (${f.x}, ${f.y})  附近敌人 ${(g.npcs || []).length}`,
          `地图左上角是 (${g.originX}, ${g.originY})：第 r 行第 c 个字符（都从 0 数）就是格 (${g.originX}+c, ${g.originY}+r)`,
        ].join('\n');
        const rows = (g.grid || []).join('\n');
        const npcs = (g.npcs || []).slice(0, 8)
          .map((n) => `  ${n.typeName} hp ${n.life}/${n.lifeMax} @ (${n.tileX},${n.tileY})`).join('\n');
        return TEXT([head, rows, npcs].filter(Boolean).join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_map',
      description: '读取任意矩形区域的地形（ASCII），不依赖玩家位置。x0,y0 是左上角格；w/h 默认 64；step 是降采样倍数，默认 1。单次输出最多 4096 格，超了会返回 required_step，照它改就行。探矿、看洞穴走向、规划远路用这个。',
      parameters: {
        x0: { type: 'integer', required: true, description: '左上角 x' },
        y0: { type: 'integer', required: true, description: '左上角 y' },
        w: { type: 'integer', description: '宽，默认 64' },
        h: { type: 'integer', description: '高，默认 64' },
        step: { type: 'integer', description: '降采样倍数，默认 1' },
      },
      timeoutMs: 20000,
      output: TEXT_OUT,
      async execute(args) {
        const body = {
          x0: args.x0,
          y0: args.y0,
          w: args.w ?? 64,
          h: args.h ?? 64,
          step: args.step ?? 1,
        };
        try {
          const r = await tb('/map_rect', body, 15000);
          const head = `区域 (${r.x0}, ${r.y0}) ${r.w}x${r.h} step=${r.step} → ${r.out_w}x${r.out_h}`;
          return TEXT([head, ...(r.rows || [])].join('\n'));
        } catch (e) {
          return TEXT(`读取失败：${e.message}（单次最多 4096 格，覆盖最多 262144 格）`);
        }
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_find',
      description: '搜索宝箱、生命水晶和墓碑，默认以玩家为中心 200 格。返回去重坐标、距离、方向、箱子类型（木箱/金箱）、是否上锁/陷阱箱，按距离排序。只读，不移动、不开箱、不挖。想找资源、找水晶、找宝箱时先用这个。',
      parameters: {
        radius: { type: 'integer', description: '搜索半径（格），0-255，默认 200' },
        kind: { type: 'string', description: 'all / chest / life_crystal / tombstone / orb，默认 all，orb 是暗影珠和猩红之心' },
        limit: { type: 'integer', description: '每页数量 1-64，默认 32' },
        offset: { type: 'integer', description: '跳过前多少个，翻页用，默认 0' },
        cx: { type: 'integer', description: '可选的搜索中心 x（要和 cy 一起给）' },
        cy: { type: 'integer', description: '可选的搜索中心 y（要和 cx 一起给）' },
      },
      timeoutMs: 20000,
      output: TEXT_OUT,
      async execute(args) {
        const body = {};
        for (const k of ['radius', 'kind', 'limit', 'offset', 'cx', 'cy']) {
          if (args[k] !== undefined && args[k] !== null) body[k] = args[k];
        }
        try {
          const r = await tb('/find', body, 15000);
          const head = `中心 (${r.center?.x}, ${r.center?.y}) 半径 ${r.radius} 共 ${r.total} 个，本页 ${r.count} 个${r.has_more ? '（还有下一页，offset=' + (r.offset + r.count) + '）' : ''}`;
          const lines = (r.results || []).map((it) => {
            const extra = it.kind === 'chest'
              ? ` ${it.name || ''}${it.locked ? ' 已上锁' : ''}${it.trapped ? ' 陷阱箱' : ''}`
              : it.kind === 'life_crystal' ? ' 生命水晶' : ` ${it.name || '墓碑'}`;
            return `  (${it.x}, ${it.y})${extra} 距离 ${it.dist} ${it.direction_text || ''}`;
          });
          return TEXT([head, ...lines].join('\n'));
        } catch (e) {
          return TEXT(`搜索失败：${e.message}（半径上限 255，超大范围要换中心分片）`);
        }
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_nav',
      description: '让角色走到世界格 (gx, gy)，gy 是脚所在行。AiTerra 会自己跳、挖、搭方块，路上自动还手。平时路线离水至少 1 格、不下水，目标在水里时停在最近的岸上；**下水模式**（tb_call path=/nav_caps body={"water":true}）打开后所有导航都不避水、目标在水里也直接去（戴海神贝壳/月亮贝壳在水里不掉气，没戴深水会被氧气保护拉回来）；**岩浆模式**（{"lava":true}）打开后所有导航都不避岩浆（没免疫照样烫，记得黑曜石皮）。两个默认关，用完关掉。直接给最终目标，不用一小段一小段走。最多等 20 秒：到了或失败就带结果返回；没到就继续在后台走，到了会推送 nav_done（游戏暂停会提前返回，点停止可以立刻取消），返回时带当前位置。远路优先传 noWait=true：发出就返回，到了或失败会有 nav_done 事件自动推送过来，也可以 tb_wait 等它、tb_nav_status 看进度；期间可以干别的。失败看 reason：water_blocked 是只有下水才到得了，oxygen 是水里待不住要换路，died 是死了要重发，stopped 是被叫停。',
      parameters: {
        gx: { type: 'integer', required: true, description: '目标格 x' },
        gy: { type: 'integer', required: true, description: '目标格 y，脚所在行' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，不等走完。默认 false' },
        noDig: { type: 'boolean', description: 'true 时这趟绝不挖方块，只走现成的路和搭方块，挖才过得去就报 no_route。默认 false' },
      },
      timeoutMs: NAV_GO_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return TEXT(await navTo(args.gx, args.gy, { ...args, signal: exec.signal }));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_poi',
      description: '兴趣点：把世界里的地方记下来，以后按名字直接去，不用记坐标。点存在世界存档里，重开游戏还在。action 五选一。list 看全部点，带坐标和离人多远；自动就有的：出生点、床、地牢、微光、每座渔场（渔场1、渔场2…）、房屋、储物室，不用录。add 录入一个点，不给坐标就记脚下这格，刷怪塔、矿洞、风景这类自己起名字，kind 填分类，同名就是改。go 按名字走过去，和 tb_nav 一样会跳、挖、搭，name 可以只写几个字或分类，比如"渔场"，匹配到多个就去离人最近的。find 全图找一种地方：祭坛、暗影珠、生命水晶、地狱熔炉、蜂王幼虫、世纪之花、神庙，或原版方块英文名，会按真实路程（挖几格走几格）取现在最快到的一处，要算几秒；丛林、雪原、沙漠、腐化、猩红、神圣这类群系按原版判定取离人最近、能站的一处（不会挑空岛）。find 同时给 name 就直接录下来，比如 what=祭坛 name=最快祭坛。remove 删录入的点，自动的删不掉，录一个同名的就能换位置。',
      parameters: {
        action: { type: 'string', required: true, description: 'list、add、go、find、remove 之一' },
        name: { type: 'string', description: '点的名字。add、go、remove 必填；find 给了就录下来' },
        what: { type: 'string', description: 'find 用：找什么' },
        kind: { type: 'string', description: 'add、find 用的分类，比如 刷怪塔、地形；list 时只看这一类' },
        note: { type: 'string', description: 'add、find 用的备注' },
        x: { type: 'integer', description: 'add 用，可选，默认脚所在格' },
        y: { type: 'integer', description: 'add 用，可选，脚所在行' },
        noWait: { type: 'boolean', description: 'go 用，和 tb_nav 相同' },
        noDig: { type: 'boolean', description: 'go 用，和 tb_nav 相同' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const { action, name } = args;
        if (action === 'list') {
          const r = await tb('/poi', { kind: args.kind ?? '' });
          const lines = (r.points || []).sort((a, b) => a.dist - b.dist).map((a) =>
            `${a.name}${a.kind ? ` [${a.kind}]` : ''} (${a.x}, ${a.y}) 离人 ${a.dist} 格${a.auto ? '' : ' 录入'}${a.note ? `，${a.note}` : ''}`);
          return TEXT(lines.join('\n') || '没有兴趣点');
        }
        if (action === 'add') {
          if (!name) return TEXT('兴趣点：add 要给 name');
          const r = await tb('/poi_add', { name, kind: args.kind ?? '', note: args.note ?? '', ...(args.x != null ? { x: args.x } : {}), ...(args.y != null ? { y: args.y } : {}) });
          return TEXT(r.ok ? `兴趣点：${r.replaced ? '已改' : '已录入'} ${name} (${r.x}, ${r.y})` : `兴趣点：没录上（${r.error}）`);
        }
        if (action === 'remove') {
          if (!name) return TEXT('兴趣点：remove 要给 name');
          const r = await tb('/poi_remove', { name });
          return TEXT(r.ok ? `兴趣点：已删除 ${name}` : `兴趣点：${name} 不是录入的点，删不掉`);
        }
        if (action === 'go') {
          if (!name) return TEXT('兴趣点：go 要给 name');
          const r = await tb('/poi_get', { name });
          if (!r.found) return TEXT(`兴趣点：没有叫 ${name} 的点，用 action=list 看全部，或 action=find 全图找`);
          const a = r.point;
          const head = `兴趣点：去 ${a.name}${r.matched > 1 ? `（匹配到 ${r.matched} 个，这个最近）` : ''}${a.note ? `，${a.note}` : ''}`;
          return TEXT(`${head}\n${await navTo(a.x, a.y, { ...args, signal: exec.signal })}`);
        }
        if (action === 'find') {
          if (!args.what) return TEXT('兴趣点：find 要给 what');
          // 群系（丛林、雪原……）先走 /find {"biome"}（BiomeMap，按原版判定、跳过空岛）。
          // 老的 /poi_find 找群系走 /find_biome，只挑横向最近、头顶露天的格，容易把人带上同群系的空岛。
          // 新接口不认这个词（祭坛、暗影珠、方块名）才退回 /poi_find。
          // 不认的词回 HTTP 400(unknown_biome) → tb 抛错 → 退回老接口;群系图还没算好回 503,重算一次再问
          let bm = null;
          try { bm = await tb('/find', { biome: args.what, limit: 1 }, 20000); }
          catch (e) {
            bm = null;
            if (/HTTP 503/.test(String(e.message))) {
              try { await tb('/biome_map', { op: 'auto' }, 30000); bm = await tb('/find', { biome: args.what, limit: 1 }, 20000); } catch { bm = null; }
            }
          }
          if (bm && bm.ok && bm.count === 0) {
            // 刚进联机世界一两秒内群系图还没随全图同步算好，会回 count:0，重算一次再找
            try { await tb('/biome_map', { op: 'auto' }, 30000); bm = await tb('/find', { biome: args.what, limit: 1 }, 20000); } catch { /* 用第一次的结果 */ }
          }
          if (bm && bm.ok) {
            const p = (bm.results || [])[0];
            if (!p) return TEXT(`兴趣点：全图没找到 ${args.what}（${bm.note ?? ''}）`);
            if (name) await tb('/poi_add', { name, kind: args.kind || args.what, note: args.note ?? '', x: p.x, y: p.y });
            return TEXT(`兴趣点：${args.what} 在 (${p.x}, ${p.y})，离人 ${p.dist} 格，往${p.dir}${p.standable ? '' : '（附近找不到落脚点，这一格可能在石头里）'}；你现在在 ${bm.here || '?'}${name ? `，已录入 ${name}` : '，要记下来就给 name 再找一次或用 add'}`);
          }
          const r = await tb('/poi_find', { what: args.what, name: name ?? '', kind: args.kind ?? '', note: args.note ?? '' }, 60000);
          if (!r.found) return TEXT(`兴趣点：没找到 ${args.what}（${r.error ?? '这世界没有'}）`);
          const how = r.dig == null ? '离人最近的地表入口'
            : r.routed ? `比了 ${r.compared} 处，这处最快，一路挖 ${r.dig} 格走 ${r.walk} 格` : '这几处都算不出路线，这是直线最近的';
          return TEXT(`兴趣点：${args.what} 在 (${r.x}, ${r.y})，${how}${name ? `，已录入 ${name}` : '，要记下来就给 name 再找一次或用 add'}`);
        }
        return TEXT(`兴趣点：不认识的 action ${action}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_nav_status',
      description: '查导航走到哪了，不动角色。state 是 running（还在走，上岸换气时也算）、arrived（到了）或 failed（没走完，带 reason 和 detail）。配合 tb_nav 的 noWait 用。',
      parameters: {},
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute() {
        const [d, st, job] = await Promise.all([
          tb('/nav_recede_done', null, 5000), tb('/state', null, 5000), tb('/nav2/status', null, 5000),
        ]);
        const f = feetOf(st);
        const state = d.status === 'running' ? 'running' : d.done ? 'arrived' : 'failed';
        const lines = [
          `state ${state}  目标 (${(d.goal || []).join(', ')})`,
          `pos (${f.x}, ${f.y})  生命 ${st.player?.hp}/${st.player?.max_hp}`,
        ];
        if (state === 'failed') lines.push(`reason ${d.reason}${d.detail ? `  detail ${d.detail}` : ''}`);
        if (state === 'arrived' && d.detail) lines.push(`detail ${d.detail}`);
        if (state === 'running' && job.paused) lines.push(`暂停 ${job.pause_reason}`);
        // 两级寻路:远目标分段走,这里报走到第几段。没用走廊时 corridor 是 null
        if (state === 'running' && job.corridor) lines.push(`走廊 第 ${job.corridor.leg}/${job.corridor.legs} 段 → (${(job.corridor.waypoint || []).join(', ')})${job.corridor.replans ? `  走廊重算 ${job.corridor.replans} 次` : ''}`);
        return TEXT(lines.join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_mine',
      description: '挖掉世界格 (x, y) 这一格，矿、生命水晶都行，给到树上就砍树根。够不着会自己走过去，掉落也捡回来。最多等 30 秒；没挖完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        x: { type: 'integer', required: true },
        y: { type: 'integer', required: true },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runHarvest('/mine_tile', { x: args.x, y: args.y, noWait: args.noWait }, `挖 (${args.x}, ${args.y})`, exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_chop',
      description: '自动砍附近的树：找树、走过去、用背包里最好的斧子砍树根、捡掉落的木材，一棵接一棵。要木材优先用这个，不用自己找树和走路。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        trees: { type: 'integer', description: '砍几棵，可选。trees 和 wood 都不给时砍 3 棵' },
        wood: { type: 'integer', description: '要多少木材，可选，够了就停' },
        radius: { type: 'integer', description: '左右找多少格，可选，默认 60' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runHarvest('/chop', { ...args }, '砍树', exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_mine_vein',
      description: '把一坨矿全部挖完：同种矿连在一起的都算，够得着的站着挖，够不着自己走过去或挖过去，掉落的矿石也捡起来。走到矿附近调用就行。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        x: { type: 'integer', description: '矿的格 x，可选。不给就挖身边最近的' },
        y: { type: 'integer', description: '矿的格 y，可选' },
        radius: { type: 'integer', description: '不给坐标时在身边多少格内找矿，可选，默认 16' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runHarvest('/mine_vein', { ...args }, '挖矿', exec.signal);
      },
    }));

    // 挖掘查询表。先用名字查物品 id,再拿 id 去挖(明胶水晶、阿比盖尔的花、蛛网、水晶碎块这类)
    tctx.tools.register(tool({
      name: 'tb_mine_lookup',
      description: '挖掘查询表：用名字（中文名或英文名，比如 明胶水晶、阿比盖尔的花、蛛网、水晶碎块）查物品 id，同时告诉你它从哪种方块挖出来、身边有几处、最近一处在哪。查到的 item 交给 tb_mine_item 去挖。不动角色。',
      parameters: {
        q: { type: 'string', required: true, description: '要找的东西的名字' },
        radius: { type: 'integer', description: '数身边多少格内有几处，可选，默认 80，最大 300' },
      },
      timeoutMs: 15000,
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const r = await tb('/mine_lookup', { q: args.q, radius: args.radius });
        if (r.ok === false) return TEXT(`查「${args.q}」：${r.error}`);
        const lines = (r.items || []).map((it) => `item ${it.item} ${it.name}（${it.key}）← 方块 ${it.tile} ${it.tile_name}，身边 ${r.radius} 格内 ${it.near} 处${it.nearest ? `，最近 (${it.nearest.x}, ${it.nearest.y}) 距离 ${it.nearest.dist}` : ''}`);
        if (r.more) lines.push(`还有 ${r.more} 个名字差不多的没列，写全一点再查`);
        if (!lines.length && (r.tiles || []).length) lines.push(`物品表里没有，原版方块名对得上的：${r.tiles.map((t) => `tile ${t.tile} ${t.tile_name}`).join('、')}（用 tb_mine_item 的 tile 挖）`);
        if (!lines.length) lines.push('查不到，换个叫法再试');
        return TEXT(`查「${args.q}」：\n${lines.join('\n')}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_mine_item',
      description: '按物品 id 挖:一条一条矿脉挖，先挑走得到的、近的，整条挖完再换下一条;一条 30 秒没进展就拉黑换下一条，不会再几百秒不动。count 是要几个(按拿到手的个数算，服务器有连锁挖矿，挥一下整条都掉);给了 radius 就只在这个半径里找(硬上限)；不给 radius 且给了 count 时才会自己放宽到 1000 格。挨着岩浆、压力板机关的矿脉会自动跳过(回包 hazard_skipped)。身上有虚空袋时背包快满自动存进袋子，挖矿中途不用回家存箱。smelt=true 挖完顺手熔成锭。远的用 noWait + tb_wait 等。在范围内找会掉这个东西的格，够得着的站着挖，够不着自己走过去，掉落捡回来。item 先用 tb_mine_lookup 查。findOnly=true 只找不挖，报坐标（范围最大 1500）。自己盖的东西和蜂巢里的不挖。目标或掉落泡在水里会自己下水（憋气由寻路照管），被换气打断会换完气接着挖，收工时还泡在水里就回到出发点。reason 是 inventory_full 时东西挖下来了但背包放不下、留在地上，tb_stash 腾出格子后再发同样的指令，会过去只捡不挖。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        // 不写死 integer:模型偶尔发成 '4988' 会被宿主拦下报 item must be an integer;模组那边数字、数字字符串、物品名都认
        item: { oneOf: [{ type: 'integer' }, { type: 'string' }], description:'物品 id(数字或数字字符串都行)，从 tb_mine_lookup 查。和 tile 二选一' },
        tile: { type: 'integer', description: '方块 TileID，物品表里没有的东西才用' },
        count: { type: 'integer', description: '要几个(按拿到的个数)，可选。不给就把范围内的全挖完' },
        radius: { type: 'integer', description: '搜索半径，可选，最大 300。给了 radius 就是硬上限，不会跑出这个范围；不给 radius 时从 40 起、给了 count 会自己放宽到 1000 格' },
        expand: { type: 'boolean', description: '给了 radius 还想在不够时往外放宽，就写 true(放宽到 max_radius)；默认：给了 radius 不放宽' },
        max_radius: { type: 'integer', description: '最多放宽到多少格，默认 1000，最大 1500；给了它也算允许放宽' },
        to_void: { type: 'boolean', description: '背包剩 4 格时把矿和杂物存进虚空袋，默认身上有虚空袋就开' },
        smelt: { type: 'boolean', description: 'true 时挖完走去 250 格内的熔炉熔成锭' },
        x: { type: 'integer', description: '在这个格附近找，可选，不给就以人为中心' },
        y: { type: 'integer', description: '和 x 一起给' },
        findOnly: { type: 'boolean', description: 'true 时只找不挖' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
        // 几种一起挖、顺路开箱子(模组 Flow/MineMulti.cs)
        targets: {
          oneOf: [
            { type: 'string' },
            { type: 'array', items: { oneOf: [
              { type: 'integer' }, { type: 'string' },
              { type: 'object', properties: { item: { oneOf: [{ type: 'integer' }, { type: 'string' }] }, count: { type: 'integer' }, chests: { oneOf: [{ type: 'integer' }, { type: 'boolean' }] } }, additionalProperties: false },
            ] } },
          ],
          description: '几种一起挖(给了就不看 item/count)：[{"item":"叶绿矿","count":30},{"item":"生命果","count":2},"chests"] 或 "精金矿:40,钛金矿:40"。每样各自攒够停(count 不给=顺手挖不限)，哪个近挖哪个；写 "chests" = 挖矿路上 40 格内的宝箱顺手开、掏空、把箱子挖回来(地牢/神庙只开不挖，家里储物箱/锁着没钥匙/死人宝箱不碰)；只写 ["chests"] = 半径内由近到远开箱子。肉前写"生命果"会自动换成生命水晶',
        },
        chests: { oneOf: [{ type: 'boolean' }, { type: 'integer' }], description: '和 targets 一起用：true=顺路的箱子都开，数字=最多开几个' },
        allow_biomes: { type: 'array', items: { type: 'string' }, description: '危险群系放行，例如 ["ugjungle"]，["all"] 全放行' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const { findOnly, noWait, ...body } = args;
        if (findOnly) {
          const r = await tb('/mine_item', { ...body, find_only: true, radius: body.radius ?? 300 }, 15000);
          if (r.ok === false) return TEXT(`找：${r.error}`);
          const one = (q) => {
            const rows = (q.tiles || []).map((t) => `(${t.x}, ${t.y}) 距离 ${t.dist}${t.wet ? '  挨着水' : ''}${t.no_dig ? `  挖不了：${t.no_dig}` : ''}`);
            return `找${q.label}：${q.found} 处${rows.length ? `，最近的：\n${rows.join('\n')}` : ''}`;
          };
          return TEXT(Array.isArray(r.targets) ? r.targets.map((q) => (q.ok === false ? `找 ${q.item}：${q.error}` : one(q))).join('\n\n') : one(r));
        }
        const label = args.targets ? `挖 ${typeof args.targets === 'string' ? args.targets : JSON.stringify(args.targets)}` : `挖${args.item ? ` item ${args.item}` : ` tile ${args.tile}`}${args.count ? ` ${args.count} 处` : ''}`;
        return runHarvest('/mine_item', { ...body, noWait }, label, exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_dive',
      description: '下水拿东西：潜到 (x, y) 挖掉这一格，矿连着的一坨一起挖，掉落捡回来，再回到出发的地方。别的工具都不下水，水里的东西只能用这个。先 tb_nav 走到岸边再发。东西进了背包才算 done；那一格已经挖掉、东西还沉在水里时，再发同一个坐标只捡不挖。气不够时氧气保护会打断，结果是 stopped，再发一次就行。背包放不下或走不到时结果是 failed，reason 写着原因。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        x: { type: 'integer', required: true, description: '要挖的格 x' },
        y: { type: 'integer', required: true, description: '要挖的格 y' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runHarvest('/dive', { x: args.x, y: args.y, noWait: args.noWait }, `潜水挖 (${args.x}, ${args.y})`, exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_smash_orb',
      description: '用锤子砸暗影珠或猩红之心：自己走到够得着的地方，换背包里最好的锤子砸，掉落捡回来。不给坐标就砸身边最近的一个，用 tb_find 的 orb 能找到它们。镐挖不进黑檀石、走不过去时改用 tb_bomb_orb。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        x: { type: 'integer', description: '珠子的格 x，可选' },
        y: { type: 'integer', description: '珠子的格 y，可选' },
        radius: { type: 'integer', description: '不给坐标时找多远，默认 100' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runHarvest('/smash_orb', { ...args }, '砸珠子', exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_bomb_orb',
      description: '用粘性炸弹给暗影珠或猩红之心开墙，镐挖不动黑檀石、猩红石时用：走到离珠子最近能站的地方，把粘性炸弹贴到珠子那边，扔完跑开，炸开一层就走近再扔，最多 12 颗。手够得着珠子后自动换锤子砸，掉落捡回来。炸弹炸不掉珠子本身，背包要同时有粘性炸弹和锤子；没有锤子时会炸到珠子旁边停下，结果是 failed。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        x: { type: 'integer', description: '珠子的格 x，可选' },
        y: { type: 'integer', description: '珠子的格 y，可选' },
        radius: { type: 'integer', description: '不给坐标时找多远，默认 100' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const { noWait, ...body } = args;
        const r = await tb('/bomb_orb', { ...body });
        if (r.ok === false) return TEXT(`炸珠子：没开始（${JSON.stringify(r)}）`);
        if (noWait) { ev.pending.add('bomb_orb'); return TEXT('炸珠子：已开始，在后台干。结束时会来一条 bomb_orb 的 task_done 事件，也可以 tb_call GET /bomb_orb_status 看进度'); }
        const d = await waitDone('/bomb_orb_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/bomb_orb_stop', {}); } catch {} return TEXT(`炸珠子：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('bomb_orb'); return TEXT(`炸珠子：${TASK_BLOCK_MS / 1000} 秒还没干完，${HANDOFF_NOTE('bomb_orb', '/bomb_orb_status')}，${await whereNow()}`); }
        return TEXT(`炸珠子：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}），扔了 ${d.thrown} 颗\n${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_buy',
      description: '找 NPC 买东西：自己走到 NPC 身边（NPC 会走动；开店失败会重读它的位置再走，最多 4 轮，失败时写最后一次原因），打开商店，按名字买，买完关掉。npc 写 NPC 的职业名，比如 商人、爆破专家、渔夫。不写 item 时只列出货物和价格。虫网在商人这里买。背包满了买不进来，先 tb_stash。',
      parameters: {
        npc: { type: 'string', required: true, description: 'NPC 职业名或名字，包含就算' },
        item: { type: 'string', description: '物品名，包含就算，不写就只看货' },
        amount: { type: 'integer', description: '买几个，默认 1' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const st = await tb('/state');
        const npc = (st.town_npcs || []).find((n) => `${n.display_name}${n.name}`.includes(args.npc));
        if (!npc) return TEXT(`买东西：世界里没有 ${args.npc}。现在有 ${(st.town_npcs || []).map((n) => n.display_name || n.name).join('、') || '无'}`);
        // NPC 可能住在走不到的地方(比如地狱),/shop_open 回 409 out_of_reach 时 tb() 抛错,只试一次的话整个工具直接失败。
        // 现在每轮:重读 NPC 位置(它会走动)→ 寻路到它旁边(reach:够得着就停)→ 开店;开店失败记下原因再来一轮
        let shop = null;
        let lastErr = '';
        for (let tries = 0; tries < 4 && !shop; tries++) {
          if (exec.signal?.aborted) return TEXT(`买东西：已取消，${await whereNow()}`);
          const now = ((await tb('/state')).town_npcs || []).find((n) => n.who === npc.who);
          if (!now) { lastErr = `${args.npc} 不见了（死了或搬走了）`; break; }
          const gx = Math.floor(now.pos.x / 16), gy = Math.floor(now.pos.y / 16);
          try {
            await tb('/nav_recede', { gx, gy, reach: true });
            const nd = await waitDone('/nav_recede_done', 90000, exec.signal);
            if (nd.aborted) return TEXT(`买东西：已取消，${await whereNow()}`);
          } catch (e) { lastErr = `走过去失败：${String((e && e.message) || e).slice(0, 300)}`; continue; }
          try {
            await tb('/shop_open', { who: npc.who });
          } catch (e) {
            lastErr = `开店失败（第 ${tries + 1} 次，NPC 在 (${gx},${gy})）：${String((e && e.message) || e).slice(0, 400)}`;
            continue;   // out_of_reach 多半是 NPC 走开了:下一轮重读位置再走
          }
          await new Promise((r) => setTimeout(r, 400));
          const state = await tb('/shop_state');
          if (state.open) shop = state;
          else lastErr = '开店后商店没打开';
        }
        if (!shop) return TEXT(`买东西：走不到 ${args.npc} 身边或开不了店（试了 4 轮）${lastErr ? `，最后一次：${lastErr}` : ''}，${await whereNow()}`);
        const list = (shop.items || []).map((i) => `${i.name}${i.price_text ? ` ${i.price_text}` : ''}`).join(' · ');
        if (!args.item) { await tb('/shop_close', {}); return TEXT(`${args.npc} 卖：${list}`); }
        const offer = (shop.items || []).find((i) => i.name.includes(args.item));
        if (!offer) { await tb('/shop_close', {}); return TEXT(`买东西：${args.npc} 不卖 ${args.item}。在卖：${list}`); }
        let buyErr = '';
        try { await tb('/shop_buy', { item: offer.type, amount: args.amount || 1 }); }
        catch (e) { buyErr = String((e && e.message) || e).replace(/^\/shop_buy -> /, '').slice(0, 500); }
        if (buyErr) { try { await tb('/shop_close', {}); } catch {} return TEXT(`买东西：${offer.name} 没买成（${buyErr}），${await whereNow()}`); }
        await new Promise((r) => setTimeout(r, 500));
        const done = await tb('/shop_state');
        await tb('/shop_settle', {});
        await new Promise((r) => setTimeout(r, 300));
        await tb('/shop_close', {});
        await new Promise((r) => setTimeout(r, 300));
        const after = await tb('/shop_state');
        const stuck = after.open ? '，背包满了东西还在手上，先腾地方' : '';
        return TEXT(`买东西：${offer.name}（${done.state}）${stuck}，${await whereNow()}`);
      },
    }));

    // 宝石农场。建法复用刷怪场(进度看 /arena_build_status),种/收在 /gem_farm
    tctx.tools.register(tool({
      name: 'tb_gem_farm',
      description: '宝石农场：地下一个 100 宽 × 18 高的长方形，最下面一排是石头地面（原有的黑檀石这类也算），每 4 格种一棵宝石树（中线绳两边不种，共 23 个位置），顶行和中线两边插火把（顶行的要有背景墙才插得上）。action=build 建：站在要当地面的那一行上，人站的列是中间；必须在地表层以下；要镐、石块约 100、平台 150 以上（脚手架用）、绳 20；被打断再发 build 接着建，要好几分钟，用 noWait。status：每个位置是空、苗还是长成，身上有多少宝石果、宝石、橡实。plant：把空位种满，gem 指定种哪种（钻石/琥珀/红玉/翡翠/蓝玉/黄玉/紫晶），不写就挑身上最值钱的；没有宝石果会拿宝石 + 橡实现合（橡实砍树掉，宝石用 tb_mine_item 挖矿或砍天然宝石树）。harvest：砍长成的树，捡宝石、宝石果和石块，再自动补种。宝石树平均半小时长成一棵，一棵平均掉 1.5 颗宝石、2 个宝石果。卖宝石用 tb_sell 点名，扫货不卖宝石。',
      parameters: {
        action: { type: 'string', required: true, description: 'build / status / plant / harvest' },
        gem: { type: 'string', description: 'plant/harvest 时种哪种宝石，可选' },
        name: { type: 'string', description: '哪座农场，比如 宝石农场1，可选，不写就是最近的' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束事件（build 是 arena_build，种和收是 gem_farm）。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const action = String(args.action || 'status');
        const r = await tb('/gem_farm', { action, gem: args.gem || undefined, name: args.name || undefined }, 15000);
        if (r.accepted === false || r.ok === false) return TEXT(`宝石农场 ${action}：没开始（${r.reason || r.error || r.detail || JSON.stringify(r)}）`);
        const farmText = (f) => f ? `${f.name}${f.finished ? '' : '（没建完）'}：${f.sites} 个位置，空 ${f.empty}，苗 ${f.saplings}，长成 ${f.trees}${Object.keys(f.tree_kinds || {}).length ? `（${Object.entries(f.tree_kinds).map(([k, v]) => `${k}${v}`).join('、')}）` : ''}，种不了 ${f.blocked}${f.blocked_why?.length ? `（${f.blocked_why.join('；')}）` : ''}\n身上：${Object.entries(f.bag || {}).map(([k, v]) => `${k}x${v}`).join('、') || '没有宝石果、宝石和橡实'}` : '';
        if (action === 'status') return TEXT(farmText(r));
        const statusPath = action === 'build' ? '/arena_build_status' : '/gem_farm_status';
        const evName = action === 'build' ? 'arena_build' : 'gem_farm';
        if (args.noWait) { ev.pending.add(evName); return TEXT(`宝石农场 ${action}：已开始，在后台做。结束时会来一条 ${evName} 的 task_done 事件，也可以 tb_call GET ${statusPath} 看进度${r.warn ? `\n注意：${r.warn}` : ''}`); }
        const d = await waitDone(statusPath, TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb(action === 'build' ? '/arena_build_stop' : '/gem_farm_stop', {}); } catch {} return TEXT(`宝石农场 ${action}：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add(evName); return TEXT(`宝石农场 ${action}：${TASK_BLOCK_MS / 1000} 秒还没做完，${HANDOFF_NOTE(evName, statusPath)}，${await whereNow()}${r.warn ? `\n注意：${r.warn}` : ''}`); }
        if (action === 'build') return TEXT(`宝石农场 build：${d.outcome}${d.reason ? `，${d.reason}` : ''}\n${await whereNow()}`);
        const gained = Object.entries(d.harvest?.gained || {}).map(([k, v]) => `${k}x${v}`).join('、');
        return TEXT([
          `宝石农场 ${action}：${d.outcome}${d.reason ? `，${d.reason}` : ''}，收了 ${d.harvested} 棵，种了 ${d.planted} 棵${d.skipped ? `，${d.skipped} 个位置没种上` : ''}${d.drops_left ? `，${d.drops_left} 件掉落没捡到（多半是背包满了，留在农场地上）` : ''}`,
          gained ? `收获：${gained}` : '',
          farmText(d.farm),
          await whereNow(),
        ].filter(Boolean).join('\n'));
      },
    }));

    // 卖东西。tb_buy 的反面,走、开店、卖、关店都在 mod 里做,这里只发一次再等
    tctx.tools.register(tool({
      name: 'tb_sell',
      description: '卖东西给 NPC：自己挑价钱最好的开店 NPC（心情越好卖得越贵，差不多的挑近的），走过去开店，一格一格卖，卖完关店，报卖了什么、得了多少钱。两种挑货：items 点名卖（可以留几个）；minPrice 扫货，单价不低于这个数的杂物都卖，但热键栏、工具武器装备、弹药鱼饵、药水食物、召唤 Boss 的材料（晶状体、腐肉、椎骨、机械魂）、生命水晶生命果、建材不扫，要卖得点名。收藏的、钱币、身上最好的镐永远不卖。policy=true 按内置的清理规则卖：更好的体验的魔杖、宠物、矿车、不能飞的坐骑（史莱姆鞍留一个）、时装、纪念章、比最好那件差的镐斧锤钓竿、比身上穿的防御低的护甲(20 分钟内刚捡到/开袋出来的、稀有度更高的、凑得成一整套新套装的护甲不算淘汰)。魔镜、冰雪镜、手机、贝壳电话、魔法/恶魔海螺这类回城物品点名也不卖;魂、钥匙、boss 召唤物出售规则也不卖。keep 认类别名 souls/keys/summons/ammo。先用 preview=true 看会卖什么、能得多少、各 NPC 的价格系数，再正式卖。最多等 30 秒；没完就在后台继续，结束时推送 sell 的 task_done 事件。',
      parameters: {
        items: { type: 'string', description: '点名卖，用顿号或逗号分开。名字后面加 :数字 表示留几个，比如 "水晶碎块:30、蛛网、金色平台"。中文名、英文名、物品 id 都行' },
        minPrice: { type: 'string', description: '扫货：单价不低于这个的都卖，比如 "1金"、"50银"。和 items 可以一起用' },
        keep: { type: 'string', description: '这些不卖，用顿号分开，可选' },
        npc: { type: 'string', description: '指定卖给谁（职业名或名字，包含就算），可选。不写就挑价钱最好的' },
        chests: { type: 'boolean', description: 'true 时清仓：把附近箱子里按清理规则该卖的取出来卖掉，背包满了分几轮，别的参数不用给' },
        policy: { type: 'boolean', description: 'true 时按清理规则卖（魔杖/宠物/矿车/不能飞的坐骑/时装/纪念章/淘汰的工具和护甲），可以和 items、minPrice 一起用' },
        preview: { type: 'boolean', description: 'true 时只算不走：列出会卖什么、单价、总价、哪些不卖和为什么、各 NPC 价格系数' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等 sell 的 task_done。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        if (args.chests) {
          // 清仓:附近 80 格箱子里出售策略要卖的取出来卖给附近 NPC,背包满了分几轮
          const r = await tb('/chest_purge', { radius: 80 }, 15000);
          if (r.ok === false) return TEXT(`清仓：没开始（${r.error}）`);
          const d = await waitDone('/chest_purge_status', TASK_BLOCK_MS, exec.signal);
          if (d.aborted) { try { await tb('/chest_purge_stop', {}); } catch {} return TEXT(`清仓：**已取消**，${await whereNow()}`); }
          if (d.timeout) return TEXT(`清仓：${TASK_BLOCK_MS / 1000} 秒还没完，还在后台跑，tb_call GET /chest_purge_status 看进度`);
          return TEXT([`清仓：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}），从箱子取出 ${d.taken} 个，卖了 ${d.gained_text}`, ...(d.log || [])].join('\n'));
        }
        const items = String(args.items || '').split(/[,，、;；]/).map((s) => s.trim()).filter(Boolean).map((s) => {
          const m = s.match(/^(.+?)\s*[:：]\s*(\d+)$/);
          return m ? { item: m[1], keep: Number(m[2]) } : s;
        });
        const body = { items, npc: args.npc || '', preview: !!args.preview };
        if (args.policy) body.policy = true;
        if (args.minPrice) body.min_price = String(args.minPrice);
        if (args.keep) body.keep = String(args.keep);
        const r = await tb('/sell', body, 15000);
        if (r.ok === false) return TEXT(`卖东西：没开始（${r.error}）`);
        const skipped = (list) => (list || []).map((s) => `${s.name}（${s.why}）`).join('、');
        if (args.preview) {
          const lines = (r.lines || []).map((l) => `${l.name}x${l.count} 单价 ${l.unit} 铜 共 ${l.text}`);
          const npcs = (r.npcs || []).map((n) => `${n.name}(${n.job}) ${n.price} 距离${n.dist}`).join('、');
          return TEXT([
            `卖东西预览：卖给 ${r.npc.name}（${r.npc.job}，价格系数约 ${r.npc.price}，距离 ${r.npc.dist} 格），估计共 ${r.total_text}（价格按人现在站的地方估，走到 NPC 身边会重算，实际以卖出为准）`,
            ...lines,
            r.skipped?.length ? `不卖：${skipped(r.skipped)}` : '',
            `各 NPC 价格系数（越低卖得越贵）：${npcs}`,
            `现在有 ${r.money}`,
          ].filter(Boolean).join('\n'));
        }
        if (args.noWait) { ev.pending.add('sell'); return TEXT('卖东西：已开始，在后台走过去卖。结束时会来一条 sell 的 task_done 事件，也可以 tb_call GET /sell_status 看进度'); }
        const d = await waitDone('/sell_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/sell_stop', {}); } catch {} return TEXT(`卖东西：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('sell'); return TEXT(`卖东西：${TASK_BLOCK_MS / 1000} 秒还没卖完，${HANDOFF_NOTE('sell', '/sell_status')}，${await whereNow()}`); }
        const sold = (d.sold || []).map((s) => `${s.name}x${s.count} ${s.text}`).join('、') || '无';
        return TEXT([
          `卖东西：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}）${d.npc ? `，卖给 ${d.npc.name}（${d.npc.job}，价格系数 ${d.npc.price}）` : ''}`,
          `卖了：${sold}`,
          `得 ${d.gained_text}，现在有 ${d.money}`,
          d.skipped?.length ? `没卖：${skipped(d.skipped)}` : '',
          await whereNow(),
        ].filter(Boolean).join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_fish_farm',
      description: '建渔场：一个内部 18 宽 20 高的空心方块，下面 18×17 是水，水面和水下各有整行平台共 3 层，掉下去在哪都能跳上来，上面放椅子，左右两边各一扇门，都在地面高度。建好后走进去用 tb_fish 坐着钓。站在平地上调用，不给坐标就建在脚边右侧，人留在坑外隔空施工。开工前要带齐：镐、平台 54 个、椅子、门 2 扇、方块若干（外壳缺多少补多少，什么方块都行，沙子这类会塌的外壳会自动换掉）、水桶，背包至少空 5 格，不够先 tb_stash。水桶先备好，建议 20 个空桶，桶全打满后从门走进渔场，站在平台上往下倒，倒完走到最近的水边再打，不限距离，空岛上也能建，来回到 304 格水；有无底水桶就直接倒。缺东西时结果会列全。位置定下来就存成蓝图，死了、被打断、5 分钟没做完、重开游戏都还在：什么参数都不给再发一次，人会走回原位，按蓝图核对后接着做，已做的不会重做。给旧渔场里的坐标就按现在的蓝图补齐。寻路不会挖蓝图范围。蓝图选错了地方用 forget=true 放弃。',
      parameters: {
        x: { type: 'integer', description: '左墙列，新开时用，可选，默认脚边右侧。接着做时不用给' },
        y: { type: 'integer', description: '平台那一行，就是地面行，新开时用，可选，默认脚下那行' },
        forget: { type: 'boolean', description: 'true 时放弃没做完的蓝图' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        if (args.forget) { await tb('/fish_farm_stop', { forget: true }); return TEXT('建渔场：没做完的蓝图已放弃'); }
        const { noWait, ...body } = args;
        const r = await tb('/fish_farm', { ...body, seconds: 270 });
        if (r.ok === false) return TEXT(`建渔场：没开始（${r.error}）`);
        if (noWait) { ev.pending.add('fish_farm'); return TEXT('建渔场：已开始，在后台干。结束时会来一条 fish_farm 的 task_done 事件，也可以 tb_call GET /fish_farm_status 看进度'); }
        const d = await waitDone('/fish_farm_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/fish_farm_stop', {}); } catch {} return TEXT(`建渔场：**已取消**，不给参数再发一次接着按蓝图做，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('fish_farm'); return TEXT(`建渔场：${TASK_BLOCK_MS / 1000} 秒还没做完，${HANDOFF_NOTE('fish_farm', '/fish_farm_status')}，${await whereNow()}`); }
        return TEXT([
          `建渔场：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}），做到 ${d.phase}，水 ${d.water}/${d.water_goal} 格`,
          `位置 x=${d.x} y=${d.y}，门在 (${d.door[0]}, ${d.door[1]}) 和 (${d.far_door[0]}, ${d.far_door[1]})，椅子在 (${d.chair[0]}, ${d.chair[1]})`,
          d.done ? `用 tb_fish 给水面坐标 (${d.chair[0]}, ${d.y}) 就会走到椅子坐下钓` : '不给参数再发一次接着按蓝图做',
          await whereNow(),
        ].join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_fish',
      description: '自动钓鱼：走到水边，用背包里最好的钓竿抛竿，咬钩就收，一杆接一杆，钓够或到时间就停。要钓竿和鱼饵，水池至少 75 格，300 格以上才不打折。不给坐标就找最近的水，不限距离，不钓岩浆和蜂蜜。怪贴身时会先打，打完接着钓。渔夫任务的鱼要在任务写的地方钓。结果带收获、咬钩次数和渔力。默认最多钓 4 分钟。',
      parameters: {
        x: { type: 'integer', description: '水面格 x，可选' },
        y: { type: 'integer', description: '水面格 y，可选' },
        count: { type: 'integer', description: '钓多少条停，默认 20' },
        seconds: { type: 'integer', description: '最多钓多少秒，默认 240，不超过 280' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const { noWait, ...body } = args;
        const r = await tb('/fish', { ...body, seconds: Math.min(args.seconds || 240, 280) });
        if (r.ok === false) return TEXT(`钓鱼：没开始（${r.error}）`);
        if (noWait) { ev.pending.add('fish'); return TEXT('钓鱼：已开始，在后台钓。结束时会来一条 fish 的 task_done 事件，也可以 tb_call GET /fish_status 看进度'); }
        const d = await waitDone('/fish_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/fish_stop', {}); } catch {} return TEXT(`钓鱼：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('fish'); return TEXT(`钓鱼：${TASK_BLOCK_MS / 1000} 秒还在钓，${HANDOFF_NOTE('fish', '/fish_status')}，${await whereNow()}`); }
        const gained = Object.entries(d.gained || {}).map(([k, v]) => `${k}x${v}`).join(' · ') || '无';
        return TEXT([
          `钓鱼：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}）`,
          `收获 ${gained}`,
          `咬钩 ${d.bites} 次，水池 ${d.pond_size} 格，渔力 ${d.power}`,
          await whereNow(),
        ].join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_catch_bait',
      description: '抓鱼饵：用背包里的虫网抓身边能当鱼饵的小动物（蠕虫、蚱蜢、蜗牛、蝴蝶、萤火虫等），自己走过去追。要虫网，虫网向商人买。小动物白天地表多，下雨时蠕虫多，夜里有萤火虫。附近没有时结果是 no_bait_critter_nearby，换个地方或换个时间。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。平时不用发：模组默认就在闲着和赶路时顺手抓，身上鱼饵满 30 就停；只有急缺、要一次抓很多时才用这个。',
      parameters: {
        count: { type: 'integer', description: '抓多少只，默认 10' },
        radius: { type: 'integer', description: '找多远，默认 60' },
        seconds: { type: 'integer', description: '最多抓多少秒，默认 120' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const r = await tb('/catch_bait', { ...args });
        if (r.ok === false) return TEXT(`抓鱼饵：没开始（${r.error}）`);
        const d = await waitDone('/catch_bait_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/catch_bait_stop', {}); } catch {} return TEXT(`抓鱼饵：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('catch_bait'); return TEXT(`抓鱼饵：${TASK_BLOCK_MS / 1000} 秒还在抓，${HANDOFF_NOTE('catch_bait', '/catch_bait_status')}，${await whereNow()}`); }
        return TEXT(`抓鱼饵：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}），抓了 ${d.caught} 只，身上共 ${d.bait} 个鱼饵\n${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_angler',
      description: '渔夫任务：不带参数时看今天要什么鱼、在哪钓、今天交过没有、身上有没有。**auto=true 一条龙（推荐）**：没救过渔夫先去海边等他刷出来叫醒 → 服务器按原版规则找能钓今天任务鱼的水（地形+高度都对）→ 走过去钓到任务鱼 → 回去交。联机默认两人一起（duo）：把水池发给队友一起钓，两人都钓到再一起交，各领一份奖励；队友叫你一起时你闲着会自动跟着做（有 angler_invite 事件）。要鱼竿、鱼饵、6 个空格。很久（几分钟到十几分钟），后台跑，结束推 angler_auto 的 task_done。turn_in=true 时只走到渔夫那里交鱼领奖。一天只能交一次，黎明换任务。',
      parameters: {
        turn_in: { type: 'boolean', description: 'true 时去交任务，默认只看' },
        auto: { type: 'boolean', description: 'true = 渔夫任务一条龙（找渔夫、找水、钓、交）' },
        duo: { type: 'boolean', description: 'auto 时两人一起做，联机默认 true；false 只做自己的' },
        stop: { type: 'boolean', description: 'true = 停掉正在跑的 auto' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        if (args.stop) { await tb('/angler_auto_stop', {}); return TEXT(`渔夫任务一条龙：已停，${await whereNow()}`); }
        if (args.auto) {
          const r = await tb('/angler_auto', { duo: args.duo !== false });
          if (r.ok === false) return TEXT(`渔夫任务一条龙：没开始（${r.error}）`);
          const d = await waitDone('/angler_auto_status', TASK_BLOCK_MS, exec.signal);
          if (d.aborted) return TEXT(`渔夫任务一条龙：工具等待被取消，任务还在后台跑（要停用 stop=true），${await whereNow()}`);
          const log = (d.log || []).slice(-4).join('；');
          if (d.timeout) { ev.pending.add('angler_auto'); return TEXT(`渔夫任务一条龙：${TASK_BLOCK_MS / 1000} 秒还在做，${HANDOFF_NOTE('angler_auto', '/angler_auto_status')}。最近：${log}\n${await whereNow()}`); }
          return TEXT(`渔夫任务一条龙：${d.done ? '交完了' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}）。过程：${log}\n${await whereNow()}`);
        }
        if (args.turn_in) {
          const r = await tb('/angler_turn_in', {});
          if (r.ok === false) return TEXT(`交任务：没开始（${r.error}）`);
          const d = await waitDone('/angler', TASK_BLOCK_MS, exec.signal);
          if (d.aborted) return TEXT(`交任务：**已取消**，${await whereNow()}`);
          if (d.timeout) { ev.pending.add('angler'); return TEXT(`交任务：${TASK_BLOCK_MS / 1000} 秒还没交完，${HANDOFF_NOTE('angler', '/angler')}，${await whereNow()}`); }
          return TEXT(`交任务：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}），累计完成 ${d.finished_total} 次\n${await whereNow()}`);
        }
        const d = await tb('/angler');
        return TEXT([
          `今天要 ${d.fish}，${d.done_today ? '今天已经交过' : d.has_fish ? '身上有，可以交' : '身上没有'}，累计完成 ${d.finished_total} 次`,
          d.angler ? `渔夫在 (${d.angler[0]}, ${d.angler[1]})${d.asleep ? '，还在海边睡着' : ''}` : '世界里没找到渔夫',
          `任务原文：${d.quest}`,
        ].join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_stash',
      description: '背包快满时用：把用不上的东西存进箱子，一个箱子满了换下一个。热键栏和收藏的不动，留在身上的有最好的镐斧锤和钓竿、虫网、鱼饵、最强的武器、穿墙武器、弹药、药水和吃的、火把、绳、平台、各种木材、炸弹、魔镜、土块、石块、Boss 召唤物、魂、钥匙(夜光/光明/金/暗影/各群系钥匙)；其余都存，包括矿、锭、材料、家具、多余的工具和装备。buff 药水和吃的不用存也不用手动喝：buff 没了模组会自己用掉一个（黑曜石皮药水除外，留着下地狱）。旗子不存，会自动挂到身边。这次还想留别的就写在 keep 里。到了箱子旁会先按原版的「快速堆叠至附近的宝箱」，再打开箱子一格一格存（2~8 秒），存完关上。all=true 时不按上面的留身上规则，除了热键栏、收藏的、虚空袋和钱，背包里的全存（没用的饰品、多余武器、药水都会存）;但魂、钥匙、boss 召唤物、在用的武器和它的弹药 all 也留着。**only=只存点名的**(比如放宝箱怪的箱子只放钥匙):别的一概不动、不先卖,快捷栏里点名的也存(想把快捷栏里的武器放回家就用 only)。keep 也认类别名 souls/keys/summons/ammo。**默认回家存**：先用魔镜回城（不跑回去），存进家里（出生点附近）的箱子，顺便把宠物里的东西也清进去；存完人在家，要回去干活自己 tb_nav 走回去。**不要存进野外的箱子**（洞里、地牢、神庙那些天然箱子不是自己的）。只有人已经站在家里或自己盖的储物室旁边时才用 here=true 存身边的箱子。出生点设在别处的床（比如世纪之花场地）时魔镜回的是那张床，那里没箱子会报 no_chest_nearby。',
      parameters: {
        keep: { type: 'string', description: '这次要留在身上的东西，名字包含就算，逗号分开，可选，比如 铁锭,凝胶' },
        all: { type: 'boolean', description: 'true = 背包（热键栏以外）全存，收藏的、虚空袋、钱、魂、钥匙、召唤物、在用的武器弹药除外。默认 false 按留身上规则' },
        only: { type: 'string', description: '只存这几样(名字或 id,逗号分开),别的都不动;快捷栏里点名的也存。和 here 一起用就是只往身边箱子放这几样' },
        here: { type: 'boolean', description: 'true = 不回城，存进身边的箱子（只在家里或自己的储物室旁边用）。默认 false 回家存' },
        radius: { type: 'integer', description: 'here=true 时上下左右找多远的箱子，默认 80；回家存时是回城点周围多远，默认 40' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束（回家存是 types=home_stash，here 是 types=stash）。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const { here, ...rest } = args || {};
        if (here) return runStash('/stash', { ...rest }, '存箱（身边）', exec.signal);
        return runHomeStash(rest, exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_stash_take',
      description: '从附近的箱子取东西：按名字找到放着它的箱子，走过去取回背包。名字包含就算，比如 铁锭。不知道存在哪就先用 tb_stash_chests（以前存过的，不限距离）或 tb_stash_list（附近的）。附近没有但远处存过时，结果会说在哪个箱子、radius 给多少。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        name: { type: 'string', required: true, description: '物品名，包含就算' },
        count: { type: 'integer', description: '取多少，不填全取' },
        radius: { type: 'integer', description: '上下左右找多远的箱子，默认 80' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runStash('/stash_take', { ...args }, `取 ${args.name}`, exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_stash_list',
      description: '看附近箱子里都有什么、每个箱子还剩几格。只读，不走路。',
      parameters: {
        radius: { type: 'integer', description: '上下左右找多远的箱子，默认 80' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const r = await tb('/stash_list', { ...args });
        const lines = (r.chests || []).map((c) => `(${c.x}, ${c.y}) 空 ${c.free} 格：${Object.entries(c.items).map(([k, v]) => `${k}x${v}`).join(' · ') || '空箱子'}`);
        return TEXT(lines.join('\n') || '附近没有能用的箱子');
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_stash_chests',
      description: '查以前存过东西的箱子里现在有什么，不限距离，不走路。tb_stash、tb_stash_take 用过的箱子都记在世界存档里，重开游戏还在。name 可选：给了只列装着它的箱子，比如 乌木，带每个箱子离人多远。要取就用 tb_stash_take，radius 给到比距离大一点。',
      parameters: {
        name: { type: 'string', description: '物品名，包含就算，可选' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const r = await tb('/stash_chests', args.name ? { name: args.name } : {});
        if (!r.recorded) return TEXT('还没有存过东西的箱子（用 tb_stash 存过一次才有记录），附近的箱子用 tb_stash_list 看');
        const list = (items) => Object.entries(items || {}).map(([k, v]) => `${k}x${v}`).join(' · ');
        const head = args.name
          ? `记录的箱子 ${r.recorded} 个，装着 ${args.name} 的 ${r.count} 个，一共 ${list(r.total) || '没有'}`
          : `记录的箱子 ${r.recorded} 个`;
        const lines = (r.chests || []).map((c) => `(${c.x}, ${c.y}) 离人 ${c.dist} 格，空 ${c.free} 格：${list(c.items) || '空箱子'}`);
        if (!r.live) lines.push('联机时没打开过的箱子读不到内容，可能不全');
        return TEXT([head, ...lines].join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_build_house',
      description: '盖能住 NPC 的房子：每间 5 格宽、8 格高，实心地板，平台立柱和屋顶（平台能穿过去，当门用），背景墙铺满，每间一张椅子、一张桌子（最后一间是工作台）、一个火把，盖完问原版每间合不合格。站在平地上调用，不给坐标就盖在脚边右侧，人留在房子外面隔空施工。开工前要带齐：镐、火把每间 1 个、木材（哪种木头都行，乌木、红木、针叶木照样用；够合平台、工作台、椅子、桌子和墙，缺多少结果会列），背包至少空 5 格，不够先 tb_stash。地基下的沙子会换成方块。位置定下来就存成蓝图，怪来了自动停工，打完回原位按蓝图核对；死了、5 分钟没盖完、重开游戏都还在：什么参数都不给再发一次就接着盖，已盖的不重做。寻路不会挖蓝图范围。蓝图选错了地方用 forget=true 放弃。',
      parameters: {
        rooms: { type: 'integer', description: '几间，1 到 4，默认 1，接着盖时不用给' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
        dir: { type: 'integer', description: '1 盖在右边，-1 盖在左边，默认 1' },
        x: { type: 'integer', description: '靠人这一头的地板角，新开时用，可选' },
        y: { type: 'integer', description: '地板行，就是地面行，新开时用，可选' },
        forget: { type: 'boolean', description: 'true 时放弃没盖完的蓝图' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        if (args.forget) { await tb('/build_house_stop', { forget: true }); return TEXT('盖房：没盖完的蓝图已放弃'); }
        const { noWait, ...body } = args;
        const r = await tb('/build_house', { ...body, seconds: 270 });
        if (r.accepted === false) return TEXT(`盖房：没开始（${r.reason}）`);
        if (noWait) { ev.pending.add('build_house'); return TEXT('盖房：已开始，在后台干。结束时会来一条 build_house 的 task_done 事件，也可以 tb_call GET /build_house_status 看进度'); }
        const d = await waitDone('/build_house_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/build_house_stop', {}); } catch {} return TEXT(`盖房：**已取消**，不给参数再发一次接着按蓝图盖，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('build_house'); return TEXT(`盖房：${TASK_BLOCK_MS / 1000} 秒还没盖完，${HANDOFF_NOTE('build_house', '/build_house_status')}，${await whereNow()}`); }
        return TEXT([
          `盖房：${d.done ? '完成' : '没完成'}（${d.outcome}${d.reason ? `，${d.reason}` : ''}），做到 ${d.phase}，${d.rooms} 间，地板 x=${d.x} 行 ${d.floor_row}`,
          d.done ? '每间原版都认，NPC 能住' : '不给参数再发一次接着按蓝图盖',
          await whereNow(),
        ].join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_storage_room',
      description: '就地盖储物室：两层地板、工作台、火把和最多 6 个箱子，放在脚下这一片。箱子要提前合好带在身上（木材 8 + 铁锭或铅锭 2，要工作台），木材或石块铺地板，工作台和火把缺了会自己合。12 宽放 4 箱，16 宽放 6 箱。位置定下来就存成蓝图，怪来了自动停工，打完按蓝图核对；没盖完时什么参数都不给再发一次就接着盖。寻路不会挖蓝图范围。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        w: { type: 'integer', description: '宽度，默认 12' },
        chest_count: { type: 'integer', description: '箱子数，最多 6，默认 6' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
        forget: { type: 'boolean', description: 'true 时放弃没盖完的蓝图' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        if (args.forget) { await tb('/storage_room_stop', { forget: true }); return TEXT('盖储物室：没盖完的蓝图已放弃'); }
        const { noWait, ...body } = args;
        const r = await tb('/storage_room', { ...body });
        if (r.accepted === false) return TEXT(`盖储物室：没开始（${r.reason}）`);
        if (noWait) { ev.pending.add('storage_room'); return TEXT('盖储物室：已开始，在后台干。结束时会来一条 storage_room 的 task_done 事件，也可以 tb_call GET /storage_room_status 看进度'); }
        const d = await waitDone('/storage_room_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/storage_room_stop', {}); } catch {} return TEXT(`盖储物室：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('storage_room'); return TEXT(`盖储物室：${TASK_BLOCK_MS / 1000} 秒还没盖完，${HANDOFF_NOTE('storage_room', '/storage_room_status')}，${await whereNow()}`); }
        return TEXT(`盖储物室：${d.outcome}${d.reason ? `，${d.reason}` : ''}\n${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_clear_graves',
      description: '清掉附近的墓碑：自己走过去一个个挖掉，掉落不捡。死多了墓碑成片会变成墓地环境，白天也刷僵尸。每次复活后会自动清一次身边 60 格内的，这个工具用来清更远的。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。',
      parameters: {
        radius: { type: 'integer', description: '上下左右找多少格，可选，默认 100' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等结束。默认 false' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        return runHarvest('/clear_graves', { ...args }, '清墓碑', exec.signal);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_craft',
      description: '合成物品（内部名或中文名，如 IronAnvil、工作台）。需要站在对应工作台旁。要多件直接传 amount（比如 30 个魔粉传 amount=30），不要连调多次。失败时返回 missing（缺的工作站/材料）和 available_names（当前能合成的）。',
      parameters: {
        item: { type: 'string', required: true, description: '物品内部名或显示名' },
        amount: { type: 'integer', description: '要几件，默认 1' },
      },
      timeoutMs: 30000,
      output: TEXT_OUT,
      async execute(args) {
        // 服务端字段是 item_name；失败时会回 available_names（中文/内部名）
        const amount = Math.max(1, Math.min(args.amount || 1, 999));
        const r = await tb('/craft', { item_name: args.item, amount });
        if (r && r.ok === false) {
          const avail = Array.isArray(r.available_names) ? r.available_names.join('、') : '';
          return TEXT(`合成 ${args.item} 失败：${JSON.stringify(r)}${avail ? `\n当前可合成：${avail}` : ''}`);
        }
        return TEXT(`合成 ${args.item}：${JSON.stringify(r)}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_hold',
      description: '把一件东西拿到手上，背包 10 号以后的也行，会自动换到热键栏。item 和 slot 给一个就够。武器不用手动拿，背包里有更强的自动战斗会自己换上；这个工具用来拿火把、工具、药水、炸弹这些。拿上的不是武器时，15 秒内自动战斗和自动照明不会把它换走（走位照常躲），接着用 tb_call /control 按 use_item 扔或喝，每按一次再续 15 秒；东西用完或换了别的就不再锁。**只想用一下某件东西（日耀碑牌、药水、荧光棒…）并知道用没用出去，直接 tb_call path=/use_item body={"item":"名字或id"}**：它自己拿上手、按一下、回包 used:true/false，没用出去会说原版为什么不让用（要白天/晚上、事件已在进行…）。/control 的写法是 {"use_item":true} 或 {"key":"use_item"}。',
      parameters: {
        item: { type: 'string', description: '物品内部名或显示名，如 SilverBroadsword' },
        slot: { type: 'integer', description: 'tb_observe 里的格子号，0–49' },
      },
      output: TEXT_OUT,
      async execute(args) {
        const r = await tb('/hold', { ...args });
        if (r.ok === false) return TEXT(`拿不到：${JSON.stringify(r)}`);
        return TEXT(`手上是 ${r.name}（热键 ${r.slot}）`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_recall',
      description: '回城：用魔镜传回出生点或床（冰雪镜、手机、贝壳电话也行，最后才用回忆药水）。举镜子时自动战斗不换武器，走位照常躲怪；没传走会自己再试，默认最多 5 次。开始前会停掉导航、挖掘、建造。回城只用这个，不要再用 tb_hold 加 /control use_item。最多等 30 秒；没传走就在后台继续试，结束时推送 task_done 事件。',
      parameters: {
        tries: { type: 'integer', description: '最多试几次，默认 5，最多 20' },
      },
      timeoutMs: 120000,
      output: TEXT_OUT,
      async execute(args, exec) {
        try {
          await tb('/recall', args.tries ? { tries: args.tries } : {});
        } catch (e) {
          if (String(e.message).includes('no_recall_item')) return TEXT('回城：身上没有魔镜、冰雪镜、手机或回忆药水');
          return TEXT(`回城：没开始（${e.message}）`);
        }
        const d = await waitDone('/recall_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/recall_stop', {}); } catch {} return TEXT(`回城：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('recall'); return TEXT(`回城：${TASK_BLOCK_MS / 1000} 秒还没传走（怪多会反复被打断），${HANDOFF_NOTE('recall', '/recall_status')}，${await whereNow()}`); }
        const how = d.done ? (d.reason === 'already_home' ? '本来就在家' : `传走了（试了 ${d.tries} 次）`) : `没传走（${d.reason}）`;
        return TEXT(`回城：${how}，${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_summon',
      description: '用召唤物召 boss（机械魔眼、机械蠕虫、机械骷髅头、可疑眼球、明胶水晶……按名字或物品 id）。举着召唤物的那一下自动战斗不换武器，走位一直开着照常躲；召唤物真用掉了才算成功，没用掉（白天、不在对的地形、boss 已在场）会自己再试几次并报原因。**召 boss 只用这个，不要再 /combat off、tb_hold、/control use_item 那一套**——关战斗会连走位一起关，召唤那几秒人站着挨打。**夜间 boss(机械三王、骷髅王、克眼)会先算离天亮还剩多少秒**:太短直接拒(night_too_short,真要召加 force=true),偏短回包带提醒;打的时候估计天亮前打不完会推 boss_dawn_risk 事件。机械骷髅王天亮没打完会狂暴,原版要两人都离它 375 格以上才走,boss 活着时晶塔坐不了,所以天一黑(19:30)就召。**夜光钥匙/光明钥匙不是召唤物**,召宝箱怪用 tb_mimic_summon。最多等 30 秒。',
      parameters: {
        item: { type: 'string', required: true, description: '召唤物名字或物品 id，比如 机械魔眼、544' },
        tries: { type: 'integer', description: '最多试几次，默认 3' },
        force: { type: 'boolean', description: 'true = 离天亮太近也召(默认拒)' },
      },
      timeoutMs: 60000,
      output: TEXT_OUT,
      async execute(args, exec) {
        let summonWarn = '';
        try {
          const sr = await tb('/summon', { item: String(args.item), tries: args.tries ?? 0, force: !!args.force });
          if (sr && sr.ok === false) return TEXT(`召唤：没开始（${sr.error || sr.reason}）`);
          summonWarn = sr?.status?.warn || '';
        } catch (e) {
          if (String(e.message).includes('not_in_inventory')) return TEXT(`召唤：身上没有 ${args.item}`);
          return TEXT(`召唤：没开始（${e.message}）`);
        }
        const d = await waitDone('/summon_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/summon_stop', {}); } catch {} return TEXT(`召唤：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('summon'); return TEXT(`召唤：${TASK_BLOCK_MS / 1000} 秒还没用掉，${HANDOFF_NOTE('summon', '/summon_status')}，${await whereNow()}`); }
        return TEXT(`召唤：${d.done ? '成功' : '没成'}（${d.reason}），自动战斗和走位一直开着${summonWarn ? `\n【提醒】${summonWarn}` : ''}，${await whereNow()}`);
      },
    }));

    // 召宝箱怪一条龙(放箱子→原版开箱→钥匙放第 1 格→关箱,全走原版联机同步)
    tctx.tools.register(tool({
      name: 'tb_mimic_summon',
      description: '召宝箱怪：自己在身边放一个空箱子 → 原版开箱 → 把一把夜光钥匙(腐化/猩红宝箱怪)或光明钥匙(神圣宝箱怪)放进第 1 格 → 关箱，服务器原版把箱子变成宝箱怪，出来就在箱子那儿，自动战斗接着打。要困难模式；背包里要有一个普通箱子(没有就先 tb_call /chest_take 挖一个，或者 x、y 指一个现成的空箱子)。钥匙不能「使用」，别拿 tb_summon 或 use_item 按钥匙。最多等 30 秒，结束推送 task_done(mimic_summon)。',
      parameters: {
        key: { type: 'string', description: '夜光钥匙 或 光明钥匙(或 3091/3092)，身上只有一种时可以不写' },
        chest: { type: 'string', description: '用哪种箱子(名字或 id)，可选，默认背包里最便宜的普通箱子' },
        x: { type: 'integer', description: '用现成空箱子时它的 x，可选' },
        y: { type: 'integer', description: '和 x 一起给' },
      },
      timeoutMs: 60000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const body = {};
        if (args.key != null) body.key = String(args.key);
        if (args.chest != null) body.chest = String(args.chest);
        if (args.x != null && args.y != null) { body.x = args.x; body.y = args.y; }
        let r;
        try { r = await tb('/mimic_summon', body); } catch (e) { return TEXT(`召宝箱怪：没开始（${e.message}）`); }
        if (r.ok === false || r.accepted === false) return TEXT(`召宝箱怪：没开始（${r.error || r.reason}${r.detail ? '：' + (typeof r.detail === 'string' ? r.detail : JSON.stringify(r.detail)) : ''}）`);
        const d = await waitDone('/mimic_summon_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/mimic_summon_stop', {}); } catch {} return TEXT(`召宝箱怪：**已取消**(钥匙放进去还没关箱的会拿回来)，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('mimic_summon'); return TEXT(`召宝箱怪：${TASK_BLOCK_MS / 1000} 秒还没完，${HANDOFF_NOTE('mimic_summon', '/mimic_summon_status')}，${await whereNow()}`); }
        return TEXT(`召宝箱怪：${d.outcome === 'done' ? '成功' : '没成'}（${d.reason || d.outcome}），${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_loot',
      description: '去捡地上怪物掉的东西（打完 boss 捡战利品就用这个）：boss 掉落、稀有的先捡，再按远近，一件件走过去等原版吸进包；没吸过来贴近再试，泡在水里的会潜水去捡；自己扔的东西不捡回来。默认以人为中心 60 格，打完 boss 人离开了可以给 boss 死的位置 x、y。**/loot_all 只是开着箱子时全拿，对地上的东西没用**。背包满了会报 inventory_full，先 tb_stash。最多等 30 秒，没捡完就在后台继续，结束推送 task_done（loot_go）。',
      parameters: {
        radius: { type: 'integer', description: '捡多少格内的，默认 60，最多 200' },
        x: { type: 'integer', description: '以这个格为中心找，可选（比如 boss 死的地方）' },
        y: { type: 'integer', description: '和 x 一起给' },
        seconds: { type: 'integer', description: '最多捡多久，默认 120 秒' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等 loot_go 的 task_done' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const body = { radius: args.radius ?? 60, seconds: args.seconds ?? 120 };
        if (args.x != null && args.y != null) { body.x = args.x; body.y = args.y; }
        try { await tb('/loot_go', body); } catch (e) { return TEXT(`捡东西：没开始（${e.message}）`); }
        if (args.noWait) { ev.pending.add('loot_go'); return TEXT('捡东西：已开始，在后台捡。结束时会来一条 loot_go 的 task_done 事件，也可以 tb_call GET /loot_go_status 看进度'); }
        const d = await waitDone('/loot_go_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/loot_go_stop', {}); } catch {} return TEXT(`捡东西：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('loot_go'); return TEXT(`捡东西：${TASK_BLOCK_MS / 1000} 秒还没捡完，${HANDOFF_NOTE('loot_go', '/loot_go_status')}，${await whereNow()}`); }
        const picked = (d.picked || []).join('、') || '没有';
        const skipped = (d.skipped || []).length ? `
跳过：${d.skipped.join('；')}` : '';
        return TEXT(`捡东西：${d.outcome}${d.reason ? '（' + d.reason + '）' : ''}
捡到：${picked}${skipped}
${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_clean',
      description: '用环境改造枪净化一片（治腐化/猩红）：自己按住枪、光标对准射程内最近的腐化格喷，喷干净这一片再走到下一片，路上一进射程就停下接着喷；有怪就松手让自动战斗打，走位一直开着，打完接着喷。溶液可选绿（净化，默认）、蓝（神圣化）等。范围给 x1..x2 列，不给 y 就按每列地表往上 10 行、往下 depth 行（默认 25）那条带；喷雾穿墙，地下的也能喷到。**环境改造枪只用这个，别用 /item_use**（那个一次只按一下）。原版：一轮 30 帧喷 6 发只扣 1 瓶，200 列地表大约 60~70 瓶、一分半。完了报用了几瓶、还剩几格。最多等 30 秒，没喷完在后台继续，结束推送 task_done（clentaminate）。',
      parameters: {
        x1: { type: 'integer', description: '从第几列，默认人左边 40 列' },
        x2: { type: 'integer', description: '到第几列，默认人右边 40 列；一次最多 1200 列' },
        y1: { type: 'integer', description: '可选：矩形上边界（和 y2 一起给就不按地表带）' },
        y2: { type: 'integer', description: '可选：矩形下边界' },
        depth: { type: 'integer', description: '地表往下喷多深，默认 25，最多 120' },
        solution: { type: 'string', description: '溶液：绿=净化成纯净，蓝=神圣化（纯净和腐化猩红都转成神圣），紫/红=变成腐化/猩红（慎用）；不给就用身上第一瓶那种，开工后锁定不换。深蓝（蘑菇）不支持' },
        hallow: { type: 'boolean', description: '只对绿溶液：true 时神圣格也净化掉（默认不动神圣，留着刷神圣怪）' },
        seconds: { type: 'integer', description: '最多喷多久，默认 300 秒' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等 clentaminate 的 task_done' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const body = {};
        for (const k of ['x1', 'x2', 'y1', 'y2', 'depth', 'seconds']) if (args[k] != null) body[k] = args[k];
        if (args.solution) body.solution = String(args.solution);
        if (args.hallow) body.hallow = true;
        try { await tb('/clentaminate', body); } catch (e) { return TEXT(`净化：没开始（${e.message}）`); }
        if (args.noWait) { ev.pending.add('clentaminate'); return TEXT('净化：已开始，在后台喷。结束时会来一条 clentaminate 的 task_done 事件，也可以 tb_call GET /clentaminate_status 看进度'); }
        const d = await waitDone('/clentaminate_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/clentaminate_stop', {}); } catch {} return TEXT(`净化：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('clentaminate'); return TEXT(`净化：${TASK_BLOCK_MS / 1000} 秒还没喷完（还剩 ${d.tiles_left ?? '?'} 格，用了 ${d.bottles_used ?? '?'} 瓶），${HANDOFF_NOTE('clentaminate', '/clentaminate_status')}，${await whereNow()}`); }
        return TEXT(`净化：${d.outcome}${d.reason ? '（' + d.reason + '）' : ''}
x${d.x1}..${d.x2} ${d.band}：方块 ${d.tiles_start} → ${d.tiles_left} 格，跳过 ${d.skipped} 格，墙还剩 ${d.walls_left}
用了 ${d.bottles_used} 瓶${d.solution}（变成${d.turns_into}），还剩 ${d.bottles_left} 瓶，用时 ${d.seconds} 秒
${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_template',
      description: '照模板盖房（默认 23×8 双间晶塔房：两间合格 NPC 房 + 中间晶塔位）。自己清场、砸掉房间里的野生墙、从下往上铺方块平台、按房间铺墙、放门/工作台/椅子/火把；npcs 给了就把 NPC 分进两间并带回家；晶塔按当地环境挑（auto），身上没有就分完房后找心情够好的 NPC 买，买不到会报 NPC 心情原话。盖完标保护区（导航不挖）。**先 dry=true 看计划（左上角、要清几格、缺什么料）**；不给 y 就按 x..x+22 那段地面放。**盖之前先问玩家**：NPC 在 bot 盖的房子里容易死，地狱这类危险地方最好由玩家自己造。最多等 30 秒，没盖完在后台继续，结束推送 task_done（build_template）。',
      parameters: {
        x: { type: 'integer', required: true, description: '模板左上角的列' },
        y: { type: 'integer', description: '模板左上角的行；不给按地面（模板最后一行是地面）' },
        template: { type: 'string', description: '模板名，默认 pylon_house_23x8' },
        pylon: { type: 'string', description: 'auto（默认，按当地环境，身上没有去 NPC 那里买）/ none（不放）/ 晶塔名' },
        npcs: { type: 'string', description: '分进两间房的 NPC，逗号分开，比如 渔夫,服装商；可选' },
        dry: { type: 'boolean', description: 'true 只看计划不开工' },
        noWait: { type: 'boolean', description: 'true 时发出就返回，用 tb_wait 等 build_template 的 task_done' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const body = { x: args.x, pylon: args.pylon || 'auto' };
        if (args.y != null) body.y = args.y;
        if (args.template) body.template = String(args.template);
        if (args.npcs) body.npcs = String(args.npcs);
        if (args.dry) body.dry = true;
        let r;
        try { r = await tb('/build_template', body); } catch (e) { return TEXT(`模板盖房：没开始（${e.message}）`); }
        const plan = (r.status && r.status.plan) || r.plan || {};
        const planText = `左上角 (${(plan.top_left || []).join(',')}) 清 ${plan.clear} 格、野生墙 ${plan.wild_walls}、方块 ${plan.blocks}、平台 ${plan.platforms}、墙 ${plan.walls}、家具 ${plan.furniture}；晶塔：${plan.pylon}${(plan.missing || []).length ? '；缺：' + plan.missing.join('；') : ''}`;
        if (args.dry) return TEXT(`模板盖房计划（没开工）：${planText}`);
        if (args.noWait) { ev.pending.add('build_template'); return TEXT(`模板盖房：已开工，${planText}。结束时会来一条 build_template 的 task_done，也可以 tb_call GET /build_template_status 看进度`); }
        const d = await waitDone('/build_template_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/build_template_stop', {}); } catch {} return TEXT(`模板盖房：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('build_template'); return TEXT(`模板盖房：${TASK_BLOCK_MS / 1000} 秒还没盖完，${planText}，${HANDOFF_NOTE('build_template', '/build_template_status')}，${await whereNow()}`); }
        return TEXT(`模板盖房：${d.outcome}${d.reason ? '（' + d.reason + '）' : ''}，${d.steps_done}/${d.steps} 步，用时 ${d.seconds} 秒${(d.problems || []).length ? '\n没弄好：' + d.problems.join('；') : ''}
${await whereNow()}`);
      },
    }));

    // 照自己的设计盖东西:让 agent 发挥自己的审美和创造力来盖建筑。
    // 四步:看(/render)→ 挑料(/palette)→ 草稿(/design_preview,不花材料)→ 真盖(/design_build)。
    // 模组 Infra/RenderHttp.cs、PaletteHttp.cs、DesignHttp.cs、Build/DesignBuild.cs。
    // 设计稿施工和模板盖房是同一个施工器,结束时推的也是 build_template 的 task_done
    const designErr = (e) => {
      const m = String((e && e.message) || e);
      const j = m.indexOf('{');
      if (j >= 0) { try { const o = JSON.parse(m.slice(j)); return o.error || m; } catch {} }
      return m;
    };
    const designBody = (args) => {
      if (args.file) return { file: String(args.file) };
      if (args.design) {
        try { return { design: typeof args.design === 'string' ? JSON.parse(args.design) : args.design }; }
        catch (e) { throw new Error('design 不是合法的 JSON：' + e.message); }
      }
      throw new Error('要给 file（设计稿 JSON 文件的绝对路径）或 design（设计稿 JSON 文本）');
    };
    const asLine = (v) => (typeof v === 'string' ? v : JSON.stringify(v));
    const designPlanText = (plan) => {
      const miss = plan.missing || [];
      const swapWalls = (plan.wild_walls || 0) + (plan.replace_walls === false ? 0 : plan.other_walls || 0);
      return `左上角 (${(plan.top_left || []).join(',')}) ${(plan.size || []).join('×')}，从${plan.start_corner === 'right' ? '右' : '左'}下角起：清 ${plan.clear} 格、砸掉不对的墙 ${swapWalls}、方块 ${plan.tiles}、墙 ${plan.walls}、家具 ${plan.furniture}、敲形状 ${plan.shapes}、刷漆 ${plan.paint} 格${plan.sprayer ? '（身上有喷漆器，放下去就带漆）' : ''}${plan.scrape ? `、刮旧漆 ${plan.scrape} 格${plan.scraper ? '' : '（身上没有漆铲，这几格不会刮）'}` : ''}${miss.length ? '\n缺：' + miss.join('；') : ''}`;
    };
    const designTodo = (plan) => (plan.clear || 0) + (plan.wild_walls || 0) + (plan.replace_walls === false ? 0 : plan.other_walls || 0) + (plan.tiles || 0)
      + (plan.walls || 0) + (plan.furniture || 0) + (plan.shapes || 0) + (plan.paint || 0) + (plan.scraper ? plan.scrape || 0 : 0);
    const siteLine = (s, i) => `${i + 1}. x=${s.x} y=${s.y}：要清 ${s.clear} 格、地面高低差 ${s.uneven}${s.gaps ? `、底下悬空 ${s.gaps} 列` : ''}${s.trees ? `、压到 ${s.trees} 棵树` : ''}${s.liquid ? `、有水 ${s.liquid} 格` : ''}${s.built ? `、**压到别人盖的东西 ${s.built} 格**` : ''}${s.protected ? '、**在保护区里**' : ''}，离你 ${s.dist} 列`;
    const verifyText = (v) => (!v ? '' : v.diff === 0 || v.ok === true ? '\n验收：和设计稿一样。' : `\n验收：有 ${v.diff} 处和设计稿不一样：${(v.cells || []).join('；')}${v.more ? `……还有 ${v.more} 处` : ''}`);

    tctx.tools.register(tool({
      name: 'tb_palette',
      description: '查能用来盖东西的素材（方块、平台、背景墙、家具、油漆）：名字、主色、性质、背包里有几个。设计稿（tb_design）里直接写这里的名字就行（木材、木墙、木椅、木材@深红漆），不用记编号；想知道有哪些料、什么颜色、背包里有什么、哪些算 NPC 房间的椅子桌子光源时用它。只读，不动人。',
      parameters: {
        q: { type: 'string', description: '名字里包含的字（中文或英文内部名），比如 木、砖、椅、chair' },
        kind: { type: 'string', description: 'block / platform / wall / furniture / paint；不给就都查' },
        flag: { type: 'string', description: '按性质筛：house（NPC 认的墙）、room_chair / room_table / room_light / room_door（NPC 房间要的椅子/桌子/光源/门）、glows（发光）、on_floor / hangs / on_wall（放地上/吊着/挂墙）' },
        near: { type: 'string', description: '按主色从近到远排，给 #rrggbb，比如 #8c6239' },
        have: { type: 'boolean', description: 'true 只要背包里有的' },
        limit: { type: 'integer', description: '最多几条，默认 20' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const body = { limit: Math.max(1, Math.min(60, args.limit || 20)) };
        for (const k of ['q', 'kind', 'flag', 'near']) if (args[k]) body[k] = String(args[k]);
        if (args.have) body.have = true;
        let r;
        try { r = await tb('/palette', body); } catch (e) { return TEXT(`素材图鉴：查不了（${designErr(e)}）`); }
        if (Array.isArray(r.paints)) return TEXT('油漆（写在 key 后面，比如 30@13）：\n' + r.paints.map((p) => `@${p.id} ${p.name}${p.have ? `（背包 ${p.have}）` : ''}`).join('、'));
        const lines = (r.entries || []).map((e) => `${e.key}  ${e.name}${e.size ? ` ${e.size[0]}×${e.size[1]}` : ''}  ${e.rgb || ''}${e.have ? `  背包 ${e.have}` : ''}${(e.flags || []).length ? '  [' + e.flags.join(',') + ']' : ''}`);
        return TEXT(`素材图鉴：匹配 ${r.matched} 条，列出 ${lines.length} 条（key  名字  主色  性质）\n${lines.join('\n')}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_design',
      description: [
        '照你自己的设计盖东西。设计稿是一段 JSON（写进文件给 file，或者直接给 design）：',
        '{"size":[宽,高], "legend":{"#":"木材","=":"木平台","o":"木墙","R":"红砖@深红漆","/":"木材:br"}, "tiles":["####","#..#","####"], "walls":["....",".oo.","...."], "objects":[{"key":"木椅","on":[1,2],"facing":"right"},{"key":"火把","at":[2,1]}]}',
        'legend 一个字符对一种素材，直接写物品名（写错了、或者有好几种叫这个名字的，会把候选列给你）；后面加 @漆名 是刷漆（@深红漆），加 :half :bl :br :tl :tr 是半砖和斜坡（两个字母 = 实心直角在哪个角，b 下 t 上 l 左 r 右）；"." 表示这格不管；把一个字符对成 null 是"这格必须空着"（施工会清掉、验收会查），人要走的步道和门洞用它留出三格净高，不然原来在那儿的树叶土块不会清。tiles 是前景（方块、平台）的字符画，walls 是背景墙的字符画，都是一行一个字符串、从上到下，左上角是 (0,0)。objects 是家具：on = 站在那格上面，under = 挂在那格下面，at = 左上角在那格；facing 写 left / right 是朝哪边。',
        'action=preview：不花材料、不动世界。不给 x：摆到空白画布上检查——房间能不能住 NPC 和缺什么、哪件家具悬空、左右对不对称、要哪些材料和油漆各多少，并存一张图。给了 x（y 可以不给）：摆在世界里那个位置看和周围搭不搭（拍完原样放回），告诉你真盖要先清几格。改稿再 preview，满意了再盖。',
        'action=site：这份设计稿放哪合适，在你附近挑几个候选（要清几格、地面平不平、压不压到别人盖的东西）。',
        'action=build：真盖。x、y 是设计稿左上角（用 site 给的或者自己定；不给 y 就把最后一行落在地面上；不给 x 会先给你候选位置）。先 dry=true 看计划和缺料。开工后自己走过去、清场、砸掉不对的墙、从站的那一角往对角一格一格放、摆家具、敲形状、刮掉旧漆（要带漆铲）、刷漆（身上有喷漆器时放下去就带漆，没有就要漆刷刷方块家具、漆滚刷墙）。结束时告诉你和设计稿还有哪几格不一样；同样的参数再跑一次只补缺的。最多等 30 秒，没盖完在后台继续，结束推 build_template 的 task_done。',
        'action=verify：任何时候拿设计稿和世界对一遍（x 用盖的时候的），列出不一样的格（包括要空着却有东西的格、导航在工地附近垫了没拆的方块），并存一张把它们圈红的图。',
        'action=status 看进度，action=stop 停。',
        'NPC 要住的房子盖之前先问玩家。设计稿最大 108×108。',
      ].join('\n'),
      parameters: {
        action: { type: 'string', required: true, description: 'preview / site / build / verify / status / stop' },
        file: { type: 'string', description: '设计稿 JSON 文件的绝对路径（改稿只改文件，不用每次把全文发一遍）' },
        design: { type: 'string', description: '或者直接给设计稿 JSON 文本' },
        x: { type: 'integer', description: '设计稿左上角的列。build、verify 要给；preview 给了就是摆在实地看' },
        y: { type: 'integer', description: '设计稿左上角的行；不给按地面（那里已经盖过这份设计稿的会自己对上）' },
        from: { type: 'string', description: 'build：从哪一角开始放，left / right / auto（默认：人在工地哪半边就是哪边）' },
        dry: { type: 'boolean', description: 'build：true 只看计划和缺料，不开工' },
        noWait: { type: 'boolean', description: 'build：true 发出就返回，用 tb_wait 等 build_template 的 task_done' },
      },
      timeoutMs: NAV_WAIT_MS + 30000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const act = String(args.action || '').trim();
        if (act === 'status') {
          let s;
          try { s = await tb('/design_build_status'); } catch (e) { return TEXT(`照设计盖：读不到状态（${designErr(e)}）`); }
          return TEXT(`照设计盖：${s.running ? '进行中' : s.outcome}${s.reason ? '（' + s.reason + '）' : ''}，${s.template || ''} ${s.steps_done}/${s.steps} 步${s.step ? '，正在：' + s.step : ''}${(s.problems || []).length ? '\n没弄好：' + s.problems.join('；') : ''}`);
        }
        if (act === 'stop') {
          try { await tb('/design_build_stop', {}); } catch (e) { return TEXT(`照设计盖：停不了（${designErr(e)}）`); }
          ev.pending.delete('build_template');
          return TEXT(`照设计盖：已停，${await whereNow()}`);
        }
        if (!['preview', 'site', 'build', 'verify'].includes(act)) return TEXT('照设计盖：action 只能是 preview / site / build / verify / status / stop');
        let body;
        try { body = designBody(args); } catch (e) { return TEXT(`照设计盖：${e.message}`); }
        const sitesText = (r) => ((r.sites || []).length ? r.sites.map(siteLine).join('\n') : '附近没找到能落地的位置（换个地方站，或者自己定 x、y）');
        if (act === 'site') {
          let r;
          try { r = await tb('/design_site', body, 30000); } catch (e) { return TEXT(`选址：没成（${designErr(e)}）`); }
          return TEXT(`这份设计稿（${(r.size || []).join('×')}）在你附近可以放的地方，已按合适程度排好：\n${sitesText(r)}\n想看摆上去的样子：action=preview 带上 x、y；定了就 action=build 带上 x、y。`);
        }
        if (act === 'verify') {
          if (args.x == null) return TEXT('验收：要给 x（盖的时候用的那一列）');
          const vb = { ...body, x: args.x };
          if (args.y != null) vb.y = args.y;
          let r;
          try { r = await tb('/design_verify', vb, 60000); } catch (e) { return TEXT(`验收：没成（${designErr(e)}）`); }
          return TEXT(`验收（左上角 ${(r.top_left || []).join(',')}）：${r.same ? '和设计稿一样。' : `有 ${r.diff} 处不一样：\n${(r.cells || []).join('\n')}${r.more ? `\n……还有 ${r.more} 处` : ''}`}${r.file ? `\n图：${r.file}${r.same ? '' : '（红框圈的就是不一样的格）'}` : ''}${r.same ? '' : '\n同样的参数再 action=build 一次会补它们。'}`);
        }
        if (act === 'preview') {
          if (args.x != null) { body.x = args.x; if (args.y != null) body.y = args.y; }
          let r;
          try { r = await tb('/design_preview', body, 60000); } catch (e) { return TEXT(`设计稿预览：没成（${designErr(e)}）`); }
          const d = r.design || {};
          const rooms = (r.rooms || []).map((m, i) => `房间 ${i + 1}${m.bounds ? ` [${m.bounds.join(',')}]` : ''}：${m.ok ? '能住 NPC' : '不能住（' + (m.why || '缺 ' + (m.missing || []).join('、')) + '）'}`);
          const mats = (r.materials || []).map((m) => `${m.name}×${m.need}${(m.have || 0) < m.need ? `（背包 ${m.have || 0}，缺 ${m.need - (m.have || 0)}）` : ''}`);
          const paints = (r.paints || []).map((p) => `${p.name}×${p.need}${(p.have || 0) < p.need ? `（缺 ${p.need - (p.have || 0)}）` : ''}`);
          const sym = r.symmetry || {};
          const lines = [
            `设计稿预览：${d.w}×${d.h}，方块 ${d.tiles}、墙 ${d.walls}、家具 ${d.objects}`,
            r.site ? `摆在实地：左上角落在 (${r.site.top_left.join(',')})，真盖要先清 ${r.site.clear} 格。满意就 action=build 带上这个 x、y。` : '',
            r.resolved ? '名字认成了：' + Object.entries(r.resolved).map(([k, v]) => `${k} → ${v}`).join('、') : '',
            (r.warnings || []).length ? '写法有问题：' + r.warnings.map(asLine).join('；') : '',
            (r.unsupported || []).length ? '悬空的家具：' + r.unsupported.map(asLine).join('；') : '',
            rooms.length ? rooms.join('\n') : '里面没有围起来的房间',
            sym.match != null ? `左右对称 ${Math.round(sym.match * 100)}%${(sym.uneven || []).length ? '，不对称的格：' + sym.uneven.slice(0, 12).map((c) => `(${c.join(',')})`).join(' ') : ''}` : '',
            mats.length ? '材料：' + mats.join('、') : '',
            paints.length ? '油漆：' + paints.join('、') : '',
            `图：${r.file}（${r.site ? '标尺是世界格坐标，四周是原来的环境' : '图上标尺的数字就是设计稿的列和行'}）`,
          ].filter(Boolean);
          return TEXT(lines.join('\n'));
        }
        if (args.x == null) {
          // 没说放哪:放哪由它定,把候选给它
          let r;
          try { r = await tb('/design_site', body, 30000); } catch (e) { return TEXT(`照设计盖：还没说放哪（要给 x），找候选位置也没成（${designErr(e)}）`); }
          return TEXT(`照设计盖：还没说放哪。附近可以放的地方，已按合适程度排好：\n${sitesText(r)}\n挑一个，把它的 x、y 带上再 action=build（想先看样子就 action=preview 带上 x、y）。`);
        }
        body.x = args.x;
        if (args.y != null) body.y = args.y;
        if (args.from) body.from = String(args.from);
        // 先干跑:缺料、已经盖好这两种情况不用等到开工才知道(开工被拒时错误信息还会被截短)
        let dryR;
        try { dryR = await tb('/design_build', { ...body, dry: true }, 30000); } catch (e) { return TEXT(`照设计盖：没开始（${designErr(e)}）`); }
        const plan = (dryR.status && dryR.status.plan) || dryR.plan || {};
        const planText = designPlanText(plan);
        if (args.dry) return TEXT(`照设计盖的计划（没开工）：${planText}`);
        if ((plan.missing || []).length) return TEXT(`照设计盖：材料不够，没开工。${planText}`);
        if (!designTodo(plan)) return TEXT(`照设计盖：那里没有要做的了。${planText}`);
        try { await tb('/design_build', body, 30000); } catch (e) { return TEXT(`照设计盖：没开始（${designErr(e)}）`); }
        if (args.noWait) { ev.pending.add('build_template'); return TEXT(`照设计盖：已开工，${planText}。结束时会来一条 build_template 的 task_done，中途看 tb_design action=status`); }
        const d = await waitDone('/design_build_status', TASK_BLOCK_MS, exec.signal);
        if (d.aborted) { try { await tb('/design_build_stop', {}); } catch {} return TEXT(`照设计盖：**已取消**，${await whereNow()}`); }
        if (d.timeout) { ev.pending.add('build_template'); return TEXT(`照设计盖：${TASK_BLOCK_MS / 1000} 秒还没盖完，${planText}，${HANDOFF_NOTE('build_template', '/design_build_status')}，${await whereNow()}`); }
        return TEXT(`照设计盖：${d.outcome}${d.reason ? '（' + d.reason + '）' : ''}，${d.steps_done}/${d.steps} 步，用时 ${d.seconds} 秒${(d.problems || []).length ? '\n没弄好：' + d.problems.join('；') : ''}${verifyText(d.plan && d.plan.verify)}${(d.problems || []).length || (d.plan && d.plan.verify && d.plan.verify.diff) ? '\n（同样的参数再跑一次只补缺的；想看圈出来的图用 action=verify）' : ''}
${await whereNow()}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_render',
      description: '把世界里一块矩形区域画成一张 PNG（和游戏里看到的一样，四周带格坐标标尺），返回图片文件路径。盖完想看成品、动工前想看一片地长什么样时用。light=full 全亮（默认），real 是真实光照（配 time=night 能看火把照到哪）。联机时离人太远、没从服务器收到的地方是空的。只读，不动人；看不了图片就用 tb_grid。',
      parameters: {
        x0: { type: 'integer', required: true, description: '左上角的列' },
        y0: { type: 'integer', required: true, description: '左上角的行' },
        x1: { type: 'integer', required: true, description: '右下角的列' },
        y1: { type: 'integer', required: true, description: '右下角的行' },
        light: { type: 'string', description: 'full（默认，全亮）/ real（真实光照）' },
        time: { type: 'string', description: 'current / day / night / dawn / dusk；real 光照时有用' },
        name: { type: 'string', description: '图片文件名（不带 .png）；不给自动起' },
      },
      timeoutMs: 90000,
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const body = { x0: args.x0, y0: args.y0, x1: args.x1, y1: args.y1 };
        for (const k of ['light', 'time', 'name']) if (args[k]) body[k] = String(args[k]);
        let r;
        try { r = await tb('/render', body, 80000); } catch (e) { return TEXT(`画图：没成（${designErr(e)}）`); }
        const a = r.area || {};
        return TEXT(`画好了：${r.file}\n${a.w}×${a.h} 格，每格 ${r.px_per_tile} 像素。${r.how_to_read || ''}${r.unloaded ? '\n注意：这块有没从服务器收到的区块，那部分是空的，人走近了再画。' : ''}`);
      },
    }));

    // 撒旦军队(旧日军团)。模组 Flow/Dd2Defense.cs
    // 接口 /dd2_check /dd2_scan /dd2_start /dd2_status /dd2_stop;推送 dd2 事件(每波、水晶血、人死了、弹药)和 task_done(dd2)
    const dd2Err = (e) => {
      const m = String((e && e.message) || e);
      const j = m.indexOf('{');
      if (j >= 0) { try { const o = JSON.parse(m.slice(j)); return o.detail || o.error || m; } catch {} }
      return m;
    };
    const dd2Line = (s) => {
      const c = Array.isArray(s.crystal) ? `水晶 ${s.crystal[0]}/${s.crystal[1]}` : '水晶没了';
      const sen = Array.isArray(s.sentries) ? `哨兵 ${s.sentries[0]} 个` : '';
      return `第${s.wave}/${s.waves}波 ${c}，场上怪 ${s.foes}，${sen}，以太魔力 ${s.mana}，奖章 ${s.medals}（这场 +${s.medals_gained}），死了 ${s.deaths} 次，阶段 ${s.phase_cn || s.phase}${s.break_left_s > 0 ? `，波间休息还剩 ${s.break_left_s} 秒` : ''}`;
    };
    tctx.tools.register(tool({
      name: 'tb_dd2',
      description: '撒旦军队（旧日军团）一条龙，**打撒旦军队只用这个**。action=check：只读，看场地（原版要求水晶座左右各 60 格实心地面，平台不算）、难度（T几、几波、水晶血）、酒馆老板在不在、钱、背包里的埃特尼亚水晶/水晶座/哨兵/以太魔力/奖章、枪还有多少子弹。action=start：缺水晶座、水晶就去酒馆老板那买 → 放座子 → 右键开打 → 守（堵门往外推、哪边的怪过半就去哪边、怪比人先到水晶就提前回防、以太魔力优先捡、够 10 个就在出怪口放哨兵，事件里哨兵不限个数）→ 波间捡奖章和路上的魔力，捡完才跳过休息 → 打完捡东西。一场约 10 分钟，发出就返回，结束推送 dd2 的 task_done（tb_wait types=dd2 等）；每波开始、水晶血掉到一半和四分之一、人死了、子弹不够都会推 dd2 事件。action=status：第几波、水晶血、哨兵、魔力、奖章。action=stop：停自动流程（原版事件停不掉，水晶照样挨打）。进行中别 /combat off、别开狩猎、别 tb_nav 跑远，原版不让在那片挖放方块。水晶碎了不会自己再开，要不要再打先问玩家（一个水晶 1 金）。',
      parameters: {
        action: { type: 'string', required: true, description: 'check / start / status / stop' },
        site: { type: 'string', description: '场地名，比如 战斗平台1；不给先挑战斗平台、再挑大战斗平台，按远近' },
        x: { type: 'integer', description: '水晶座中间那一列（和 y 一起给就不自动选位）' },
        y: { type: 'integer', description: '水晶座最底下那一行' },
        crystals: { type: 'integer', description: '身上没埃特尼亚水晶时买几个，默认 1' },
        force: { type: 'boolean', description: 'true：有别的入侵、血月、日食也照开（默认不开）' },
        sentry_item: { type: 'integer', description: '指定放哪种哨兵（物品 id），不给按身上有的轮着放' },
      },
      timeoutMs: 60000,
      output: TEXT_OUT,
      async execute(args) {
        const act = String(args.action || '').trim();
        const where = {};
        if (args.site) where.site = String(args.site);
        if (args.x != null && args.y != null) { where.x = args.x; where.y = args.y; }
        if (act === 'check') {
          let r;
          try { r = await tb('/dd2_check', where); } catch (e) { return TEXT(`撒旦军队检查：没成（${dd2Err(e)}）`); }
          const w = r.walker || {};
          const lines = [
            `难度 T${r.tier}（${r.difficulty}），${r.waves} 波，每波要 ${(r.need || []).join('/')} 分（每只怪 ${r.points_per_kill} 分），水晶 ${r.crystal_life} 血；奖章：${r.medals}`,
            r.site !== null && r.site !== undefined
              ? `场地 ${r.site || '（不在场地里）'}，水晶座 (${(r.click || []).join(',')})${r.stand_placed ? ' 已放' : ' 还没放'}；原版场地检查 ${w.ok ? '能过' : '过不了'}：左边能走 ${w.left} 格、右边 ${w.right} 格（各要 ${w.need_each}），两个门预计在 (${(w.portal_left || []).join(',')}) 和 (${(w.portal_right || []).join(',')})${w.ok ? '' : '。' + w.why}`
              : `场地：${r.site_why || '没找到'}`,
            `酒馆老板：${r.bartender ? `在 (${r.bartender.at.join(',')})` : (r.bartender_saved ? '现在不在' : '世界里还没有（打过世吞/克脑后在野外救醒昏迷的他）')}；${r.bartender_gift || ''}；钱 ${r.money}，水晶约 ${r.crystal_price}`,
            `背包：埃特尼亚水晶 ${r.bag?.crystal ?? 0}、水晶座 ${r.bag?.stand ?? 0}、以太魔力 ${r.bag?.mana ?? 0}、奖章 ${r.bag?.medal ?? 0}；哨兵 ${(r.bag?.sentries || []).join('、') || '没有'}`,
            `子弹：${(r.ammo || []).map((a) => `${a.gun} ${a.left > 100000 ? '无限' : a.left + ' 发'}`).join('，') || '热键栏没有要子弹的枪'}${(r.ammo || []).some((a) => a.left < 1000) ? '（七波很费子弹，不到 1000 发先补）' : ''}`,
            (r.stands_in_world || []).length
              ? `世界里已有水晶座：${r.stands_in_world.map((s) => `(${s.join(',')})`).join('、')}（只留一个，不放第二个；要在那打就把 x,y 给成这个点）`
              : '世界里还没有水晶座',
            r.other_events ? `现在有别的事件：${r.other_events}（start 会拒绝，要开给 force）` : '',
            r.ongoing && r.live ? `正在打：第 ${r.live.wave} 波，水晶 ${(r.live.crystal || []).join('/')}` : '',
          ].filter(Boolean);
          return TEXT('撒旦军队检查：\n' + lines.join('\n'));
        }
        if (act === 'start') {
          const body = { ...where };
          if (args.crystals != null) body.crystals = args.crystals;
          if (args.force) body.force = true;
          if (args.sentry_item != null) body.sentry_item = args.sentry_item;
          let r;
          try { r = await tb('/dd2_start', body); } catch (e) { return TEXT(`撒旦军队：没开始（${dd2Err(e)}）`); }
          ev.pending.add('dd2');
          const s = r.status || {};
          return TEXT(`撒旦军队：已开始，在后台打（一场约 10 分钟）。${(s.log || []).slice(-2).join('；')}\n每波开始、水晶血掉到一半/四分之一、人死了会推 dd2 事件；打完推 dd2 的 task_done，用 tb_wait types=dd2 seconds=280 等。中途看 tb_dd2 action=status。`);
        }
        if (act === 'status') {
          let s;
          try { s = await tb('/dd2_status'); } catch (e) { return TEXT(`撒旦军队状态：读不到（${dd2Err(e)}）`); }
          const head = s.running ? `撒旦军队进行中：${dd2Line(s)}` : `撒旦军队没在跑（上一场 ${s.outcome}${s.reason ? '：' + s.reason : ''}）`;
          return TEXT([head, ...(s.waves_log || []).slice(-3), ...(s.log || []).slice(-3)].join('\n'));
        }
        if (act === 'stop') {
          let s;
          try { s = await tb('/dd2_stop', {}); } catch (e) { return TEXT(`撒旦军队：停不了（${dd2Err(e)}）`); }
          ev.pending.delete('dd2');
          return TEXT(`撒旦军队：自动流程已停（${s.reason || s.outcome}）。原版事件停不掉，水晶照样挨打，${await whereNow()}`);
        }
        return TEXT('撒旦军队：action 只能是 check / start / status / stop');
      },
    }));

    // 让 agent 自己判断下一步干什么:模组只告诉它能做什么,做哪件由它自己决定。
    // agent 主动查为主(防止过度被动调用),idle 只推一次。模组 /situation 只列事实、不排序(Infra/Situation.cs)
    tctx.tools.register(tool({
      name: 'tb_situation',
      description: '手上没事、想决定下一步时调用：列出现在能做的事（前置够不够、大概多久、危险、能得到什么）、差一步的事和缺什么、下几个 boss 的召唤条件、队友在哪在干什么、昼夜和要等的事。只读，不动人。做哪件你自己定。',
      parameters: {},
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute() {
        const r = await tb('/situation');
        if (!r || r.ok === false) return TEXT(`局势简报没拿到：${(r && (r.error || r.reason)) || '没回应'}`);
        return TEXT(r.text || r._raw || '（简报是空的）');
      },
    }));

    // 刚进游戏先知道自己身上有什么、穿了什么、世界里已经有什么,就不会重复做(比如重复建场地)。
    // 模组 /loadout(Infra/Loadout.cs):更好的体验规则按配置现读 + 身上 + 世界里已有的场地/地点/晶塔/NPC
    tctx.tools.register(tool({
      name: 'tb_loadout',
      description: '开局盘点（进游戏第一件事、上下文压缩后用 full=true；30 分钟内再调只回和上次比变了的那几项）：更好的体验的规则（几瓶算无尽、召唤物不消耗、邪恶不蔓延，按服务器配置现读）、你穿的头身腿和饰品、武器、镐斧锤、钩爪翅膀坐骑魔镜、回血药/绳/平台/火把/方块、召唤物、无尽 buff 和差几瓶、材料、能放的家具和工作站、存钱罐/虚空袋里有什么；再加世界里已经有的：出生点和床、建好的和没建完的场地、录过的地点（直通车井、肉山平台……）、晶塔、住着的 NPC。只读，不动人。建东西、做装备之前先看这里，已有的别重做。',
      parameters: {
        full: { type: 'boolean', description: 'true 给全文。默认：30 分钟内调过就只回和上次比变了的那几项；上下文压缩后要 full=true' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const r = await tb('/loadout');
        if (!r || r.ok === false) return TEXT(`盘点没拿到：${(r && (r.error || r.reason)) || '没回应'}（旧包没有 /loadout 就用 tb_observe）`);
        const text = r.text || r._raw || '';
        if (!text) return TEXT('（盘点是空的）');
        return TEXT(loadoutDiff(text, args && (args.full === true || args.full === 'true')));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_combat_log',
      description: '看自动战斗有没有出手、有没有把人带走。每场战斗记开打、换目标、导航让路，收手那条写着从哪到哪、挪动归属：导航走的、战斗走位带的、其他（掉落、被撞）。since 填上次结果里的 next 只看新的，可以反复调来盯着；不给就看最近 limit 条。也报现在是不是正在打。只读。',
      parameters: {
        since: { type: 'integer', description: '上次结果里的 next，只看这之后的，可选' },
        limit: { type: 'integer', description: '最多几条，默认 20' },
      },
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args) {
        const r = await tb('/combat_log', { since: args.since ?? 0, limit: args.limit ?? 20 });
        const s = r.state || {};
        const now = s.fighting
          ? `正在打${s.target ? ` ${s.target}` : ''}，${s.seconds} 秒，从 (${s.start}) 到 (${s.pos})，离开打处 ${s.away} 格；挪动归属 导航 ${s.moved_by_nav} 格 战斗走位 ${s.moved_by_fight} 格 其他 ${s.moved_other} 格${s.nav_paused ? '，导航正让路' : ''}`
          : `现在没在打，脚在 (${s.pos})`;
        const lines = (r.entries || []).map((e) => `#${e.seq} ${e.kind} (${e.pos}) ${e.text}`);
        return TEXT([now, ...(lines.length ? lines : ['没有新记录']), `下次 since=${r.next}`].join('\n'));
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_fight',
      description: '攻击附近的敌人。可选指定目标类型。',
      parameters: {
        type: { type: 'integer', description: 'NPC type，可选' },
      },
      timeoutMs: 60000,
      output: TEXT_OUT,
      async execute(args) {
        const r = await tb('/fight', args.type ? { type: args.type } : {});
        return TEXT(`战斗：${JSON.stringify(r)}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_halt',
      description: '立即停止正在进行的动作（导航、挖掘、建造）。自动战斗不受影响，会继续还手。',
      parameters: {},
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute() {
        await tb('/halt');
        // /halt 下一帧才生效，还会把自动战斗切成手动。自动战斗任何时候都不能关，等它执行完切回来
        await new Promise((r) => setTimeout(r, 200));
        await tb('/manual', { on: false });
        return TEXT('已停止导航、挖掘和建造，自动战斗还开着');
      },
    }));

    // ---- 连哪个游戏 / 一键联机 ----
    // 这几个不走 tool():它们会换 BASE,不能在调用前后按旧地址对表、取事件
    const plainTool = (opts) => {
      const run = opts.execute;
      const { params, intKeys } = looseIntParams(opts.parameters);
      return defineTool({
        ...opts,
        parameters: params,
        async execute(rawArgs, exec) {
          const { args, bad } = coerceInts(rawArgs, intKeys);
          if (bad) return TEXT(`${opts.name}：参数不对，${bad}`);
          if (exec && exec.agent && exec.agent.id) ev.sessionId = exec.agent.id;
          return run.call(this, args, exec);
        },
      });
    };

    tctx.tools.register(plainTool({
      name: 'tb_connect',
      description: '看或换现在连的游戏。不带参数：报现在连的地址、角色在不在世界里。port=17879 或 base="http://127.0.0.1:17879"：改连那个 AiTerra 客户端（换完事件从头对表）。ai=2：连 tb_mp_start 开的第 2 个 AI 客户端（按上次开联机记下的端口）。联机时每个 AI 客户端要有自己的 agent，一个会话只控一个角色。',
      parameters: {
        port: { type: 'integer', description: '本机端口，例如 17879' },
        base: { type: 'string', description: '完整地址，例如 http://127.0.0.1:17879（和 port 二选一）' },
        ai: { type: 'integer', description: '连一键联机开的第几个 AI 客户端（1 起）' },
      },
      output: TEXT_OUT,
      async execute(args) {
        let target = null;
        if (args.base) target = String(args.base).trim();
        else if (Number.isFinite(args.port)) target = `http://127.0.0.1:${args.port}`;
        else if (Number.isFinite(args.ai)) {
          const last = readMpLast();
          const a = last && last.Ai.find((x, i) => (Number(String(x.Dir || '').replace(/\D/g, '')) || i + 1) === args.ai);
          if (!a) return TEXT(`没找到第 ${args.ai} 个 AI 客户端：${last ? `上次开联机只有 ${last.Ai.map((x) => `${x.Dir}(${x.Http})`).join('、')}` : `${mpRootDir()} 里没有 mp-last.json，还没用 tb_mp_start 开过联机`}`);
          target = `http://127.0.0.1:${a.Http}`;
        }
        if (!target) return TEXT(`现在连 ${await probeBase()}`);
        if (!/^https?:\/\//i.test(target)) target = `http://${target}`;
        return TEXT(`改连 ${await switchBase(target)}`);
      },
    }));

    tctx.tools.register(plainTool({
      name: 'tb_mp_start',
      description: '一键开本机联机（只支持 Windows + Steam 版 tModLoader）：调 AiTerra 仓库的 tools/mp/start-mp.ps1，开 1 个专用服务器 + ai_count 个 AI 客户端（各自存档目录、各自 HTTP 端口 http_base、http_base+1…，窗口静音），human=true 再开一个给真人玩的窗口（那个窗口 AI 不接管）。世界不存在就按 world_size/difficulty/seed 新建，角色不存在就自动建。要等模组加载、建世界、进服，**几分钟**。开好后本插件自动改连第 connect 个 AI（默认 1，0 不改），其余 AI 要各配一个 agent（另一个 DSH 配置里把插件 port 设成它的端口，或那边 tb_connect ai=k）。端口被占用（比如已经开着一个游戏）会直接报错，换 http_base/server_port。点停止只停脚本，已经开起来的游戏窗口不关，用 tb_mp_stop。',
      parameters: {
        ai_count: { type: 'integer', description: 'AI 客户端个数 1~4，默认 2' },
        ai_names: { type: 'string', description: 'AI 角色名，逗号分开，默认 AI-1,AI-2…（角色已存在时不改名）' },
        world: { type: 'string', description: '世界名，默认 AiTerraWorld' },
        world_size: { type: 'integer', description: '新建世界大小：1 小 2 中 3 大，默认 2' },
        difficulty: { type: 'integer', description: '新建世界难度：0 经典 1 专家 2 大师 3 旅行，默认 0' },
        seed: { type: 'string', description: '新建世界的种子，可选' },
        human: { type: 'boolean', description: '再开一个真人玩的窗口，默认不开' },
        human_name: { type: 'string', description: '真人窗口新建角色的名字，默认 Player' },
        human_player: { type: 'string', description: '真人用已有角色：.plr 文件完整路径' },
        keep_sound: { type: 'boolean', description: 'AI 窗口不静音' },
        server_port: { type: 'integer', description: '服务器端口，默认 7777' },
        http_base: { type: 'integer', description: '第 1 个 AI 的 HTTP 端口，后面的依次 +1，默认 17878' },
        root: { type: 'string', description: '联机存档总目录，默认 文档\\My Games\\Terraria\\AiTerra-MP' },
        source_dir: { type: 'string', description: '从哪个 tModLoader 存档目录拷模组和设置（只读不改），默认 文档\\My Games\\Terraria\\tModLoader' },
        join_timeout: { type: 'integer', description: '等 AI 进世界最多几秒，默认 240' },
        connect: { type: 'integer', description: '开好后本插件连第几个 AI，默认 1，0 不改连' },
      },
      timeoutMs: 1800000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const join = Number.isFinite(args.join_timeout) ? args.join_timeout : 240;
        const names = args.ai_names ? String(args.ai_names).split(/[,，、]/).map((s) => s.trim()).filter(Boolean) : null;
        const pairs = [
          ['-AiCount', args.ai_count], ['-AiNames', names], ['-World', args.world], ['-WorldSize', args.world_size],
          ['-Difficulty', args.difficulty], ['-Seed', args.seed], ['-Human', args.human === true], ['-HumanName', args.human_name],
          ['-HumanPlayer', args.human_player], ['-KeepSound', args.keep_sound === true], ['-ServerPort', args.server_port],
          ['-HttpBase', args.http_base], ['-Root', args.root], ['-SourceDir', args.source_dir], ['-JoinTimeout', args.join_timeout],
        ];
        if (args.root) mp.root = String(args.root);
        const r = await runMpScript(pairs, { timeoutMs: (join + 900) * 1000, signal: exec && exec.signal });
        const log = tailLines(r.out, 25);
        if (r.aborted) return TEXT(`开联机：已取消（只停了脚本，已经开起来的窗口还在，tb_mp_status 看、tb_mp_stop 关）\n${log}`);
        if (r.timeout) return TEXT(`开联机：脚本 ${join + 900} 秒没跑完，已停脚本（窗口可能还在，tb_mp_status 看）\n${log}`);
        if (!r.ok) return TEXT(`开联机失败（退出码 ${r.code}）：\n${log}`);
        // 已经在跑时脚本只打一行 already running 就正常退出(退出码 0),不重开;AI 地址从 mp-last.json 读
        const already = /already running under /i.test(r.out);
        // 没进世界的 AI 脚本只打 WARNING 行,最后照样打 ready,要按 WARNING 判断
        const notIn = [...String(r.out).matchAll(/WARNING: (AI\d+) is not in the world/g)].map((m) => m[1]);
        let clients = already ? [] : parseMpClients(r.out);
        if (!clients.length) { const last = readMpLast(); if (last) clients = last.Ai.map((a, i) => ({ k: i + 1, name: a.Name, base: `http://127.0.0.1:${a.Http}` })); }
        const k = Number.isFinite(args.connect) ? args.connect : 1;
        const pick = k > 0 ? clients.find((c) => c.k === k) : null;
        const conn = pick ? `\n本插件改连 AI${k}：${await switchBase(pick.base)}` : (k > 0 ? `\n没认出第 ${k} 个 AI 的地址，本插件还连 ${BASE}` : '');
        const others = clients.filter((c) => c !== pick).map((c) => `${c.name} ${c.base}`);
        const head = already ? '开联机：已经开着了，没有重开（要重开先 tb_mp_stop）'
          : notIn.length ? `开联机：服务器开好了，但 ${notIn.join('、')} 没进世界（看它的窗口：多人模式 → 通过 IP 加入 → 127.0.0.1 和服务器端口；也可以 tb_mp_stop 后重开）`
          : '开联机：好了';
        return TEXT(`${head}\n${log}${conn}${others.length ? `\n其余 AI 要各配一个 agent：${others.join('；')}` : ''}`);
      },
    }));

    tctx.tools.register(plainTool({
      name: 'tb_mp_status',
      description: '看一键联机开的进程（服务器、各 AI 客户端、真人窗口）、每个 AI 的 HTTP 端口在不在听、本插件现在连哪个。save=true 让服务器马上存一次世界。',
      parameters: {
        save: { type: 'boolean', description: 'true 时马上存世界' },
        root: { type: 'string', description: '联机存档总目录，tb_mp_start 时给过别的 root 才要写' },
      },
      timeoutMs: 120000,
      output: TEXT_OUT,
      isConcurrencySafe: () => true,
      async execute(args, exec) {
        const r = await runMpScript([[args.save === true ? '-Save' : '-Status', true], ['-Root', args.root]], { timeoutMs: 90000, signal: exec && exec.signal });
        return TEXT(`${tailLines(r.out, 30) || '（没有输出）'}${r.ok ? '' : `\n（脚本退出码 ${r.code}）`}\n本插件现在连 ${BASE}`);
      },
    }));

    tctx.tools.register(plainTool({
      name: 'tb_mp_stop',
      description: '关掉一键联机：先存世界，AI 客户端存角色退出，再停服务器。真人窗口还开着时不关，要真人先在自己窗口里存档退出；force=true 连真人窗口一起强关（真人角色不存）。',
      parameters: {
        force: { type: 'boolean', description: 'true 时真人窗口也强关，不存真人角色' },
        root: { type: 'string', description: '联机存档总目录，tb_mp_start 时给过别的 root 才要写' },
      },
      timeoutMs: 180000,
      output: TEXT_OUT,
      async execute(args, exec) {
        const r = await runMpScript([['-Stop', true], ['-Force', args.force === true], ['-Root', args.root]], { timeoutMs: 150000, signal: exec && exec.signal });
        if (r.ok) resetEventState();
        return TEXT(`${r.ok ? '关联机：' : `关联机没跑完（退出码 ${r.code}）：`}\n${tailLines(r.out, 30) || '（没有输出）'}`);
      },
    }));

    tctx.tools.register(tool({
      name: 'tb_call',
      description: '直接调用 AiTerra 的任意 HTTP 原语（高级）。path 以 / 开头，body 可选 JSON 对象。/hunt 的回包默认精简（寻路失败只给总数和按原因分类、去掉固定配置），要明细加 full=true。',
      parameters: {
        path: { type: 'string', required: true },
        body: { type: 'string', description: 'JSON 字符串，可选' },
        full: { type: 'boolean', description: '回包原样给，不精简。默认 /hunt 的 nav_fail_log 只给失败总数和按原因分类，明细要 full=true' },
      },
      timeoutMs: 60000,
      output: TEXT_OUT,
      async execute(args) {
        const payload = args.body ? JSON.parse(args.body) : null;
        // 直接 POST 一个宏任务(/arena_build、/gem_farm…)也记成「等它结束」:结束时自动推送、tb_wait types=任务名 能等到
        const pathName = String(args.path || '').replace(/^\//, '').split(/[?/]/)[0];
        // 接口名和任务名不一样的按 PATH_TASK 对;帮挖直通车({"help":true})等的是 hell_help;
        // 自己直接发的零碎动作(/place、/item_use…)也是自己的任务,结束了要叫醒
        let task = PATH_TASK[pathName] || pathName;
        if (task === 'hellevator' && payload && payload.help === true) task = 'hell_help';
        const track = payload && MACRO_TASKS.has(task);
        if (track) addPending(task);
        const callT0 = Date.now();
        // 【tb_call 直接发的导航也算自己那趟】:不然 tb_call /nav_recede、/nav2/go、/arena_go 走到了的 nav_done
        // 会被当成别的寻路折掉,不推(只有 tb_nav 会记「在等导航」)
        const navPath = /^\/?(nav_recede|nav2\/go|arena_go)\b/.test(String(args.path || ''));
        if (navPath && payload) {
          const gx = payload.gx ?? payload.x, gy = payload.gy ?? payload.y;
          ev.navSeen = false; ev.navPending = true; ev.navT0 = Date.now();
          ev.navGoal = gx != null && gy != null && !/arena_go/.test(args.path) ? [gx, gy] : null;
        }
        let r;
        try { r = await tb(args.path, payload, 30000); }
        catch (e) { if (track) { ev.pending.delete(task); ev.pendingAt.delete(task); } throw e; }
        // 没接单、或者只是问价(/reforge {"quote":true}):不算在等
        if (track && r && (r.ok === false || r.accepted === false || r.quote === true || r.preview === true)) { ev.pending.delete(task); ev.pendingAt.delete(task); }
        // 正常挖的 /hellevator 被模组转成了帮挖(队友在挖同一口井):等的是 hell_help
        if (track && task === 'hellevator' && r && r.switched_to_help) { ev.pending.delete('hellevator'); ev.pendingAt.delete('hellevator'); addPending('hell_help'); }
        // 零碎动作(/place、/item_use…)模组真接了单(accepted、没转给别的接口)才记:/item_use 不给格子转 /use_item 当场就用完,不会有结束事件
        if (!track && payload && r && r.accepted === true && !r.redirected && STEP_TASKS.has(task)) addPending(task);
        // 模组接了单、插件不认识这个名字:认领接下来第一个开始的顶层任务(见 annotate)
        else if (!track && payload && r && r.accepted === true) ev.claim = { t0: callT0, path: pathName, used: false };
        const fullOut = args.full === true || args.full === 'true';
        if (!fullOut && pathName === 'hunt' && r && typeof r === 'object') return TEXT(compactHunt(r));
        return TEXT(JSON.stringify(r).slice(0, 3000));
      },
    }));
  });
}
