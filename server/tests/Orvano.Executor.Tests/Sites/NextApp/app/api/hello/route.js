export const dynamic = 'force-dynamic';

export async function GET(request) {
  const url = new URL(request.url);
  return Response.json({
    message: 'hello from a route',
    host: request.headers.get('host'),
    forwardedFor: request.headers.get('x-forwarded-for'),
    forwardedHost: request.headers.get('x-forwarded-host'),
    forwardedProto: request.headers.get('x-forwarded-proto'),
    cookie: request.headers.get('cookie'),
    query: url.searchParams.get('q'),
    pid: process.pid,
  });
}

export async function POST(request) {
  const body = await request.arrayBuffer();
  return Response.json({ received: body.byteLength });
}
