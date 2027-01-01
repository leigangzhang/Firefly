import assert from 'node:assert/strict';
import test from 'node:test';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

const hot = readFileSync(new URL('../src/FireFly.Jellyfin/Web/firefly-hot.js', import.meta.url), 'utf8');

test('取消收藏立即隐藏卡片，失败恢复，成功后切换分类也不再显示', async () => {
  const nodes = [];
  function el(tag, attrs = {}, children = []) {
    const node = {
      ...attrs, children, style: {}, classList: { toggle() {} },
      appendChild(child) { children.push(child); },
      addEventListener(type, handler) { this['on' + type] = handler; },
      querySelector() { return { scrollTop: 0 }; },
      replaceChildren() {}, setAttribute() {}, remove() { this.removed = true; },
    };
    nodes.push(node);
    return node;
  }
  let resolve, reject;
  const app = {
    el, T: text => text, icon() {}, message() {}, toast() {},
    api(method, path) {
      if (path === 'favorites') return Promise.resolve([{ title: 'Sample', tmdbId: '1', kind: 'Movie' }]);
      if (method === 'GET') return Promise.resolve({ configured: false });
      assert.equal(method, 'DELETE');
      assert.equal(path, 'favorites/movie/1');
      return new Promise((yes, no) => { resolve = yes; reject = no; });
    },
  };
  runInNewContext(hot, { window: { FireFlyApp: app }, document: { body: el('body'), addEventListener() {} } });
  app.openHot();
  nodes.find(node => node.text === '我的收藏').onclick();
  await new Promise(setImmediate);
  const card = nodes.find(node => node.class === 'ff-card');
  const heart = card.children.at(-1);
  const status = nodes.find(node => node.role === 'status');
  const failed = heart.onclick({ stopPropagation() {} });
  assert.equal(card.hidden, true);
  assert.equal(status.hidden, false);
  reject(new Error('request failed'));
  await failed;
  assert.equal(card.hidden, false);
  assert.equal(status.hidden, true);
  const success = heart.onclick({ stopPropagation() {} });
  nodes.find(node => node.class === 'ff-fopt' && node.text === '电影').onclick();
  assert.equal(card.hidden, true);
  resolve({ favorite: false });
  await success;
  assert.equal(card.removed, true);
  assert.equal(status.hidden, false);
});
