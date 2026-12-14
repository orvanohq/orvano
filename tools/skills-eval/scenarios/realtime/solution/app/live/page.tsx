import { LiveMessages } from "./live-messages";

// Read the environment on every request, so the same build runs against any server.
export const dynamic = "force-dynamic";

export default function Live() {
  const url = process.env.ORVANO_URL;
  const project = process.env.ORVANO_PROJECT;
  if (!url || !project) {
    throw new Error("Set ORVANO_URL and ORVANO_PROJECT.");
  }
  return (
    <main>
      <h1>Messages</h1>
      <LiveMessages url={url} project={project} />
    </main>
  );
}
