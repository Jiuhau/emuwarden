// 插件页脚本和样式：按中控台插件约定登记，用假外壳跑。node --test tests/console_plugin.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { runInNewContext } from 'node:vm';

const read = (name) => readFileSync(new URL('../console-plugin/' + name, import.meta.url), 'utf8');

function load({ opener = false, active = true, formatDuration = () => '1分钟' } = {}) {
  const elements = {};
  const element = () => {
    const el = { innerHTML: '', textContent: '', className: '', style: {}, listeners: {}, addEventListener(type, fn) { this.listeners[type] = fn; } };
    return el;
  };
  const factories = {};
  const context = {
    window: { Console: { register: (id, factory) => { factories[id] = factory; } } },
    document: { getElementById: (id) => (elements[id] ??= element()), addEventListener() {}, hidden: false },
    setInterval() {},
  };
  runInNewContext(read('ui/emulators.js'), context);
  const asked = [], opened = [], topbars = [], readiness = [];
  let data = null;
  const host = {
    esc: (s) => String(s ?? ''), formatClock: String, formatFullTime: String, formatDuration,
    isActive: (page) => active && page === 'emulators', renderSidebar() {},
    topbar: { set: (spec) => { if (active) topbars.push(spec); return active; } },
    canOpenTask: (options) => { readiness.push(options?.ready); return opener; },
    openTask: (task) => opened.push(task),
    data: { get: async (path) => { asked.push(path); return data; } },
  };
  const instance = factories.emulators(host);
  return {
    elements, asked, opened, topbars, readiness, instance,
    async enter(value) { data = value; instance.pages.emulators.enter(); await new Promise(setImmediate); return elements['view-emulators'].innerHTML; },
  };
}

const snapshot = (ownership = {}, runningTasks = []) => ({
  ok: true, at: 1, serviceOk: true, schedulerOk: false, schedulerError: '', summary: { total: 1, running: 1, held: 1 },
  devices: [{ device: 'ld:0', kind: 'ld', name: '甲', running: true, runningTasks, queuedTasks: [],
    ownership: { ok: true, state: 'held', window: '', taskLabel: 'Codex（demo）', ...ownership } }],
});
const TASK = [{ id: 't1', name: '任务' }];

test('读自己的数据接口；没装调度程序时不提它，操作者显示为客户端名', async () => {
  const page = load();
  const html = await page.enter(snapshot());
  assert.deepEqual(page.asked, ['emulators']);
  assert.match(html, /Codex（demo）/);
  assert.doesNotMatch(html, /后台派活程序/);
});

test('现在能打开任务才显示跳到任务的入口', async () => {
  const without = await load().enter(snapshot({}, TASK));
  assert.match(without, /emu-task-chip static/);
  assert.doesNotMatch(without, /data-emu-task=/);

  const page = load({ opener: true });
  assert.match(await page.enter(snapshot({}, TASK)), /data-emu-task="t1"/);
  page.elements['view-emulators'].listeners.click({
    target: { closest: (selector) => (selector === '[data-emu-task]' ? { getAttribute: () => 't1' } : null) },
  });
  assert.deepEqual(page.opened, ['t1']);
  assert.deepEqual([...new Set(page.readiness)], [true]);   // 要问「现在能不能直接打开」，不是「有没有人提供」
});

test('顶栏的小标签和刷新按钮交给外壳', async () => {
  const page = load();
  await page.enter(snapshot());
  const { pill, actions } = page.topbars.at(-1);
  assert.equal(pill.tone, 'live');
  assert.equal(pill.text, '更新于 1 · 共 1 台，1 台开机，1 台占用中');
  assert.match(actions, /id="topRefreshEmulatorsBtn"[\s\S]*<span>刷新<\/span>/);
});

test('最近的拦截和绕过列在清单下面；没有就不显示这一块', async () => {
  assert.doesNotMatch(await load().enter(snapshot()), /最近的拦截和绕过/);
  const html = await load().enter({ ...snapshot(), events: [
    { at: 5, kind: 'block', kindLabel: '拦截', device: 'ld:0', who: '乙', text: '操作屏幕：甲 占用中', repeat: 2 },
    { at: 4, kind: 'bypass', kindLabel: '绕过管家', device: '-', who: '丙', text: '端口 5099 上另有 adb 服务', repeat: 0 },
  ] });
  const block = html.slice(html.indexOf('最近的拦截和绕过')).replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ');
  assert.match(block, /5 拦截 ld:0 乙 操作屏幕：甲 占用中 （重复 2 次） 4 绕过管家 丙 端口 5099 上另有 adb 服务/);
});

test('页面被「没启动」盖住时不改顶栏', async () => {
  const page = load({ active: false });
  await page.enter(snapshot());
  assert.deepEqual(page.topbars, []);
});

// 管家真实样子的 status → 真实的整理代码 → 插件页脚本 → 卡片上的字。要 Python（环境变量 PYTHON 指定，默认 python）。
const CASES = JSON.parse(readFileSync(new URL('fixtures/tray_status.json', import.meta.url), 'utf8'));
const NOW = Date.parse('2026-12-22T15:30:00+08:00');
const SINCE = Date.parse('2026-12-22T14:00:00.123+08:00'), LAST = Date.parse('2026-12-22T15:29:40.500+08:00');

async function card(name) {
  const run = spawnSync(process.env.PYTHON || 'python',
    ['-B', fileURLToPath(new URL('fixtures/console_snapshot.py', import.meta.url)), String(NOW)],
    { input: JSON.stringify(CASES[name]), encoding: 'utf8', env: { ...process.env, PYTHONUTF8: '1' } });
  assert.equal(run.status, 0, run.stderr || String(run.error));
  const html = await load({ formatDuration: (ms) => Math.floor(ms / 60000) + '分钟' }).enter(JSON.parse(run.stdout));
  const body = html.slice(html.indexOf('<article'));
  const text = (part) => part.replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ').trim();
  const rows = Object.fromEntries([...body.matchAll(/<span class="emu-label">(.*?)<\/span><div class="emu-val[^"]*">(.*?)<\/div>/g)]
    .filter((m) => m[1] !== '连接').map((m) => [m[1], text(m[2])]));
  const pills = [...body.matchAll(/<span class="status-pill [^>]*>(?:<span[^>]*><\/span>)(.*?)<\/span>/g)].map((m) => m[1]);
  const notes = [...body.matchAll(/<div class="emu-note [^"]*">(.*?)<\/div>/g)].map((m) => text(m[1]));
  return { pills, rows, notes, page: html };
}

const heldRows = (who, what) => ({
  '占用者': who,
  '当前操作': `${what} · 最近操作：操作屏幕（${LAST}）`,
  '占用时长': `已占 89分钟（始于 ${SINCE}）`,
});

for (const [name, title, who, what] of [
  ['explicit', '明确占用', '两轮小测试', '两轮小测试'],
  ['explicit_window', '明确占用（有窗口名）', '窗口「示例主窗」', '改登录页'],
  ['implicit_session', '隐式占用：改过名的会话', 'Claude「改登录页」', 'Claude「改登录页」'],
  ['implicit_client', '隐式占用：只知道客户端', 'Codex（demo）', 'Codex（demo）'],
  ['implicit_window', '隐式占用：面板里的会话', '窗口「示例主窗」', 'Claude「示例主窗」'],
  ['unknown_gateway', '网关认不出发起方', '其他程序', '未知调用方'],
  ['unknown_process', '进程归类认不出', '其他程序', '来源不明（demo）'],
]) {
  test('页面文字：' + title, async () => {
    const got = await card(name);
    assert.deepEqual(got.pills, ['已开机', '占用中']);
    assert.deepEqual(got.rows, heldRows(who, what));
    assert.deepEqual(got.notes, []);
  });
}

test('页面文字：只读、没人占都不显示占用的行', async () => {
  const reading = await card('read_only'), nobody = await card('nobody');
  assert.deepEqual([reading.pills, reading.rows, reading.notes], [['已开机', '空闲', '后台读取 1 个'], {}, []]);
  assert.deepEqual([nobody.pills, nobody.rows, nobody.notes], [['已开机', '空闲'], {}, []]);
});

test('页面文字：全局暂停，占着和没记录的设备都写出来', async () => {
  for (const [name, rows] of [['paused_held', heldRows('两轮小测试', '两轮小测试')], ['paused_no_record', {}]]) {
    const got = await card(name);
    assert.deepEqual(got.pills, ['已开机', '全部暂停']);
    assert.deepEqual(got.rows, rows);
    assert.deepEqual(got.notes, ['暂停： 已暂停全部模拟器操作']);
    assert.match(got.page, /已暂停全部模拟器操作。/);
  }
});

test('样式只作用在自己的页面里', () => {
  const selectors = read('ui/emulators.css').replace(/\/\*[\s\S]*?\*\//g, '').match(/^[^{}@\n]*[^{}@\s][^{}\n]*\{/gm);
  assert.ok(selectors.length > 20);
  for (const line of selectors) for (const part of line.replace('{', '').split(','))
    assert.ok(part.trim().startsWith('#view-emulators'), part);
});

test('插件说明', () => {
  const manifest = JSON.parse(read('plugin.json'));
  assert.equal(manifest.id, 'emulators');
  assert.equal(manifest.apiVersion, 1);
  assert.equal(manifest.pages[0].title, '模拟器');
  assert.ok(manifest.api.url.startsWith('http://127.0.0.1:'));
});
