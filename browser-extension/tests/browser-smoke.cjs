// Actual Chromium MV3 runtime and DOM/media APIs; the native port is mocked here.
// BrowserWire/NamedPipe/native-host framing are verified independently by the .NET tests.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const os = require('node:os');

(async () => {
    const temporary = await fs.mkdtemp(path.join(os.tmpdir(), 'lingocaption-browser-test-'));
    const extension = path.join(temporary, 'extension');
    await fs.mkdir(extension);
    for (const name of ['manifest.json', 'core.js', 'content.js', 'page-reader.js', 'background.js', 'popup.html', 'popup.js', 'popup.css'])
        await fs.copyFile(path.join(__dirname, '..', name), path.join(extension, name));
    const manifest = JSON.parse(await fs.readFile(path.join(extension, 'manifest.json'), 'utf8'));
    // Grant only synthetic fixture origins in an isolated, throw-away test profile.
    manifest.host_permissions = ['https://fixture.test/*', 'https://www.youtube.com/*', 'https://www.bilibili.com/*',
        'https://www.coursera.org/*', 'https://www.udemy.com/*'];
    await fs.writeFile(path.join(extension, 'manifest.json'), JSON.stringify(manifest));
    const context = await chromium.launchPersistentContext(path.join(temporary, 'profile'), {
        channel: process.env.LINGOCAPTION_BROWSER_CHANNEL || 'chrome', headless: true,
        ignoreDefaultArgs: ['--disable-extensions'],
        args: ['--enable-unsafe-extension-debugging']
    });
    const errors = [];
    context.on('weberror', error => errors.push(error.error().message));
    try {
        const cdp = await context.browser().newBrowserCDPSession();
        await cdp.send('Extensions.loadUnpacked', { path: extension });
        const worker = context.serviceWorkers()[0] || await context.waitForEvent('serviceworker');
        const id = new URL(worker.url()).host;
        await worker.evaluate(() => {
            globalThis.nativeMessages = [];
            chrome.runtime.connectNative = () => {
                const listeners = [];
                return {
                    onMessage: { addListener(callback) { listeners.push(callback); setTimeout(() => callback({
                        version: 1, type: 'configure', sourceLanguage: 'en', targetLanguage: 'zh'
                    }), 20); } },
                    onDisconnect: { addListener() {} },
                    postMessage(message) { nativeMessages.push(message); if (nativeMessages.length > 200) nativeMessages.shift(); },
                    disconnect() {}
                };
            };
        });
        const fixture = '<!doctype html><meta charset="utf-8"><title>字幕同步测试</title><div class="player"><video controls></video><div class="ytp-caption-window-container"></div></div><div id="outside">评论不是字幕</div>';
        await context.route('https://fixture.test/**', route => route.fulfill({ contentType: 'text/html', body: fixture }));
        const clockVideo = await fs.readFile(path.join(__dirname, 'fixtures', 'clock.webm'));
        await context.route('https://fixture.test/clock.webm', route => route.fulfill({ contentType: 'video/webm', body: clockVideo }));
        await context.route('https://www.youtube.com/**', route => route.fulfill({ contentType: 'text/html', body: fixture }));
        const videoPage = await context.newPage();
        await videoPage.goto('https://fixture.test/video');
        await videoPage.evaluate(async () => {
            const video = document.querySelector('video');
            const loaded = new Promise(resolve => video.addEventListener('canplaythrough', resolve, { once: true }));
            video.src = URL.createObjectURL(await fetch('/clock.webm').then(r => r.blob())); video.muted = true;
            await loaded;
            const track = video.addTextTrack('subtitles', 'English', 'en');
            track.addCue(new VTTCue(0, 2, 'Hello from the native track'));
            track.addCue(new VTTCue(3, 5, 'The next sentence'));
            track.mode = 'disabled';
        });
        const popup = await context.newPage();
        await popup.goto(`chrome-extension://${id}/popup.html`);
        const tabId = await worker.evaluate(async () => (await chrome.tabs.query({ url: 'https://fixture.test/video' }))[0].id);
        async function bind(tab) {
            const result = await popup.evaluate(async tabId => {
                const listing = await chrome.runtime.sendMessage({ type: 'inspect', tabId });
                if (listing.error) return listing;
                const v = listing.videos[0];
                if (!v) return { error: 'No video discovered' };
                return chrome.runtime.sendMessage({ type: 'bindVideo', tabId, frameId: v.frameId, videoId: v.id });
            }, tab);
            assert.equal(result.error, undefined, result.error);
        }
        async function waitSnapshot(predicate, message) {
            const deadline = Date.now() + 5000;
            while (Date.now() < deadline) {
                const snapshot = await worker.evaluate(() => nativeMessages.at(-1));
                if (snapshot && predicate(snapshot)) return snapshot;
                await new Promise(resolve => setTimeout(resolve, 25));
            }
            throw new Error(message + ': ' + JSON.stringify(await worker.evaluate(() => nativeMessages.slice(-2))));
        }
        await bind(tabId);
        const first = await waitSnapshot(s => s.available && s.source === '文本轨', 'native track unavailable');
        assert.equal(first.cues[0].text, 'Hello from the native track');
        assert.equal(first.cues.length, 2);
        await videoPage.evaluate(async () => {
            const v = document.querySelector('video');
            const sought = new Promise(resolve => v.addEventListener('seeked', resolve, { once: true }));
            v.currentTime = 3.25; v.playbackRate = 2; await sought;
        });
        const sought = await waitSnapshot(s => s.position === 3.25 && s.playbackRate === 2, 'seek/rate did not propagate');
        assert.ok(sought.timelineVersion > first.timelineVersion);
        assert.equal(sought.cues[0].text, 'The next sentence');
        await videoPage.evaluate(async () => { const v = document.querySelector('video'); v.playbackRate = .5; await v.play(); });
        await waitSnapshot(s => s.position > 3.3 && !s.paused && s.playbackRate === .5, 'real video play/half speed did not propagate');
        await videoPage.evaluate(() => document.querySelector('video').pause());
        const paused = await waitSnapshot(s => s.paused && s.playbackRate === .5, 'real video pause did not propagate');
        const stillPaused = await waitSnapshot(s => s.sequence > paused.sequence + 1, 'paused heartbeat absent');
        assert.equal(stillPaused.position, paused.position);
        await popup.evaluate(() => chrome.runtime.sendMessage({ type: 'unbind' }));
        assert.equal(await videoPage.evaluate(() => document.querySelector('video').textTracks[0].mode), 'disabled');
        console.log('PASS Chromium: MV3 binding, native TextTrack, prefetch window, seek, ratechange, track restoration');

        await videoPage.goto('https://www.youtube.com/watch?v=fixture');
        const youtubeTab = await worker.evaluate(async () => (await chrome.tabs.query({ url: 'https://www.youtube.com/*' }))[0].id);
        await bind(youtubeTab);
        await videoPage.evaluate(() => { document.querySelector('.ytp-caption-window-container').textContent = 'Visible English caption'; });
        const dom = await waitSnapshot(s => s.liveDom && s.cues[0]?.text === 'Visible English caption', 'DOM caption unavailable');
        assert.ok(!dom.cues[0].text.includes('评论'));
        await videoPage.evaluate(() => { document.querySelector('.ytp-caption-window-container').textContent += ' revised'; });
        const revised = await waitSnapshot(s => s.cues[0]?.revision > 0, 'word revision did not propagate');
        assert.equal(revised.cues[0].id, dom.cues[0].id);
        await videoPage.evaluate(() => document.querySelector('video').dispatchEvent(new Event('seeking')));
        await waitSnapshot(s => s.liveDom && s.cues.length === 0 && s.timelineVersion > revised.timelineVersion, 'seek retained old DOM text');
        await videoPage.evaluate(() => document.querySelector('video').dispatchEvent(new Event('seeked')));
        await videoPage.evaluate(() => {
            document.querySelector('.ytp-caption-window-container').outerHTML = '<div class="ytp-caption-window-container">Replacement caption</div>';
        });
        await waitSnapshot(s => s.cues[0]?.text === 'Replacement caption', 'new caption container was not observed');
        await videoPage.evaluate(() => { document.querySelector('.ytp-caption-window-container').textContent = ''; });
        await waitSnapshot(s => s.liveDom && s.available && s.cues.length === 0, 'dialogue gap lost source health');
        await context.route('https://www.youtube.com/api/timedtext*', route => route.fulfill({ contentType: 'application/json', body: JSON.stringify({
            events: [{ tStartMs: 0, dDurationMs: 6000, segs: [{ utf8: 'Caption response text' }] }]
        }) }));
        await videoPage.evaluate(() => fetch('/api/timedtext?v=fixture&lang=en').then(r => r.json()));
        await waitSnapshot(s => !s.liveDom && s.cues[0]?.text === 'Caption response text', 'page response was not parsed');
        await videoPage.evaluate(() => history.pushState({}, '', '/watch?v=next'));
        const next = await waitSnapshot(s => s.mediaId !== dom.mediaId && s.source === '页面字幕', 'SPA navigation kept old track');
        assert.equal(next.cues.length, 0);
        const xml = await videoPage.evaluate(() => LingoCaptionCore.parseTtml('<tt xmlns="http://www.w3.org/ns/ttml"><body><div><p begin="1s" end="3s">Hello<br/>world</p></div></body></tt>'));
        assert.equal(xml[0].text, 'Hello\nworld');
        console.log('PASS Chromium: site DOM, dialogue gaps, MAIN response observer, JSON3, SPA invalidation, TTML');
        await popup.evaluate(() => chrome.runtime.sendMessage({ type: 'unbind' }));
        for (const [host, selector, responseUrl, body] of [
            ['www.bilibili.com', 'bpx-player-subtitle-panel', 'https://aisubtitle.hdslb.com/bfs/subtitle/fixture.json',
                '{"body":[{"from":0,"to":6,"content":"Bilibili fixture"}]}'],
            ['www.coursera.org', 'vjs-text-track-display', 'https://www.coursera.org/api/subtitleAssetProxy.v1/fixture.vtt',
                'WEBVTT\n\n00:00:00.000 --> 00:00:06.000\nCoursera fixture'],
            ['www.udemy.com', 'vjs-text-track-display', 'https://www.udemy.com/api-2.0/captions/fixture.vtt',
                'WEBVTT\n\n00:00:00.000 --> 00:00:06.000\nUdemy fixture']
        ]) {
            await context.route(`https://${host}/**`, route => route.fulfill({ contentType: 'text/html',
                body: `<!doctype html><title>${host} fixture</title><div><video></video><div class="${selector}">Site caption</div></div>` }));
            await videoPage.goto(`https://${host}/video`);
            const siteTab = await worker.evaluate(async url => (await chrome.tabs.query({ url }))[0].id, `https://${host}/*`);
            await bind(siteTab);
            await waitSnapshot(s => s.title === `${host} fixture` && s.cues[0]?.text === 'Site caption', host + ' DOM unavailable');
            await context.route(responseUrl, route => route.fulfill({ contentType: 'text/plain',
                headers: { 'Access-Control-Allow-Origin': '*' }, body }));
            await videoPage.evaluate(url => fetch(url).then(r => r.text()), responseUrl);
            await waitSnapshot(s => !s.liveDom && s.cues[0]?.text.includes('fixture'), host + ' response unavailable');
            await popup.evaluate(() => chrome.runtime.sendMessage({ type: 'unbind' }));
        }
        console.log('PASS Chromium: Bilibili, Coursera, Udemy adapters with isolated site fixtures');
        // Multiple videos and authorized cross-origin frames are enumerated, never implicitly switched.
        await context.route('https://fixture.test/frames', route => route.fulfill({ contentType: 'text/html', body:
            '<!doctype html><title>Frames</title><video></video><video></video><iframe src="https://www.youtube.com/embed/fixture"></iframe>' }));
        await videoPage.goto('https://fixture.test/frames');
        const frameTab = await worker.evaluate(async () => (await chrome.tabs.query({ url: 'https://fixture.test/frames' }))[0].id);
        const listing = await popup.evaluate(tabId => chrome.runtime.sendMessage({ type: 'inspect', tabId }), frameTab);
        assert.equal(listing.videos.length, 3);
        assert.ok(listing.videos.some(v => v.frameId !== 0));
        console.log('PASS Chromium: multiple videos and authorized cross-origin iframe discovery');
        assert.deepEqual(errors, []);
        console.log(`Browser: ${context.browser()?.version()}; unexpected browser errors: ${errors.length}`);
    } finally {
        await context.close();
        // Temporary profiles are retained for failure diagnosis and can be removed by the OS temp cleaner.
    }
})().catch(error => { console.error(error); process.exitCode = 1; });
