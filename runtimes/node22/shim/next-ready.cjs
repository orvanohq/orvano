'use strict';
// Preloaded into a Next.js site's server (spec 0082, AC-4): answers GET /_orvano/ready with 200 on the server Next
// opens, before Next sees the request, so the executor knows when the instance is ready. Every other request reaches
// Next unchanged. Orvano never forwards a /_orvano/ path from outside, so only the executor reaches this answer.
const http = require('node:http');

const emit = http.Server.prototype.emit;
http.Server.prototype.emit = function emitWithReady(event, request, response) {
  if (event === 'request' && request.method === 'GET' && request.url === '/_orvano/ready') {
    response.writeHead(200, { 'content-type': 'text/plain; charset=utf-8', 'cache-control': 'no-store' });
    response.end('ok\n');
    return true;
  }

  return emit.apply(this, arguments);
};
