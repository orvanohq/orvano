import { redirect } from "next/navigation";
import { createServerClient } from "orvano/next";

import type { Database } from "../../orvano-types";
import { addNote, deleteNote, toggleNote } from "./actions";
import { LiveNotes } from "./live-notes";

// A typed list on the server (spec 0036): `createServerClient<Database>()` makes `db.from("notes")` know the
// table's columns, and `select` narrows each row to the fields it names.
export default async function Notes() {
  const orvano = await createServerClient<Database>();
  if ((await orvano.session.get()) === null) {
    redirect("/sign-in");
  }

  const { data: notes } = await orvano.db
    .from("notes")
    .select("id,title,done")
    .order("created_at")
    .limit(100);

  return (
    <>
      <h1>Your notes</h1>
      <LiveNotes />
      <form action={addNote}>
        <label>
          New note
          <input name="title" required maxLength={200} />
        </label>
        <button type="submit">Add note</button>
      </form>
      {notes.length === 0 ? (
        <p>No notes yet.</p>
      ) : (
        <ul aria-label="Notes" className="notes">
          {notes.map((note) => (
            <li key={note.id}>
              <span className={note.done === true ? "done" : undefined}>
                {note.title}
              </span>
              <span className="note-state">
                {note.done === true ? "Done" : "Open"}
              </span>
              <form action={toggleNote}>
                <input type="hidden" name="id" value={note.id} />
                <input
                  type="hidden"
                  name="done"
                  value={String(note.done === true)}
                />
                <button
                  type="submit"
                  className="secondary"
                  aria-label={`${note.done === true ? "Reopen" : "Mark done"}: ${note.title}`}
                >
                  {note.done === true ? "Reopen" : "Mark done"}
                </button>
              </form>
              <form action={deleteNote}>
                <input type="hidden" name="id" value={note.id} />
                <button
                  type="submit"
                  className="secondary"
                  aria-label={`Delete: ${note.title}`}
                >
                  Delete
                </button>
              </form>
            </li>
          ))}
        </ul>
      )}
    </>
  );
}
