// Run with: node tools/Slender.EdgeRinger/extension/test/here.test.mjs
// The once-per-page-load "here" message: main.js (page) -> relay.js (isolated) -> background.js -> native host.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import vm from 'node:vm';

const { hasRinger } = createRequire(import.meta.url)('../main.js');
const source = (name) => readFileSync(new URL('../' + name, import.meta.url), 'utf8');
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));
// Nothing of ours may end up as an error in the page, a promise nobody caught included.
const unhandled = [];
process.on('unhandledRejection', (e) => unhandled.push(e));

const RINGER = (0x0B << 16) | 0x9E;
const device = (usage) => ({ collections: [{ usagePage: 0x0B, children: [], outputReports: [{ reportId: 3, items: [{ usages: [usage], reportSize: 1, reportCount: 1 }] }] }] });
const headset = device(RINGER), speaker = device((0x0B << 16) | 0x20);

assert.equal(hasRinger([headset]), true);
assert.equal(hasRinger([speaker, headset]), true);
assert.equal(hasRinger([speaker]), false);
assert.equal(hasRinger([]), false);
assert.equal(hasRinger([{ collections: undefined }]), false);

// main.js in a page: exactly one message, and only the yes/no. It never asks for a device and never throws into the page.
async function page(navigator) {
  const posted = [];
  const window = { location: { origin: 'https://pbx.example.com' }, postMessage: (data) => posted.push({ ...data }), addEventListener() {} };
  vm.runInNewContext(source('main.js'), { window, navigator });
  await settle();
  return posted;
}
const here = (answer) => [{ type: 'slender-3cx-ringer', event: 'here', headset: answer }];
assert.deepEqual(await page({ hid: { getDevices: async () => [headset], requestDevice: () => assert.fail('must not prompt') } }), here(true));
assert.deepEqual(await page({ hid: { getDevices: async () => [speaker] } }), here(false));
assert.deepEqual(await page({}), here(false));
assert.deepEqual(await page({ hid: { getDevices: async () => { throw new Error('blocked'); } } }), here(false));
assert.deepEqual(await page({ hid: { getDevices: () => { throw new Error('blocked'); } } }), here(false));

// relay.js: adds its own manifest version, forwards once per page load, and only a true/false answer.
{
  const sent = [];
  let listener;
  const window = { addEventListener: (_, f) => { listener = f; } };
  const chrome = { runtime: { getManifest: () => ({ version: '1.2.0' }), sendMessage: async (m) => { sent.push({ ...m }); throw new Error('old worker: no reply'); } } };
  vm.runInNewContext(source('relay.js'), { window, chrome, setInterval: () => assert.fail('no timer'), clearInterval() {} });
  const say = (data, from = window) => listener({ source: from, data: { type: 'slender-3cx-ringer', event: 'here', ...data } });
  say({ headset: true }, {}); // another window
  say({ headset: 'yes' });
  say({ headset: true, version: '9.9.9', title: 'Caller' });
  say({ headset: false });
  await settle();
  assert.deepEqual(sent, [{ event: 'here', version: '1.2.0', headset: true }]);
}

// background.js: passes on the three fields and nothing else; anything it does not know is ignored.
{
  const native = [];
  let listener;
  const chrome = {
    runtime: {
      id: 'me',
      onMessage: { addListener: (f) => { listener = f; } },
      sendNativeMessage: async (host, m) => { native.push({ host, ...m }); },
    },
  };
  vm.runInNewContext(source('background.js'), { chrome });
  const send = (m, id = 'me') => listener(m, { id }, () => assert.fail('no reply'));
  send({ event: 'here', version: '1.2.0', headset: false, title: 'Caller' });
  send({ event: 'here', version: '1.2.0', headset: true }, 'someone-else');
  send({ event: 'here', version: 12, headset: true });
  send({ event: 'here', version: '1.2.0', headset: 'no' });
  send({ event: 'from-a-newer-page' });
  assert.deepEqual(native, [{ host: 'com.slender.ringer', event: 'here', version: '1.2.0', headset: false }]);
}

// relay.js under a tab whose extension was reloaded: sendMessage throws at once, and "here" stays quiet about it.
{
  let listener, tries = 0;
  const window = { addEventListener: (_, f) => { listener = f; } };
  const chrome = { runtime: { getManifest: () => ({ version: '1.2.0' }), sendMessage: () => { tries++; throw new Error('Extension context invalidated'); } } };
  vm.runInNewContext(source('relay.js'), { window, chrome, setInterval: () => assert.fail('no timer'), clearInterval() {} });
  assert.doesNotThrow(() => listener({ source: window, data: { type: 'slender-3cx-ringer', event: 'here', headset: true } }));
  await settle();
  assert.equal(tries, 1);
}

// main.js where window.postMessage throws: nothing reaches the page.
{
  let tries = 0;
  const window = { location: { origin: 'https://pbx.example.com' }, postMessage: () => { tries++; throw new Error('refused'); }, addEventListener() {} };
  vm.runInNewContext(source('main.js'), { window, navigator: {} });
  await settle();
  assert.equal(tries, 1);
}
await settle();
assert.deepEqual(unhandled, []);

assert.equal(JSON.parse(source('manifest.json')).version, '1.2.0');

console.log('here tests passed');
