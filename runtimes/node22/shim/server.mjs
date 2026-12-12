// The Node.js 22 shim (spec 0055, AC-3; spec 0053's in container contract). Listens on 0.0.0.0:$PORT, answers
// GET /_orvano/ready, and passes every other request to the handler as a web standard Request. A handler that throws
// or returns no Response gets 500 {"error":"function_failed"}; its error goes to stderr, never stdout.
import http from 'node:http';
import { Readable } from 'node:stream';
import { loadHandler } from './entry.mjs';

const port = Number.parseInt(process.env.PORT ?? '8080', 10);

let handler;
try {
  handler = await loadHandler('/workspace');
} catch (error) {
  console.error('orvano: the handler did not load:', error);
  process.exit(1);
}

function failed(res) {
  if (res.headersSent) {
    res.destroy();
    return;
  }

  const body = '{"error":"function_failed"}';
  res.writeHead(500, { 'content-type': 'application/json', 'content-length': Buffer.byteLength(body) });
  res.end(body);
}

const server = http.createServer(async (req, res) => {
  if (req.method === 'GET' && req.url === '/_orvano/ready') {
    res.writeHead(200, { 'content-type': 'text/plain' });
    res.end('ready');
    return;
  }

  try {
    const url = new URL(req.url ?? '/', 'http://localhost');
    const headers = new Headers();
    for (let i = 0; i < req.rawHeaders.length; i += 2) {
      headers.append(req.rawHeaders[i], req.rawHeaders[i + 1]);
    }

    const hasBody = req.method !== 'GET' && req.method !== 'HEAD';
    const request = new Request(url, {
      method: req.method,
      headers,
      body: hasBody ? Readable.toWeb(req) : undefined,
      duplex: hasBody ? 'half' : undefined,
    });

    const response = await handler(request);
    if (!(response instanceof Response)) {
      throw new TypeError('the handler did not return a Response');
    }

    res.statusCode = response.status;
    response.headers.forEach((value, name) => {
      if (name !== 'set-cookie') {
        res.setHeader(name, value);
      }
    });
    const cookies = response.headers.getSetCookie();
    if (cookies.length > 0) {
      res.setHeader('set-cookie', cookies);
    }

    if (response.body) {
      for await (const chunk of response.body) {
        res.write(chunk);
      }
    }

    res.end();
  } catch (error) {
    console.error('orvano: the handler failed:', error);
    failed(res);
  }
});

// Node as process 1 ignores SIGTERM unless told otherwise; the sandbox stops containers with it.
for (const signal of ['SIGTERM', 'SIGINT']) {
  process.on(signal, () => process.exit(0));
}

server.listen(port, '0.0.0.0');
