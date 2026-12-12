// The runtime check function for node22 (spec 0055, AC-3 and AC-12): its version, uid, and outbound HTTP through
// both fetch and node:http, which must find the sandbox's proxy on their own.
import http from 'node:http';

function viaHttp(to) {
  return new Promise((resolve) => {
    const request = http.get(to, { timeout: 5000 }, (res) => {
      let body = '';
      res.on('data', (chunk) => { body += chunk; });
      res.on('end', () => resolve({ status: res.statusCode, body }));
    });
    request.on('timeout', () => request.destroy(new Error('timeout')));
    request.on('error', (e) => resolve({ status: 0, body: e.code || e.message }));
  });
}

export default async function handler(request) {
  const url = new URL(request.url);
  const to = url.searchParams.get('to');
  switch (url.pathname) {
    case '/version':
      return Response.json({ version: process.versions.node, uid: process.getuid() });
    case '/fetch': {
      const res = await fetch(to);
      return Response.json({ status: res.status, body: await res.text() });
    }
    case '/http':
      return Response.json(await viaHttp(to));
    case '/throw':
      throw new Error('runtime-check-error');
    default:
      return new Response('hi');
  }
}
