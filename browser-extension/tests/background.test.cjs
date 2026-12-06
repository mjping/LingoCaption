const { test } = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');

function harness() {
    const ports = [], timers = new Map();
    let listener, counter = 0;
    const chrome = {
        runtime: {
            id: 'test-extension', getURL: p => 'chrome-extension://test-extension/' + p,
            onMessage: { addListener: fn => { listener = fn; } }, onStartup: { addListener() {} },
            connectNative() {
                const port = { sent: [], onMessage: { addListener: fn => { port.receive = fn; } },
                    onDisconnect: { addListener: fn => { port.lost = fn; } },
                    postMessage: message => port.sent.push(message), disconnect: () => port.lost?.() };
                ports.push(port); return port;
            }
        },
        tabs: { sendMessage: async () => ({ ok: true }), onRemoved: { addListener() {} } },
        storage: { session: { set: async () => {}, remove: async () => {} } }
    };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../background.js'), 'utf8'), {
        chrome, setTimeout: (fn, delay) => { timers.set(++counter, { fn, delay }); return counter; },
        clearTimeout: id => timers.delete(id)
    });
    const sender = { id: chrome.runtime.id, url: chrome.runtime.getURL('popup.html') };
    return { ports, timers, raw: (message, origin) => listener(message, origin, () => {}),
        send: message => new Promise(resolve => listener(message, sender, resolve)) };
}

test('only the extension popup can bind; snapshots are restricted to the bound tab and frame', async () => {
    const h = harness();
    const command = { type: 'bindVideo', tabId: 10, frameId: 3, videoId: 'video' };
    assert.equal(h.raw(command, { id: 'test-extension', url: 'https://example.com' }), undefined);
    assert.equal(h.ports.length, 0);
    await h.send(command);
    const port = h.ports[0]; port.receive({ type: 'configure', version: 1 });
    const message = { type: 'snapshot', snapshot: { version: 1, sequence: 1, cues: [] } };
    h.raw(message, { tab: { id: 20 }, frameId: 3 });
    h.raw(message, { tab: { id: 10 }, frameId: 4 });
    assert.equal(port.sent.length, 0);
    h.raw(message, { tab: { id: 10 }, frameId: 3 });
    assert.equal(port.sent.length, 1);
    await h.send({ type: 'unbind' });
    assert.equal(port.sent.at(-1).ended, true);
    assert.equal(h.timers.size, 0);
});

test('native bridge continues probing after three failures, with capped delay and explicit stop cleanup', async () => {
    const h = harness();
    await h.send({ type: 'bindVideo', tabId: 10, frameId: 0, videoId: 'video' });
    for (let attempt = 0; attempt < 8; attempt++) {
        h.ports.at(-1).lost();
        assert.equal(h.timers.size, 1);
        const [id, timer] = [...h.timers][0];
        assert.ok(timer.delay <= 10000);
        h.timers.delete(id); timer.fn();
    }
    assert.equal(h.ports.length, 9);
    h.ports.at(-1).lost();
    await h.send({ type: 'unbind' });
    assert.equal(h.timers.size, 0);
});
