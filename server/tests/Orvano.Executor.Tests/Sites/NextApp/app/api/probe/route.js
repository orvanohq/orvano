import net from 'node:net';

export const dynamic = 'force-dynamic';

function connect(host, port) {
  return new Promise((resolve) => {
    const socket = net.connect({ host, port: Number(port), timeout: 3000 });
    socket.once('connect', () => {
      socket.destroy();
      resolve('connected');
    });
    socket.once('timeout', () => {
      socket.destroy();
      resolve('timeout');
    });
    socket.once('error', (error) => resolve(error.code ?? 'error'));
  });
}

// The isolation probe (spec 0082, AC-13): ?tcp=host:port tries a direct TCP connect; ?proxy=1 connects to the proxy the
// environment names; ?fetch=url fetches through it.
export async function GET(request) {
  const params = new URL(request.url).searchParams;
  const tcp = params.get('tcp');
  if (tcp) {
    const at = tcp.lastIndexOf(':');
    return Response.json({ tcp: await connect(tcp.slice(0, at), tcp.slice(at + 1)) });
  }

  if (params.get('proxy')) {
    const proxy = new URL(process.env.HTTP_PROXY ?? 'http://0.0.0.0:0');
    return Response.json({ proxy: await connect(proxy.hostname, proxy.port) });
  }

  const target = params.get('fetch');
  if (target) {
    const started = Date.now();
    try {
      const answer = await fetch(target, { signal: AbortSignal.timeout(20000) });
      return Response.json({ status: answer.status, body: (await answer.text()).slice(0, 200), ms: Date.now() - started });
    } catch (error) {
      // fetch tunnels through the proxy with CONNECT even for http targets, and undici turns the proxy's 403 into an
      // error without the status, so a refusal is an error that comes fast and is not this probe's own timeout.
      return Response.json({ status: 0, error: String(error?.cause?.message ?? error?.message ?? 'error'), name: String(error?.name), ms: Date.now() - started });
    }
  }

  return Response.json({ error: 'pass tcp or fetch' }, { status: 400 });
}
