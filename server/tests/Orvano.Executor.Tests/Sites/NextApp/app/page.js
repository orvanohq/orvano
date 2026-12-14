// A page rendered on the server for every request: it proves the request reached Next and that the instance's
// environment holds what Orvano set.
export const dynamic = 'force-dynamic';

export default function Home() {
  return (
    <main>
      <h1>Rendered on the server</h1>
      <p id="site">{process.env.ORVANO_SITE ?? 'no site'}</p>
      <p id="pid">{process.pid}</p>
    </main>
  );
}
