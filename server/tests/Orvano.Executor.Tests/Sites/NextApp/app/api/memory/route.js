export const dynamic = 'force-dynamic';

const held = [];

// Allocates the given number of MiB and keeps it, so a request can push the instance past its memory limit.
export async function GET(request) {
  const mb = Number(new URL(request.url).searchParams.get('mb') ?? '64');
  for (let i = 0; i < mb; i++) {
    const chunk = Buffer.alloc(1024 * 1024, i % 251);
    held.push(chunk);
  }
  return Response.json({ held: held.length });
}
