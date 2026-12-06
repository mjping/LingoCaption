const http = require('node:http');
const fs = require('node:fs/promises');
const path = require('node:path');
const types = { 'index.html': 'text/html; charset=utf-8', 'en.vtt': 'text/vtt; charset=utf-8',
    'zh.vtt': 'text/vtt; charset=utf-8', 'clock.webm': 'video/webm' };
http.createServer(async (request, response) => {
    const name = new URL(request.url, 'http://localhost').pathname.slice(1) || 'index.html';
    if (!Object.hasOwn(types, name)) { response.writeHead(404).end(); return; }
    try {
        const body = await fs.readFile(path.join(__dirname, 'fixtures', name));
        response.writeHead(200, { 'Content-Type': types[name], 'Content-Length': body.length }).end(body);
    } catch { response.writeHead(500).end(); }
}).listen(8765, '127.0.0.1', () => console.log('字幕测试页：http://127.0.0.1:8765（Ctrl+C 结束）'));
