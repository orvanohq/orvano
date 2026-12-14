// The greet function on Node.js 22: GET /?name=Ada answers {"hello": "Ada"}.
export default async function handler(request) {
  const url = new URL(request.url);
  return Response.json({ hello: url.searchParams.get("name") ?? "world" });
}
