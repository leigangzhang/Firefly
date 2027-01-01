import assert from 'node:assert/strict';
import test from 'node:test';

globalThis.window = {};
globalThis.document = { addEventListener() {} };
await import('../src/FireFly.Jellyfin/Web/firefly.js');
const { gb } = window.FireFlyApp;

test('进度按字节加权，未知总量不显示百分比，未完成时不能达到 100%', () => {
  const progress = window.FireFlyApp.taskProgress;
  const mb = 1024 ** 2;
  assert.deepEqual(progress([{ bytesDone: 100 * mb, bytesTotal: 100 * mb, state: 'Done' },
    { bytesDone: 50 * mb, bytesTotal: 300 * mb, state: 'Downloading' }]), { text: '150 MB / 400 MB · 37%', percent: 37 });
  assert.deepEqual(progress([{ bytesDone: mb, bytesTotal: 0 }]), { text: '1 MB', percent: null });
  assert.equal(progress([{ bytesDone: mb, bytesTotal: mb, state: 'Downloading' }]).percent, 99);
  assert.equal(progress([{ bytesDone: mb, bytesTotal: mb, state: 'Done' }]).percent, 100);
});

test('资源大小按字节数切换单位，未知和小文件有明确显示', () => {
  assert.equal(gb(0), '未知');
  assert.equal(gb(undefined), '未知');
  assert.equal(gb(-1), '未知');
  assert.equal(gb(512), '512 B');
  assert.equal(gb(1536), '1.5 KB');
  assert.equal(gb(980 * 1024 ** 2), '980 MB');
  assert.equal(gb(36.5 * 1024 ** 3), '36.5 GB');
});
