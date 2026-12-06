/* Shared pure parsing and selection logic. No DOM access except the explicit XML parser. */
(() => {
    const adapters = [
        { name: 'YouTube', hosts: ['youtube.com', 'youtube-nocookie.com'],
            selectors: ['.ytp-caption-window-container'],
            response: u => /(^|\.)youtube\.com$/.test(u.hostname) && u.pathname === '/api/timedtext' },
        { name: 'Bilibili', hosts: ['bilibili.com'],
            selectors: ['.bpx-player-subtitle-panel', '.bilibili-player-video-subtitle'],
            response: u => /(^|\.)(hdslb|bilibili)\.com$/.test(u.hostname) && /\/bfs\/(ai_subtitle|subtitle)\/.*\.json$/.test(u.pathname) },
        { name: 'Coursera', hosts: ['coursera.org'],
            selectors: ['.vjs-text-track-display', '[data-testid="video-subtitles"]'],
            response: u => /(^|\.)coursera\.org$/.test(u.hostname) && /subtitle|caption/i.test(u.pathname)
                || /(^|\.)cloudfront\.net$/.test(u.hostname) && /subtitle|caption/i.test(u.pathname) && /\.(vtt|ttml|xml)$/i.test(u.pathname) },
        { name: 'Udemy', hosts: ['udemy.com'],
            selectors: ['[data-purpose="captions-display"]', '.vjs-text-track-display', '[class*="captions-display--captions-container"]'],
            response: u => /(^|\.)(udemy|udemycdn)\.com$/.test(u.hostname) && /caption/i.test(u.pathname)
                && /\.(vtt|ttml|xml)$/i.test(u.pathname) }
    ];
    const normalize = text => String(text ?? '').replace(/<[^>]*>/g, '')
        .replace(/&amp;/g, '&').replace(/&lt;/g, '<').replace(/&gt;/g, '>')
        .replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&nbsp;/g, ' ')
        .replace(/[\t ]+/g, ' ').replace(/ *\n */g, '\n').trim();
    const hash = value => {
        let h = 2166136261;
        for (const c of value) h = Math.imul(h ^ c.charCodeAt(0), 16777619);
        return (h >>> 0).toString(36);
    };
    const sameLanguage = (a, b) => !!a && a.split('-')[0].toLowerCase() === (b || '').split('-')[0].toLowerCase();
    // Some players keep overlapping duplicate caption nodes during a rolling-line transition.
    const normalizeDom = text => [...new Set(normalize(text).split('\n').filter(Boolean))].join('\n');
    function siteFor(host) {
        return adapters.find(a => a.hosts.some(h => host === h || host.endsWith('.' + h)));
    }
    function seconds(value, frameRate = 30) {
        if (!value) return NaN;
        const unit = /^([\d.]+)(ms|s|m|h|f)$/.exec(value);
        if (unit) return Number(unit[1]) * ({ ms: .001, s: 1, m: 60, h: 3600, f: 1 / frameRate })[unit[2]];
        const parts = value.replace(',', '.').split(':').map(Number);
        if (parts.some(n => !Number.isFinite(n))) return NaN;
        if (parts.length === 4) return parts[0] * 3600 + parts[1] * 60 + parts[2] + parts[3] / frameRate;
        return parts.reduce((total, n) => total * 60 + n, 0);
    }
    function cue(start, end, text, id) {
        text = normalize(text);
        if (!text || text.length > 8000 || !Number.isFinite(start) || !Number.isFinite(end) || start < 0 || end <= start) return null;
        return { id: String(id || `${start}:${end}`).slice(0, 180), revision: 0, text, start, end };
    }
    function parseVtt(text) {
        const result = [];
        for (const block of text.replace(/^\uFEFF/, '').replace(/\r/g, '').split(/\n\s*\n/)) {
            if (/^(NOTE|STYLE|REGION)(\s|$)/.test(block)) continue;
            const lines = block.split('\n');
            const i = lines.findIndex(l => l.includes('-->'));
            if (i < 0) continue;
            const match = /^(\S+)\s+-->\s+(\S+)/.exec(lines[i]);
            if (!match) continue;
            const entry = cue(seconds(match[1]), seconds(match[2]), lines.slice(i + 1).join('\n'), `vtt:${result.length}`);
            if (entry) result.push(entry);
        }
        return result;
    }
    function parseTtml(text, Parser = globalThis.DOMParser) {
        if (!Parser) throw new Error('XML parser unavailable');
        const document = new Parser().parseFromString(text, 'application/xml');
        if (document.getElementsByTagName('parsererror').length) return [];
        const root = document.documentElement;
        const rate = Number(root.getAttribute('ttp:frameRate') || 30);
        const multiplier = (root.getAttribute('ttp:frameRateMultiplier') || '1 1').split(' ').map(Number);
        const effectiveRate = rate * multiplier[0] / multiplier[1];
        return [...document.getElementsByTagNameNS('*', 'p')].map((p, i) => {
            // Paragraph timing is relative to timed ancestors in ordinary TTML subtitle documents.
            let offset = 0;
            for (let parent = p.parentElement; parent; parent = parent.parentElement) {
                if (parent.hasAttribute('begin')) offset += seconds(parent.getAttribute('begin'), effectiveRate);
            }
            const begin = seconds(p.getAttribute('begin') || '0s', effectiveRate);
            const end = p.hasAttribute('end') ? seconds(p.getAttribute('end'), effectiveRate)
                : begin + seconds(p.getAttribute('dur'), effectiveRate);
            for (const br of [...p.getElementsByTagNameNS('*', 'br')]) br.replaceWith('\n');
            return cue(offset + begin, offset + end, p.textContent, `ttml:${i}`);
        }).filter(Boolean);
    }
    function parseJson(text) {
        const data = JSON.parse(text);
        if (Array.isArray(data.events)) {
            return data.events.map((e, i) => cue(e.tStartMs / 1000,
                (e.tStartMs + e.dDurationMs) / 1000, (e.segs || []).map(s => s.utf8 || '').join(''), `yt:${i}`)).filter(Boolean);
        }
        if (Array.isArray(data.body)) {
            return data.body.map((e, i) => cue(Number(e.from), Number(e.to), e.content, `bili:${i}`)).filter(Boolean);
        }
        return [];
    }
    function parse(text) {
        const trimmed = text.trim();
        if (/^[{[]/.test(trimmed)) return parseJson(trimmed);
        if (trimmed.startsWith('<')) return parseTtml(trimmed);
        return parseVtt(trimmed);
    }
    function chooseTrack(tracks, language, selectedId) {
        if (selectedId && selectedId !== 'auto') return tracks.find(t => t.id === selectedId) || null;
        return [...tracks].sort((a, b) => score(b) - score(a))[0] || null;
        function score(t) {
            return (sameLanguage(t.language, language) ? 100 : 0)
                + (t.showing ? 10 : 0) + (!t.automatic ? 20 : 0);
        }
    }
    function windowCues(cues, position) {
        return cues.filter(c => c.end > position && c.start <= position + 20)
            .sort((a, b) => (a.start <= position ? 0 : 1) - (b.start <= position ? 0 : 1) || a.start - b.start).slice(0, 12);
    }
    const core = { adapters, normalize, normalizeDom, hash, sameLanguage, siteFor, seconds, cue, parseVtt, parseTtml, parseJson, parse, chooseTrack, windowCues };
    globalThis.LingoCaptionCore = core;
    if (typeof module !== 'undefined') module.exports = core;
})();
