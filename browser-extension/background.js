let binding = null;
let port = null;
let ready = false;
let config = null;
let latest = null;
let status = '选择并绑定视频，然后在桌面开始字幕会话';
let reconnectTimer = null;
let reconnectAttempts = 0;
let stopped = false;

async function sendToBinding(message) {
    if (!binding) throw new Error('尚未绑定视频');
    return chrome.tabs.sendMessage(binding.tabId, message, { frameId: binding.frameId });
}
async function stopBinding(notifyDesktop = true) {
    stopped = true;
    clearTimeout(reconnectTimer); reconnectTimer = null; reconnectAttempts = 0;
    if (notifyDesktop && port && ready && latest) {
        try { port.postMessage({ ...latest, ended: true, sequence: latest.sequence + 1 }); } catch { }
    }
    try { if (binding) await sendToBinding({ type: 'stop' }); } catch { }
    binding = null; latest = null; ready = false; config = null;
    const previousPort = port; port = null;
    previousPort?.disconnect();
    await chrome.storage.session.remove('binding');
}
function connect() {
    port = chrome.runtime.connectNative('com.lingocaption.browser');
    const currentPort = port;
    currentPort.onMessage.addListener(message => {
        if (currentPort !== port) return;
        if (message.type === 'configure' && message.version === 1) {
            reconnectAttempts = 0;
            ready = true; config = message;
            status = '桌面已连接，正在同步字幕';
            sendToBinding(message).catch(() => stopBinding());
            if (latest) port.postMessage(latest);
        } else if (message.type === 'stop') {
            status = '桌面会话已停止，请重新绑定以开始下一次会话';
            stopBinding(false).catch(() => {});
        } else if (message.type === 'status') status = String(message.message || '').slice(0, 200);
    });
    currentPort.onDisconnect.addListener(() => {
        // Read lastError to prevent an unchecked runtime error; don't expose native exception details.
        const error = chrome.runtime.lastError;
        if (currentPort !== port) return;
        port = null; ready = false;
        status = error ? '桥接未连接：请检查扩展 ID 注册，并在桌面开始会话' : '桥接已断开，正在重连';
        if (!stopped && binding) {
            reconnectTimer = setTimeout(() => {
                reconnectTimer = null;
                if (!stopped && binding) connect();
            }, Math.min(10000, 1000 * 2 ** Math.min(4, reconnectAttempts++)));
        }
    });
}
async function inspect(tabId) {
    const target = { tabId, allFrames: true };
    // Inject only into frames the user has granted access to. The popup lists those frames explicitly.
    await chrome.scripting.executeScript({ target, files: ['core.js', 'content.js'], world: 'ISOLATED' });
    await chrome.scripting.executeScript({ target, files: ['core.js', 'page-reader.js'], world: 'MAIN' });
    const results = await chrome.scripting.executeScript({ target, func: () => {
        const collect = root => {
            const output = [...root.querySelectorAll('video')];
            for (const e of root.querySelectorAll('*')) if (e.shadowRoot) output.push(...collect(e.shadowRoot));
            return output;
        };
        return collect(document).length;
    } });
    const videos = [];
    for (const result of results) {
        if (!result.result) continue;
        try {
            const data = await chrome.tabs.sendMessage(tabId, { type: 'list' }, { frameId: result.frameId });
            videos.push(...data.videos.map(video => ({ ...video, tabId, frameId: result.frameId })));
        } catch { }
    }
    return videos;
}
chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (message.type === 'snapshot') {
        if (!binding || sender.tab?.id !== binding.tabId || sender.frameId !== binding.frameId) return;
        const s = message.snapshot;
        if (!s || s.version !== 1 || !Array.isArray(s.cues) || s.cues.length > 32
            || JSON.stringify(s).length > 64000) return;
        latest = s;
        if (ready && port) {
            try { port.postMessage(s); } catch { }
        }
        respond({ ok: true });
        return;
    }
    // Popup commands only. A website/content script cannot bind another tab or control the native host.
    if (sender.id !== chrome.runtime.id || sender.url !== chrome.runtime.getURL('popup.html')) return;
    (async () => {
        if (message.type === 'inspect') return { videos: await inspect(message.tabId) };
        if (message.type === 'status') return { status, binding, ready, title: latest?.title, source: latest?.source };
        if (message.type === 'bindVideo') {
            await stopBinding();
            binding = { tabId: message.tabId, frameId: message.frameId, videoId: message.videoId };
            stopped = false;
            await chrome.storage.session.set({ binding });
            connect();
            const result = await sendToBinding({ type: 'bind', videoId: message.videoId });
            if (result?.error) { await stopBinding(); throw new Error(result.error); }
            if (config) await sendToBinding(config);
            return { ok: true };
        }
        if (message.type === 'unbind') { await stopBinding(); status = '已解除绑定'; return { ok: true }; }
        if (message.type === 'tracks') return binding ? await sendToBinding({ type: 'tracks' }) : { tracks: [] };
        if (message.type === 'selectTrack') return await sendToBinding(message);
        return { error: '未知操作' };
    })().then(respond).catch(() => respond({ error: '无法访问此视频。请刷新列表、检查站点授权和桥接注册。' }));
    return true;
});
chrome.tabs.onRemoved.addListener(tabId => {
    if (binding?.tabId === tabId) stopBinding().catch(() => {});
});
// A browser restart must not silently bind another media element. Native ports keep an active worker alive.
chrome.runtime.onStartup.addListener(() => chrome.storage.session.remove('binding'));
