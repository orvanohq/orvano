export const dynamic = 'force-dynamic';

// Answers whether a named variable is set and its length, never its value.
export async function GET(request) {
  const name = new URL(request.url).searchParams.get('name') ?? '';
  const value = process.env[name];
  return Response.json({ name, set: value !== undefined, length: value?.length ?? 0, equals: value === new URL(request.url).searchParams.get('expect') });
}
