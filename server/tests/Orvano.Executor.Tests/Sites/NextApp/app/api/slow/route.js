export const dynamic = 'force-dynamic';

// Answers after the given number of milliseconds without blocking the event loop.
export async function GET(request) {
  const ms = Number(new URL(request.url).searchParams.get('ms') ?? '1000');
  await new Promise((resolve) => setTimeout(resolve, ms));
  return Response.json({ waited: ms });
}
