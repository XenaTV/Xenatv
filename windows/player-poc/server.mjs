import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Writable } from 'node:stream';

const root = path.dirname(fileURLToPath(import.meta.url));
const fixtureDir = path.join(root, 'fixtures');
const allowed = new Set(['xenatv-poc.wav', 'xenatv-poc.srt', 'xenatv-poc.vtt']);
const observations = [];
const expectedUserAgent = 'XenaTV-PoC-LibVLC/1.0';
const expectedReferer = 'http://127.0.0.1:4178/local-player-test';
const fixtureUsername = 'fixture-only';
const fixturePassword = 'not-a-secret';
const mime = { '.wav': 'audio/wav', '.srt': 'application/x-subrip; charset=utf-8', '.vtt': 'text/vtt; charset=utf-8' };

function safeReferrer(raw) {
  if (!raw) return null;
  try {
    const u = new URL(raw);
    return `${u.origin}${u.pathname}`;
  } catch { return '[invalid]'; }
}

function observe(req) {
  const item = {
    method: req.method,
    path: new URL(req.url, 'http://127.0.0.1').pathname,
    userAgent: String(req.headers['user-agent'] ?? '').slice(0, 120),
    hasReferer: Boolean(req.headers.referer),
    referer: safeReferrer(req.headers.referer),
    hasRange: Boolean(req.headers.range),
    range: String(req.headers.range ?? '').slice(0, 80),
  };
  observations.push(item);
  if (observations.length > 100) observations.shift();
  return item;
}

function send(res, status, type, body, headers = {}) {
  res.writeHead(status, { 'content-type': type, 'cache-control': 'no-store', 'x-content-type-options': 'nosniff', ...headers });
  res.end(body);
}

function streamFixture(req, res, name, observation = null) {
  if (!allowed.has(name)) return send(res, 404, 'text/plain; charset=utf-8', 'not found');
  const file = path.join(fixtureDir, name);
  if (!fs.existsSync(file)) return send(res, 404, 'text/plain; charset=utf-8', 'fixture not generated');
  const stat = fs.statSync(file);
  const range = req.headers.range;
  const match = typeof range === 'string' && /^bytes=(\d*)-(\d*)$/.exec(range);
  if (!observation) observe(req);
  if (match) {
    const start = match[1] ? Number(match[1]) : 0;
    const end = match[2] ? Math.min(Number(match[2]), stat.size - 1) : stat.size - 1;
    if (start > end || start >= stat.size) return send(res, 416, 'text/plain', 'range not satisfiable', { 'content-range': `bytes */${stat.size}` });
    res.writeHead(206, { 'content-type': mime[path.extname(name)], 'content-length': end - start + 1, 'accept-ranges': 'bytes', 'content-range': `bytes ${start}-${end}/${stat.size}`, 'cache-control': 'no-store' });
    return fs.createReadStream(file, { start, end }).pipe(res);
  }
  res.writeHead(200, { 'content-type': mime[path.extname(name)], 'content-length': stat.size, 'accept-ranges': 'bytes', 'cache-control': 'no-store' });
  return fs.createReadStream(file).pipe(res);
}

function authorizeProbe(req, url, observation) {
  const accepted = url.searchParams.get('username') === fixtureUsername
    && url.searchParams.get('password') === fixturePassword
    && req.headers['user-agent'] === expectedUserAgent
    && safeReferrer(req.headers.referer) === expectedReferer;
  observation.accepted = accepted;
  return accepted;
}

function handler(req, res) {
  const u = new URL(req.url, 'http://127.0.0.1');
  if (u.pathname === '/' || u.pathname === '/index.html') {
    return send(res, 200, 'text/html; charset=utf-8', fs.readFileSync(path.join(root, 'index.html')));
  }
  if (u.pathname === '/health') return send(res, 200, 'application/json', JSON.stringify({ ok: true, scope: 'loopback-only' }));
  if (u.pathname === '/probe/requests' && req.method === 'GET') return send(res, 200, 'application/json', JSON.stringify(observations));
  if (u.pathname === '/probe/clear' && req.method === 'POST') { observations.length = 0; return send(res, 200, 'application/json', '{"cleared":true}'); }
  if (u.pathname === '/probe/headers') {
    const item = observe(req);
    const accepted = authorizeProbe(req, u, item);
    return send(res, accepted ? 200 : 403, 'application/json', JSON.stringify({ ok: accepted, observed: item }));
  }
  if (u.pathname === '/probe/media') {
    const item = observe(req);
    if (!authorizeProbe(req, u, item)) return send(res, 403, 'text/plain; charset=utf-8', 'synthetic credential or required header mismatch');
    return streamFixture(req, res, 'xenatv-poc.wav', item);
  }
  if (u.pathname === '/catalog.m3u') {
    const body = '#EXTM3U\n#EXTINF:-1 tvg-id="xenatv-poc-audio" group-title="PoC local",XenaTV PoC local audio\n/fixtures/xenatv-poc.wav\n';
    return send(res, 200, 'audio/x-mpegurl; charset=utf-8', body);
  }
  if (u.pathname === '/xtream/get.php') {
    observe(req);
    const body = '#EXTM3U\n#EXTINF:-1 tvg-id="fixture.live.1" group-title="PoC",Fixture live item\nhttp://127.0.0.1:4178/fixtures/xenatv-poc.wav\n';
    return send(res, 200, 'audio/x-mpegurl; charset=utf-8', body);
  }
  if (u.pathname === '/xtream/player_api.php') {
    observe(req);
    const action = u.searchParams.get('action') ?? '';
    const responses = {
      '': { user_info: { auth: 1, status: 'Active', message: 'synthetic fixture only' }, server_info: { url: '127.0.0.1', port: '4178', https_port: '', server_protocol: 'http' } },
      get_live_categories: [{ category_id: 'fixture-live', category_name: 'PoC live' }],
      get_live_streams: [{ num: 1, name: 'Fixture live item', stream_type: 'live', stream_id: 101, category_id: 'fixture-live', container_extension: 'wav', direct_source: 'http://127.0.0.1:4178/fixtures/xenatv-poc.wav' }],
      get_vod_categories: [{ category_id: 'fixture-movies', category_name: 'PoC movies' }],
      get_vod_streams: [{ num: 1, name: 'Fixture movie audio-only', stream_type: 'movie', stream_id: 201, category_id: 'fixture-movies', container_extension: 'wav', stream_icon: '' }],
      get_series_categories: [{ category_id: 'fixture-series', category_name: 'PoC series' }],
      get_series: [{ num: 1, name: 'Fixture series', series_id: 301, category_id: 'fixture-series', cover: '' }],
      get_series_info: { seasons: [{ season_number: 1, name: 'Season 1' }], episodes: { '1': [{ id: 302, episode_num: 1, season: 1, title: 'Fixture episode', container_extension: 'wav' }] } },
    };
    const body = responses[action];
    if (body === undefined) return send(res, 400, 'application/json; charset=utf-8', JSON.stringify({ error: 'unsupported synthetic action' }));
    return send(res, 200, 'application/json; charset=utf-8', JSON.stringify(body));
  }
  if (u.pathname.startsWith('/fixtures/')) return streamFixture(req, res, path.basename(u.pathname));
  return send(res, 404, 'text/plain; charset=utf-8', 'not found');
}

async function selfTest() {
  class MemoryResponse extends Writable {
    constructor() { super(); this.status = 0; this.headers = {}; this.chunks = []; }
    writeHead(status, headers) { this.status = status; this.headers = headers; return this; }
    _write(chunk, encoding, callback) { this.chunks.push(Buffer.from(chunk)); callback(); }
    get body() { return Buffer.concat(this.chunks); }
  }
  const dispatch = (url, method = 'GET', headers = {}) => new Promise((resolve) => {
    const res = new MemoryResponse();
    res.once('finish', () => resolve(res));
    handler({ url, method, headers }, res);
  });
  const base = 'http://127.0.0.1:4178';
  const results = [];
  const health = await dispatch('/health');
  results.push(['health route', health.status === 200 && JSON.parse(health.body).ok]);
  const playlist = await dispatch('/catalog.m3u');
  results.push(['local M3U fixture route', playlist.status === 200 && playlist.body.toString().includes('/fixtures/xenatv-poc.wav')]);
  const xtream = await dispatch('/xtream/player_api.php?action=get_vod_streams');
  const xtreamBody = JSON.parse(xtream.body);
  results.push(['synthetic Xtream VOD response route', xtream.status === 200 && xtreamBody[0]?.stream_id === 201 && xtreamBody[0]?.category_id === 'fixture-movies']);
  const xtreamSeries = await dispatch('/xtream/player_api.php?action=get_series_info&series_id=fixture-series');
  results.push(['synthetic Xtream episode response route', xtreamSeries.status === 200 && JSON.parse(xtreamSeries.body).episodes['1'][0]?.id === 302]);
  const xtreamM3u = await dispatch('/xtream/get.php?type=m3u_plus');
  results.push(['synthetic Xtream M3U route', xtreamM3u.status === 200 && xtreamM3u.body.toString().includes('Fixture live item')]);
  const range = await dispatch('/fixtures/xenatv-poc.wav', 'GET', { range: 'bytes=0-11' });
  results.push(['HTTP Range route response', range.status === 206 && range.body.length === 12 && range.headers['content-range']?.startsWith('bytes 0-11/')]);
  const probe = await dispatch(`/probe/headers?username=${fixtureUsername}&password=${fixturePassword}&probe=DO_NOT_LOG`, 'GET', { 'user-agent': expectedUserAgent, referer: `${expectedReferer}?probe=DO_NOT_LOG` });
  const observed = JSON.parse(probe.body).observed;
  const probeOk = probe.status === 200 && observed.accepted && observed.hasReferer && observed.userAgent === expectedUserAgent && observed.referer === expectedReferer;
  results.push(['required synthetic credentials/User-Agent/Referer accepted; query redacted', probeOk && !JSON.stringify(observed).includes('DO_NOT_LOG')]);
  const deniedProbe = await dispatch(`/probe/headers?username=${fixtureUsername}&password=${fixturePassword}`, 'GET', { 'user-agent': 'incorrect', referer: expectedReferer });
  results.push(['probe rejects incorrect required headers', deniedProbe.status === 403 && JSON.parse(deniedProbe.body).observed.accepted === false]);
  const deniedCredential = await dispatch('/probe/headers?username=not-the-fixture&password=not-a-secret', 'GET', { 'user-agent': expectedUserAgent, referer: expectedReferer });
  results.push(['probe rejects non-fixture credential values', deniedCredential.status === 403 && JSON.parse(deniedCredential.body).observed.accepted === false]);
  const protectedMedia = await dispatch(`/probe/media?username=${fixtureUsername}&password=${fixturePassword}`, 'GET', { 'user-agent': expectedUserAgent, referer: expectedReferer, range: 'bytes=0-11' });
  results.push(['protected media route serves only after synthetic auth and headers', protectedMedia.status === 206 && protectedMedia.body.length === 12]);
  results.push(['in-memory request record excludes query secrets', !JSON.stringify(observations).includes('DO_NOT_LOG')]);
  for (const [name, ok] of results) console.log(`${ok ? 'PASS' : 'FAIL'} ${name}`);
  if (results.some(([, ok]) => !ok)) process.exitCode = 1;
}

if (process.argv.includes('--self-test')) await selfTest();
else {
  const server = http.createServer(handler);
  server.listen(4178, '127.0.0.1', () => console.log('Loopback PoC server: http://127.0.0.1:4178/health'));
  for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => server.close(() => process.exit(0)));
}
