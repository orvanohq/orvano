// The probe function of the executor's Docker suites (spec 0053). It runs inside a sandbox container and reports what
// it can and cannot do, so every test can ask from the inside. Plain Node, no packages: node's fetch ignores
// HTTP_PROXY, so the egress routes speak to the proxy by hand.
const http = require('node:http');
const net = require('node:net');
const dns = require('node:dns');
const fs = require('node:fs');
const cp = require('node:child_process');

const json = (res, status, value) => {
  const body = Buffer.from(JSON.stringify(value));
  res.writeHead(status, { 'content-type': 'application/json', 'content-length': body.length });
  res.end(body);
};

const proxy = () => {
  const url = new URL(process.env.HTTP_PROXY || 'http://127.0.0.1:1');
  return { host: url.hostname, port: Number(url.port || 80) };
};

// Sends raw bytes to the egress proxy and reads what comes back until the socket closes or the deadline.
const throughProxy = (head, after, timeoutMs) => new Promise((resolve) => {
  const { host, port } = proxy();
  const socket = net.connect({ host, port });
  let data = Buffer.alloc(0);
  let tunnelled = false;
  const done = (error) => {
    socket.destroy();
    resolve({ error, text: data.toString('latin1') });
  };
  socket.setTimeout(timeoutMs, () => done('timeout'));
  socket.on('connect', () => socket.write(head));
  socket.on('data', (chunk) => {
    data = Buffer.concat([data, chunk]);
    if (after && !tunnelled && data.includes('\r\n\r\n')) {
      tunnelled = true;
      if (/^HTTP\/1\.[01] 200/.test(data.toString('latin1'))) {
        data = Buffer.alloc(0);
        socket.write(after);
      } else {
        done();
      }
    }
  });
  socket.on('error', (e) => done(e.code || e.message));
  socket.on('end', () => done());
});

const parse = (text) => {
  const end = text.indexOf('\r\n\r\n');
  const head = end >= 0 ? text.slice(0, end) : text;
  const lines = head.split('\r\n');
  const status = Number((lines[0].match(/^HTTP\/1\.[01] (\d{3})/) || [])[1] || 0);
  const headers = {};
  for (const line of lines.slice(1)) {
    const i = line.indexOf(':');
    if (i > 0) headers[line.slice(0, i).trim().toLowerCase()] = line.slice(i + 1).trim();
  }
  return { status, headers, body: end >= 0 ? text.slice(end + 4) : '' };
};

const routes = {
  '/': async () => [200, { probe: true }],
  // The in container contract (spec 0053, API surface): 200 once ready.
  '/_orvano/ready': async () => [200, 'ready'],
  '/echo': async (q, req, body) => [200, {
    method: req.method, url: req.url, headers: req.headers, body: body.toString('utf8'),
  }],
  '/env': async () => [200, process.env],
  '/id': async () => [200, { uid: process.getuid(), gid: process.getgid(), cwd: process.cwd(), groups: process.getgroups() }],
  '/tcp': async (q) => [200, await new Promise((resolve) => {
    const socket = net.connect({ host: q.get('host'), port: Number(q.get('port')) });
    const done = (result) => { socket.destroy(); resolve(result); };
    socket.setTimeout(Number(q.get('timeout') || 3000), () => done({ ok: false, error: 'timeout' }));
    socket.on('connect', () => done({ ok: true }));
    socket.on('error', (e) => done({ ok: false, error: e.code || e.message }));
  })],
  '/http': async (q) => [200, await new Promise((resolve) => {
    const request = http.get(q.get('url'), { timeout: Number(q.get('timeout') || 3000) }, (res) => {
      let text = '';
      res.on('data', (c) => { text += c; });
      res.on('end', () => resolve({ ok: true, status: res.statusCode, body: text.slice(0, 2000) }));
    });
    request.on('timeout', () => { request.destroy(); resolve({ ok: false, error: 'timeout' }); });
    request.on('error', (e) => resolve({ ok: false, error: e.code || e.message }));
  })],
  '/dns': async (q) => [200, await new Promise((resolve) => {
    dns.lookup(q.get('name'), { all: true }, (e, addresses) =>
      resolve(e ? { ok: false, error: e.code || e.message } : { ok: true, addresses: addresses.map((a) => a.address) }));
  })],
  // CONNECT host:port through the egress proxy, then one GET over the tunnel.
  '/connect': async (q) => {
    const target = q.get('target');
    const host = q.get('host') || target.replace(/:\d+$/, '').replace(/^\[|\]$/g, '');
    const head = `CONNECT ${target} HTTP/1.1\r\nHost: ${target}\r\n\r\n`;
    const after = `GET ${q.get('path') || '/'} HTTP/1.1\r\nHost: ${host}\r\nConnection: close\r\n\r\n`;
    const first = await throughProxy(head, after, 8000);
    return [200, { error: first.error, ...parse(first.text) }];
  },
  // A plain absolute form request through the egress proxy; host overrides the Host header.
  '/plain': async (q) => {
    const url = q.get('url');
    const host = q.get('host') || new URL(url).host;
    const result = await throughProxy(`GET ${url} HTTP/1.1\r\nHost: ${host}\r\nConnection: close\r\n\r\n`, null, 8000);
    return [200, { error: result.error, ...parse(result.text) }];
  },
  // Any raw head through the egress proxy (base64 in the body).
  '/raw': async (q, req, body) => {
    const result = await throughProxy(Buffer.from(body.toString('utf8'), 'base64'), null, 8000);
    return [200, { error: result.error, ...parse(result.text) }];
  },
  '/sleep': async (q) => {
    await new Promise((r) => setTimeout(r, Number(q.get('ms') || 1000)));
    return [200, { slept: true }];
  },
  '/alloc': async (q) => {
    const chunks = [];
    for (let i = 0; i < Number(q.get('mb') || 4096); i++) chunks.push(Buffer.alloc(1024 * 1024, 1));
    return [200, { allocated: chunks.length }];
  },
  '/crash': async () => { setTimeout(() => process.exit(3), 10); return null; },
  '/big': async (q) => [200, 'x'.repeat(Number(q.get('bytes') || 0))],
  '/fork': async (q) => {
    let started = 0;
    let error = null;
    for (let i = 0; i < Number(q.get('n') || 10); i++) {
      try {
        cp.spawn('sleep', ['30'], { stdio: 'ignore' }).on('error', (e) => { error = e.code; });
        started++;
      } catch (e) {
        error = e.code || e.message;
        break;
      }
    }
    await new Promise((r) => setTimeout(r, 500));
    const running = Number(cp.execSync('ps -o pid | wc -l').toString().trim());
    return [200, { started, running, error }];
  },
  '/write': async (q) => {
    try {
      fs.writeFileSync(q.get('path'), 'x'.repeat(Number(q.get('bytes') || 1)));
      return [200, { ok: true }];
    } catch (e) {
      return [200, { ok: false, error: e.code || e.message }];
    }
  },
  '/read': async (q) => {
    try {
      return [200, { ok: true, text: fs.readFileSync(q.get('path'), 'utf8').slice(0, 20000) }];
    } catch (e) {
      return [200, { ok: false, error: e.code || e.message }];
    }
  },
  '/exec': async (q) => {
    const result = cp.spawnSync('sh', ['-c', q.get('cmd')], { encoding: 'utf8', timeout: 10000 });
    return [200, { code: result.status, signal: result.signal, stdout: (result.stdout || '').slice(0, 20000), stderr: (result.stderr || '').slice(0, 20000) }];
  },
};

http.createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', async () => {
    const url = new URL(req.url, 'http://probe');
    const route = routes[url.pathname];
    if (!route) return json(res, 404, { error: 'no route' });
    try {
      const answer = await route(url.searchParams, req, Buffer.concat(chunks));
      if (answer === null) return;
      const [status, value] = answer;
      if (typeof value === 'string') {
        res.writeHead(status, { 'content-type': 'text/plain', 'content-length': Buffer.byteLength(value) });
        return res.end(value);
      }
      return json(res, status, value);
    } catch (e) {
      return json(res, 500, { error: e.message });
    }
  });
}).listen(Number(process.env.PORT || 8080), '0.0.0.0');
