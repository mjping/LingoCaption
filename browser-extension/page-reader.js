// Runs in MAIN only while a bound player is active. Never forwards URLs, headers, or cookies.
(() => {
    if (globalThis.__lingoPageReader) return;
    const core = globalThis.LingoCaptionCore;
    const adapter = core.siteFor(location.hostname);
    let enabled = false;
    let originalFetch;
    let wrappedFetch;
    let originalOpen;
    let wrappedOpen;
    let mediaId = '';
    const xhrUrls = new WeakMap();
    const emit = (url, text, requestMediaId) => {
        if (!enabled || requestMediaId !== mediaId || text.length > 4 * 1024 * 1024) return;
        try {
            const parsed = new URL(url, location.href);
            if (!adapter?.response(parsed)) return;
            const cues = core.parse(text);
            if (!cues.length) return;
            const detail = { trackId: `data:${core.hash(parsed.origin + parsed.pathname + (parsed.searchParams.get('lang') || ''))}`,
                language: (parsed.searchParams.get('lang') || '').slice(0, 30),
                label: adapter.name + ' 字幕数据', automatic: parsed.searchParams.get('kind') === 'asr', cues };
            // Chunk large files; the isolated reader keeps the track locally and sends a small time window.
            const transferId = crypto.randomUUID();
            for (let i = 0; i < cues.length; i += 100) {
                window.postMessage({ lingoCaption: 'track', mediaId: requestMediaId, ...detail, cues: cues.slice(i, i + 100),
                    transferId, first: i === 0, last: i + 100 >= cues.length }, location.origin);
            }
        } catch { /* An unsupported response is not a subtitle source. */ }
    };
    const onLoad = function () {
        const request = xhrUrls.get(this);
        if (!request) return;
        if (enabled && (this.responseType === '' || this.responseType === 'text')) emit(request.url, this.responseText || '', request.mediaId);
        else if (enabled && this.responseType === 'json') emit(request.url, JSON.stringify(this.response), request.mediaId);
    };
    function start() {
        if (enabled || !adapter) return;
        enabled = true;
        originalFetch = window.fetch;
        wrappedFetch = function (...args) {
            const result = originalFetch.apply(this, args);
            const url = args[0] instanceof Request ? args[0].url : String(args[0]);
            const requestMediaId = mediaId;
            try {
                if (adapter.response(new URL(url, location.href))) {
                    result.then(response => {
                        const clone = response.clone();
                        if (Number(clone.headers.get('content-length')) > 4 * 1024 * 1024) return;
                        return clone.text().then(text => emit(url, text, requestMediaId));
                    }).catch(() => {});
                }
            } catch { }
            return result;
        };
        window.fetch = wrappedFetch;
        originalOpen = XMLHttpRequest.prototype.open;
        wrappedOpen = function (method, url, ...rest) {
            xhrUrls.set(this, { url: String(url), mediaId });
            this.removeEventListener('load', onLoad);
            try {
                if (adapter.response(new URL(String(url), location.href))) this.addEventListener('load', onLoad, { once: true });
            } catch { }
            return originalOpen.call(this, method, url, ...rest);
        };
        XMLHttpRequest.prototype.open = wrappedOpen;
    }
    function stop() {
        enabled = false;
        if (window.fetch === wrappedFetch) window.fetch = originalFetch;
        if (XMLHttpRequest.prototype.open === wrappedOpen) XMLHttpRequest.prototype.open = originalOpen;
    }
    window.addEventListener('message', event => {
        if (event.source !== window || event.data?.lingoCaption !== 'control') return;
        if (event.data.command === 'start') { mediaId = event.data.mediaId; start(); }
        if (event.data.command === 'stop') stop();
    });
    globalThis.__lingoPageReader = { stop };
})();
