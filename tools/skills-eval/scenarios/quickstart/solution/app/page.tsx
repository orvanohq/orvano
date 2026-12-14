import { createClient } from "orvano";

// Read on every request, so a note added after the build shows too.
export const dynamic = "force-dynamic";

export default async function Home() {
  const url = process.env.ORVANO_URL;
  const project = process.env.ORVANO_PROJECT;
  if (!url || !project) {
    throw new Error("Set ORVANO_URL and ORVANO_PROJECT.");
  }
  const orvano = createClient({ url, project, storage: null });
  const { data: notes } = await orvano.db
    .from("notes")
    .select("id,title")
    .limit(100);
  return (
    <main>
      <h1>Notes</h1>
      <ul aria-label="Notes">
        {notes.map((note) => (
          <li key={String(note.id)}>{String(note.title)}</li>
        ))}
      </ul>
    </main>
  );
}
