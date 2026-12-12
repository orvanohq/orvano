// An Orvano function on Node.js 22. The default export takes a web standard Request and returns a Response.
// Outbound fetch() calls go through the sandbox's proxy on their own.
export default async function handler(request) {
  const url = new URL(request.url);
  return Response.json({ message: 'Hello from Orvano', method: request.method, path: url.pathname });
}
