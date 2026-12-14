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

// The isolation probe (spec 0082, AC-13): ?tcp=host:port tries a direct TCP connect; ?fetch=url fetches through the
// proxy the environment names.
export async function GET(request) {
  const params = new URL(request.url).searchParams;
  const tcp = params.get('tcp');
  if (tcp) {
    const at = tcp.lastIndexOf(':');
    return Response.json({ tcp: await connect(tcp.slice(0, at), tcp.slice(at + 1)) });
  }

  const target = params.get('fetch');
  if (target) {
    try {
      const answer = await fetch(target, { signal: AbortSignal.timeout(5000) });
      return Response.json({ status: answer.status, body: (await answer.text()).slice(0, 200) });
    } catch (error) {
      return Response.json({ status: 0, error: String(error?.cause?.code ?? error?.name ?? 'error') });
    }
  }

  return Response.json({ error: 'pass tcp or fetch' }, { status: 400 });
}
