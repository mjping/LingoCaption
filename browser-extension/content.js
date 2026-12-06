(() => {
    if (globalThis.__lingoContent) return;
    const core = globalThis.LingoCaptionCore;
    const videoIds = new WeakMap();
    const dataTracks = new Map();
    const savedModes = new Map();
    const transfers = new Map();
    const observedTracks = new Set();
    let video = null, timer = null, observer = null, mediaId = '', mediaSource = '', pagePath = '';
    let sequence = 0, timelineVersion = 0, selectedTrack = 'auto', lastTrackId = '';
    let sourceLanguage = 'auto', targetLanguage = 'zh', domText = '', domId = '', domRevision = 0, domStart = 0;
    let disconnectedSince = 0;
    let domGeneration = 0;
    let staleDomText = '';
    let buffering = false;
    const adapter = core.siteFor(location.hostname);
    function videos(root = document) {
        const result = [...root.querySelectorAll('video')];
        for (const element of root.querySelectorAll('*')) {
            if (element.shadowRoot) result.push(...videos(element.shadowRoot));
        }
        return result;
    }
    function idFor(v) {
        if (!videoIds.has(v)) videoIds.set(v, crypto.randomUUID());
        return videoIds.get(v);
    }
    function listVideos() {
        return videos().map((v, index) => ({ id: idFor(v),
            label: `${document.title.slice(0, 100) || '视频'} · ${index + 1}${v.paused ? '（暂停）' : '（播放中）'}` }));
    }
    function standardTracks() {
        if (!video) return [];
        return [...video.textTracks].filter(t => ['subtitles', 'captions'].includes(t.kind)).map((t, index) => ({
            id: `native:${index}`, label: t.label || t.language || `字幕 ${index + 1}`, language: t.language,
            automatic: /auto|自动|asr/i.test(t.label), showing: t.mode === 'showing', native: t
        }));
    }
    function allTracks() {
        return [...standardTracks(), ...dataTracks.values(), ...(adapter ? [{ id: 'dom', label: adapter.name + ' 页面字幕（需开启）',
            language: sourceLanguage.startsWith('auto') ? '' : sourceLanguage, automatic: false }] : [])];
    }
    function restoreTracks(except) {
        for (const [track, mode] of savedModes) {
            if (track === except) continue;
            // Do not overwrite a later explicit change made by the viewer or player.
            if (track.mode === 'hidden') track.mode = mode;
            savedModes.delete(track);
        }
    }
    function readTrack() {
        const native = standardTracks();
        const track = selectedTrack !== 'auto'
            ? allTracks().find(t => t.id === selectedTrack)
            : core.chooseTrack(native, sourceLanguage) || core.chooseTrack([...dataTracks.values()], sourceLanguage);
        if (track?.native) {
            restoreTracks(track.native);
            if (track.native.mode === 'disabled') {
                savedModes.set(track.native, 'disabled');
                track.native.mode = 'hidden';
            }
            const cues = [...(track.native.cues || [])].map((c, i) => core.cue(c.startTime, c.endTime, c.text,
                `native:${i}:${c.startTime}`)).filter(Boolean);
            if (cues.length) return { ...track, cues, available: true, source: '文本轨', liveDom: false };
            // Track loading may be asynchronous; permit DOM fallback while it loads.
            if (selectedTrack !== 'auto') return { ...track, cues: [], available: false, source: '文本轨', liveDom: false };
        } else restoreTracks(null);
        if (track?.cues) return { ...track, available: true, source: adapter?.name + ' 字幕数据', liveDom: false };
        if (selectedTrack === 'auto') {
            const loaded = core.chooseTrack([...dataTracks.values()], sourceLanguage);
            if (loaded) return { ...loaded, available: true, source: adapter?.name + ' 字幕数据', liveDom: false };
        }
        if (selectedTrack !== 'auto' && selectedTrack !== 'dom') return { id: selectedTrack, label: '所选字幕轨不可用', cues: [], available: false };
        // Only site-specific subtitle containers associated with this player are inspected.
        const containers = adapter?.selectors.flatMap(s => [...document.querySelectorAll(s)]) || [];
        const container = containers.find(c => {
            if (!c.getClientRects().length || getComputedStyle(c).visibility === 'hidden') return false;
            let ancestor = c;
            while (ancestor && ancestor !== document.body) {
                if (ancestor.contains(video)) return ancestor.querySelectorAll('video').length === 1;
                ancestor = ancestor.parentElement;
            }
            return videos().length === 1;
        });
        let text = core.normalizeDom(container?.innerText || '');
        if (text === staleDomText) text = '';
        else staleDomText = '';
        if (text !== domText) {
            if (text && (!domText || !text.startsWith(domText) && !domText.startsWith(text))) {
                domId = `dom:${++domGeneration}`; domStart = video.currentTime; domRevision = 0;
            }
            else if (text) domRevision++;
            domText = text;
        }
        // Container presence preserves health during dialogue gaps. Missing containers are unavailable.
        return { id: 'dom', label: adapter ? adapter.name + ' 页面字幕' : '无字幕',
            language: sourceLanguage.startsWith('auto') ? '' : sourceLanguage,
            cues: text ? [{ id: domId, revision: domRevision, text: text.slice(0, 8000), start: domStart,
                end: video.currentTime + 86400 }] : [], available: !!container, source: '页面字幕', liveDom: true };
    }
    function resetMedia() {
        mediaId = crypto.randomUUID();
        mediaSource = video.currentSrc;
        pagePath = location.pathname + location.search;
        dataTracks.clear(); transfers.clear(); staleDomText = domText; domText = ''; lastTrackId = '';
        timelineVersion++;
        window.postMessage({ lingoCaption: 'control', command: 'start', mediaId }, location.origin);
    }
    function snapshot(ended = false) {
        if (!video) return;
        const track = readTrack();
        if (lastTrackId !== track.id) { timelineVersion++; lastTrackId = track.id; }
        const cues = core.windowCues(track.cues, video.currentTime);
        let textBudget = 40000;
        const boundedCues = cues.filter(c => { textBudget -= c.text.length; return textBudget >= 0; });
        chrome.runtime.sendMessage({ type: 'snapshot', snapshot: {
            version: 1, mediaId, title: document.title.slice(0, 300), trackId: track.id || '', trackLabel: (track.label || '').slice(0, 200),
            language: (track.language || '').slice(0, 30), source: (track.source || '').slice(0, 40), timelineVersion,
            sequence: ++sequence, position: Math.max(0, video.currentTime || 0), playbackRate: video.playbackRate || 1,
            paused: video.paused, buffering, available: !!track.available, ended, liveDom: !!track.liveDom,
            cues: boundedCues
        } }).catch(() => stop());
    }
    function onPlayback(event) {
        if (event.type === 'ended') { snapshot(true); stop(); return; }
        if (event.type === 'seeking' || event.type === 'emptied') {
            timelineVersion++; staleDomText = domText; domText = '';
        }
        if (event.type === 'waiting' || event.type === 'seeking') buffering = true;
        if (event.type === 'playing' || event.type === 'seeked' || event.type === 'canplay') buffering = false;
        if (event.type === 'loadedmetadata' && video.currentSrc !== mediaSource) resetMedia();
        snapshot(event.type === 'ended');
    }
    const events = ['play', 'pause', 'playing', 'waiting', 'canplay', 'seeking', 'seeked', 'ratechange', 'ended', 'emptied', 'loadedmetadata'];
    function onTrackChange() { if (video) { watchTracks(); snapshot(); } }
    function watchTracks() {
        for (const track of video.textTracks) {
            if (observedTracks.has(track)) continue;
            observedTracks.add(track);
            track.addEventListener('cuechange', onTrackChange);
        }
    }
    function tick() {
        if (!video?.isConnected) {
            disconnectedSince ||= performance.now();
            const replacement = videos();
            if (replacement.length === 1) {
                bind(idFor(replacement[0]));
                return;
            }
            if (performance.now() - disconnectedSince > 1500) { snapshot(true); stop(); }
            return;
        }
        disconnectedSince = 0;
        if (video.currentSrc !== mediaSource || location.pathname + location.search !== pagePath) resetMedia();
        snapshot();
    }
    function bind(id) {
        stop();
        video = videos().find(v => idFor(v) === id);
        if (!video) return { error: '视频已离开页面，请刷新列表。' };
        selectedTrack = 'auto'; staleDomText = '';
        resetMedia();
        for (const event of events) video.addEventListener(event, onPlayback);
        for (const event of ['addtrack', 'removetrack', 'change']) video.textTracks.addEventListener(event, onTrackChange);
        watchTracks();
        if (adapter) {
            const selector = adapter.selectors.join(',');
            const affectsCaption = (node, descendants = true) => {
                const element = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
                return element && (element.closest(selector) || descendants && element.querySelector(selector));
            };
            observer = new MutationObserver(mutations => {
                if (video && mutations.some(m => affectsCaption(m.target, false)
                    || [...m.addedNodes, ...m.removedNodes].some(node => affectsCaption(node)))) snapshot();
            });
            // Observe dynamic container replacement, but extract text only from the adapter's caption region.
            observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
        }
        window.postMessage({ lingoCaption: 'control', command: 'start', mediaId }, location.origin);
        timer = setInterval(tick, 200);
        snapshot();
        return { ok: true };
    }
    function stop() {
        if (timer) clearInterval(timer);
        timer = null;
        observer?.disconnect(); observer = null;
        if (video) {
            for (const event of events) video.removeEventListener(event, onPlayback);
            for (const event of ['addtrack', 'removetrack', 'change']) video.textTracks.removeEventListener(event, onTrackChange);
        }
        for (const track of observedTracks) track.removeEventListener('cuechange', onTrackChange);
        observedTracks.clear();
        restoreTracks(null);
        window.postMessage({ lingoCaption: 'control', command: 'stop' }, location.origin);
        video = null;
        dataTracks.clear(); transfers.clear(); domText = '';
    }
    window.addEventListener('message', event => {
        const d = event.data;
        if (!video || videos().length !== 1 || event.source !== window || d?.lingoCaption !== 'track'
            || d.mediaId !== mediaId || !Array.isArray(d.cues)
            || d.cues.length > 100 || typeof d.trackId !== 'string' || d.trackId.length > 200
            || typeof d.transferId !== 'string' || d.transferId.length > 100) return;
        if (d.first) transfers.set(d.transferId, []);
        const buffer = transfers.get(d.transferId);
        if (!buffer || buffer.length > 20000) return;
        for (const c of d.cues) {
            const valid = core.cue(c.start, c.end, c.text, c.id);
            if (valid) buffer.push(valid);
        }
        if (d.last) {
            dataTracks.set(d.trackId, { id: d.trackId, label: String(d.label || '字幕数据').slice(0, 200),
                language: String(d.language || '').slice(0, 30), automatic: !!d.automatic, cues: buffer });
            transfers.delete(d.transferId);
            while (dataTracks.size > 10) dataTracks.delete(dataTracks.keys().next().value);
        }
        while (transfers.size > 4) transfers.delete(transfers.keys().next().value);
    });
    chrome.runtime.onMessage.addListener((message, sender, respond) => {
        if (message.type === 'list') respond({ videos: listVideos() });
        if (message.type === 'bind') respond(bind(message.videoId));
        if (message.type === 'stop') { stop(); respond({ ok: true }); }
        if (message.type === 'configure') {
            sourceLanguage = message.sourceLanguage || 'auto'; targetLanguage = message.targetLanguage || 'zh';
            timelineVersion++;
            if (video) snapshot();
            respond({ ok: true });
        }
        if (message.type === 'tracks') respond({ tracks: allTracks().map(t => ({ id: t.id, label: t.label, language: t.language })) });
        if (message.type === 'selectTrack') { selectedTrack = message.trackId; timelineVersion++; if (video) snapshot(); respond({ ok: true }); }
    });
    window.addEventListener('pagehide', () => { if (video) snapshot(true); stop(); });
    globalThis.__lingoContent = { stop };
})();
