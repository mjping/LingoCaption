const { test } = require('node:test');
const assert = require('node:assert/strict');
const core = require('../core.js');

test('DOM rolling captions deduplicate lines without changing file subtitle repetition', () => {
    assert.equal(core.normalizeDom('First line\nNext line\nFirst line'), 'First line\nNext line');
    assert.equal(core.normalize('Again\nAgain'), 'Again\nAgain');
});

test('VTT parses cue identifiers, settings, multiline text and markup', () => {
    const cues = core.parseVtt('WEBVTT\n\nNOTE skip\nmetadata\n\nfirst\n00:00:01.250 --> 00:00:03.000 align:start\n<v Speaker>Hello &amp; welcome</v>\nsecond line\n\n00:03.000 --> 00:04.000\nNext');
    assert.equal(cues.length, 2); assert.equal(cues[0].start, 1.25);
    assert.equal(cues[0].text, 'Hello & welcome\nsecond line');
});
test('invalid cue times and oversize text are ignored', () => {
    assert.equal(core.cue(0, 0, 'bad'), null); assert.equal(core.cue(-1, 1, 'bad'), null);
    assert.equal(core.cue(0, Infinity, 'bad'), null); assert.equal(core.cue(0, 1, 'x'.repeat(8001)), null);
});
test('YouTube JSON3 concatenates word segments and excludes metadata events', () => {
    const cues = core.parseJson(JSON.stringify({ events: [{ tStartMs: 0 }, { tStartMs: 1500, dDurationMs: 1000, segs: [{ utf8: 'Hello ' }, { utf8: 'world' }] }] }));
    assert.equal(cues.length, 1); assert.equal(cues[0].text, 'Hello world'); assert.equal(cues[0].end, 2.5);
});
test('Bilibili JSON preserves timestamps and decoded Chinese', () => {
    assert.deepEqual(core.parseJson('{"body":[{"from":1,"to":2.5,"content":"字幕"}]}')[0],
        { id: 'bili:0', revision: 0, text: '字幕', start: 1, end: 2.5 });
});
test('track selection prioritizes matching language and manual captions', () => {
    const tracks = [{ id: 'fr', language: 'fr', automatic: false }, { id: 'auto-en', language: 'en', automatic: true },
        { id: 'manual-en', language: 'en-US', automatic: false }];
    assert.equal(core.chooseTrack(tracks, 'en', 'auto').id, 'manual-en');
    assert.equal(core.chooseTrack(tracks, 'en', 'fr').id, 'fr');
    assert.equal(core.chooseTrack(tracks, 'en', 'missing'), null);
});
test('time window is bounded and excludes expired and distant cues', () => {
    const cues = Array.from({ length: 100 }, (_, i) => core.cue(i, i + 1, `text ${i}`, `${i}`));
    assert.equal(core.windowCues(cues, 10).length, 12);
    assert.equal(core.windowCues(cues, 10)[0].id, '10');
});
for (const [site, good, bad] of [
    ['www.youtube.com', 'https://www.youtube.com/api/timedtext?lang=en', 'https://www.youtube.com/api/private'],
    ['www.bilibili.com', 'https://aisubtitle.hdslb.com/bfs/subtitle/a.json', 'https://api.bilibili.com/user.json'],
    ['www.coursera.org', 'https://www.coursera.org/api/subtitleAssetProxy.v1/a.vtt', 'https://www.coursera.org/api/user'],
    ['www.udemy.com', 'https://www.udemy.com/api-2.0/captions/a.vtt', 'https://www.udemy.com/api/user']
]) {
    test(`${site} observer only accepts subtitle endpoints`, () => {
        const adapter = core.siteFor(site); assert.ok(adapter);
        assert.ok(adapter.response(new URL(good))); assert.ok(!adapter.response(new URL(bad)));
        assert.ok(!adapter.response(new URL('https://attacker.example/api/timedtext')));
    });
}
test('unknown site has no broad DOM or response scraper', () => {
    assert.equal(core.siteFor('youtube.com.attacker.example'), undefined);
});
test('TTML clock formats support fractions, offsets and frame rate', () => {
    assert.equal(core.seconds('00:01:02.5'), 62.5); assert.equal(core.seconds('250ms'), .25);
    assert.equal(core.seconds('00:00:01:15', 30), 1.5); assert.equal(core.seconds('60f', 30), 2);
});
