const $ = id => document.getElementById(id);
let available = [];
const send = message => chrome.runtime.sendMessage(message);
const showError = error => { $('status').textContent = error?.message || String(error); };
async function refresh() {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (!tab?.id) return;
    const result = await send({ type: 'inspect', tabId: tab.id });
    if (result.error) throw new Error(result.error);
    available = result.videos;
    $('videos').replaceChildren(...available.map((v, index) => new Option(v.label, String(index))));
    $('bind').disabled = !available.length;
    if (!available.length) $('status').textContent = '没有可访问的视频；先打开播放器，或授权嵌入播放器来源。';
}
async function tracks() {
    const result = await send({ type: 'tracks' });
    $('tracks').replaceChildren(new Option('自动选择', 'auto'), ...(result.tracks || []).map(t =>
        new Option(`${t.label}${t.language ? ' · ' + t.language : ''}`, t.id)));
}
async function status() {
    const result = await send({ type: 'status' });
    $('status').textContent = result.status + (result.title ? ` · ${result.title}` : '');
}
$('refresh').addEventListener('click', () => refresh().then(tracks).catch(showError));
$('bind').addEventListener('click', async () => {
    const video = available[Number($('videos').value)];
    if (!video) return;
    try {
        const result = await send({ type: 'bindVideo', tabId: video.tabId, frameId: video.frameId, videoId: video.id });
        if (result.error) throw new Error(result.error);
        await status(); await tracks();
    } catch (error) { showError(error); }
});
$('tracks').addEventListener('change', () => send({ type: 'selectTrack', trackId: $('tracks').value }).catch(showError));
$('unbind').addEventListener('click', () => send({ type: 'unbind' }).then(status).catch(showError));
$('grant').addEventListener('click', async () => {
    try {
        const url = new URL($('frameOrigin').value);
        if (!['http:', 'https:'].includes(url.protocol)) throw new Error('请输入 HTTP 或 HTTPS 播放器网址。');
        const allowed = await chrome.permissions.request({ origins: [url.origin + '/*'] });
        if (allowed) await refresh();
    } catch (error) { showError(error); }
});
status().then(refresh).then(tracks).catch(showError);
setInterval(() => status().catch(() => {}), 1000);
