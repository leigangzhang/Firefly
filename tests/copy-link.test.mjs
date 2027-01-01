import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';

const drawer = readFileSync(new URL('../src/FireFly.Jellyfin/Web/firefly-drawer.js', import.meta.url), 'utf8');
const magnet = 'magnet:?xt=urn:btih:' + 'a'.repeat(40) + '&dn=original%20name';

function openDrawer({ response, failure, denied, releases, submit, supplement, tasks, supplementBatches, fallback } = {}) {
  const buttons = [];
  const searches = [];
  const cards = [];
  const notices = [];
  const copies = [];
  const calls = [];
  function el(tag, attrs = {}, children = []) {
    const node = {
      ...attrs, children, style: {}, classList: { add() {}, toggle() {}, remove() {} },
      get firstChild() { return children[0]; },
      get lastChild() { return children.at(-1); },
      addEventListener(type, fn) { this[type === 'close' ? 'onclose' : type] = fn; },
      removeEventListener() {},
      getBoundingClientRect() { return { top: 0 }; },
      appendChild(child) { children.push(child); return child; },
      querySelector() { return { style: {} }; },
      querySelectorAll() { return buttons; },
      contains(node) {return children.includes(node);},
      focus() {}, setAttribute(key,value) {this[key]=value;},
      insertBefore() {}, remove() {}, showModal() {}, close() { this.onclose?.(); },
    };
    if (tag === 'button') buttons.push(node);
    if (attrs.class === 'ff-rcard') cards.push(children[0].children[0].text);
    if (attrs.class?.startsWith('ff-toast') && children[1]) notices.push(children[1].text);
    return node;
  }
  const T = Object.assign((s, vars) => vars ? s.replace('{n}',vars.n) : s, { release: s => s, server: s => s });
  const app = {
    T, el, gb: String, date: String, resLabel: () => '', speed: String, taskProgress: () => ({ text: '', percent: 0 }),
    async api(method, path, body) {
      if (path === 'tasks' && method === 'GET') return tasks ?? [];
      if (path.startsWith('seasons?')) return { seasons: [1] };
      if (path === 'search') {
        searches.push(body);
        if (body.missingEpisodes && supplement) return supplement(body.missingEpisodes);
        if (body.stage === 'preferred' && fallback) return fallback;
        return {
          query: { kind: 'Series', seasonEpisodes: 40 },
          supplementBatches,
          plan: { sources: 1, category: 'tv', categoryLabel: '剧集' },
          releases: releases ?? ['season', 'episode'].map((id, i) => ({
            id, traits: {}, coverage: i ? { from: 1, to: 1 } : { fullSeason: true },
          })),
        };
      }
      calls.push([method, path, body]);
      if (path === 'tasks') return submit(body.releaseId);
      if (failure) throw new Error(failure);
      return typeof response === 'function' ? response(path) : response;
    },
  };
  const clipboard = { async writeText(value) {
    if (denied) throw new Error('denied');
    copies.push(value);
  } };
  runInNewContext(drawer, {
    window: { FireFlyApp: app }, navigator: { clipboard },
    document: { body: el('body'), querySelector() {}, addEventListener() {}, removeEventListener() {}, createTextNode: text => ({ text }) },
    requestAnimationFrame() {}, setTimeout() {}, clearTimeout() {}, setInterval() {}, clearInterval() {},
  });
  if (tasks) app.showTasks();
  else app.openSearch({ kind: 'Series' }, 'Sample');
  return { buttons, notices, copies, calls, searches, cards };
}

test('移除下载中的任务须确认，取消时不提交，已入库任务可直接移除', async () => {
  const tasks = ['Downloading', 'Done'].map(state => ({ id: state, state, query: { kind: 'Series', title: 'Sample' } }));
  const { buttons, calls } = openDrawer({ tasks });
  await new Promise(setImmediate);
  const [active, done] = buttons.filter(b => b.class?.includes('ff-tremove'));
  active.onclick();
  buttons.find(b => b.text === '取消').onclick();
  assert.equal(calls.length, 0);
  active.onclick();
  buttons.at(-1).onclick();
  done.onclick();
  assert.deepEqual(calls.map(([method, path]) => [method, path]), [
    ['POST', 'tasks/Downloading/dismiss'], ['POST', 'tasks/Done/dismiss'],
  ]);
});

test('优选和降级搜索后展示全季版本，自动补搜缺集，切换多集和单集不发起新查询', async () => {
  const release = (id, episodes) => ({
    id, displayName: id, traits: {}, coverage: { episodes, from: episodes[0], to: episodes.at(-1) },
  });
  const releases = [release('first', [1, 2]), release('last', [37, 38]), release('single', [20])];
  const fallback = {
    query: { kind: 'Series', seasonEpisodes: 40 }, needsFallback: true,
    plan: { sources: 1, category: 'tv', categoryLabel: '剧集' }, releases: [releases[0]],
  };
  const missing = Array.from({ length: 40 }, (_, i) => i + 1).filter(n => n !== 20);
  let finish;
  const pending = new Promise(resolve => { finish = resolve; });
  const { buttons, cards, searches, calls } = openDrawer({
    releases, fallback, supplementBatches: [missing.slice(0, 36), missing.slice(36)],
    supplement: episodes => episodes.length === 36 ? pending : { releases: [release('extra40', [40])] },
    submit: async () => {},
  });
  await new Promise(setImmediate);
  assert.deepEqual(searches.map(s => s.stage), ['preferred', 'fallback', 'full']);
  assert.deepEqual(searches[2].missingEpisodes, missing.slice(0, 36));
  assert.deepEqual(cards, ['first', 'first', 'last']);
  assert.equal(buttons.some(b => b.children[0]?.text === '选集'), false);
  const mode = name => buttons.filter(b => b.children[0]?.text === name).at(-1).onclick({ stopPropagation() {} });
  mode('单集');
  assert.equal(cards.at(-1), 'single');
  finish({ releases: [releases[2], release('extra1', [1])] });
  await new Promise(setImmediate);
  assert.deepEqual(searches[3].missingEpisodes, [38, 39, 40]);
  assert.deepEqual(cards.slice(-3), ['extra1', 'single', 'extra40']);
  mode('多集');
  assert.deepEqual(cards.slice(-2), ['first', 'last']);
  assert.equal(searches.length, 4);
  await buttons.filter(b => b.class?.includes('ff-dl-btn')).at(-2).click();
  assert.equal(calls[0][2].releaseId, 'first');
});

test('单集齐全时跳过补搜，失败保留已有结果，手动刷新强制重查', async () => {
  for (const supplementBatches of [[], [[2]]]) {
    const { buttons, searches, notices, cards } = openDrawer({
      releases: [{ id: 'one', displayName: 'one', traits: {}, coverage: { episodes: [1] } }],
      supplementBatches, supplement: async () => { throw new Error('补搜失败'); },
    });
    await new Promise(setImmediate);
    assert.equal(searches.length, 1 + supplementBatches.length);
    assert.equal(cards.at(-1), 'one');
    assert.deepEqual(notices, supplementBatches.length ? ['补搜失败'] : []);
    buttons.find(b => b.title === '重新搜索').onclick();
    await new Promise(setImmediate);
    assert.equal(searches.at(-1).refresh, true);
    assert.equal(searches.length, 2 * (1 + supplementBatches.length));
  }
});

test('整季和单集切换后只复制当前版本的原始地址', async () => {
  const episode = magnet.replace('a'.repeat(40), 'b'.repeat(40));
  const { buttons, notices, copies, calls } = openDrawer({
    response: path => ({ magnet: path.includes('/season/') ? magnet : episode }),
  });
  await new Promise(setImmediate);
  const copy = () => buttons.filter(b => b['aria-label'] === '复制链接').at(-1);
  assert.ok(copy());
  await copy().onclick();
  buttons.find(b => b.children[0]?.text === '单集').onclick({ stopPropagation() {} });
  await copy().onclick();
  assert.deepEqual(calls, [['GET', 'releases/season/link', undefined], ['GET', 'releases/episode/link', undefined]]);
  assert.deepEqual(copies, [magnet, episode]);
  assert.deepEqual(notices, ['已复制链接', '已复制链接']);
});

for (const [options, message] of [
  [{ failure: '版本已过期' }, '版本已过期'],
  [{ response: {} }, '此版本没有可复制的链接'],
  [{ response: { magnet }, denied: true }, '复制失败，请检查剪贴板权限'],
]) {
  test(message, async () => {
    const { buttons, notices, copies } = openDrawer(options);
    await new Promise(setImmediate);
    const button = buttons.find(b => b['aria-label'] === '复制链接');
    await button.onclick();
    assert.deepEqual(notices, [message]);
    assert.deepEqual(copies, []);
    assert.equal(button.disabled, false);
  });
}
