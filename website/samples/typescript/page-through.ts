// Walks every item of an Orvano list, one page at a time, by cursor.
// Run it with Node 26: node page-through.ts https://orvano.example.com/v1/<list path>
interface Page<T> {
  data: T[];
  next_cursor: string | null;
}

export async function* pageThrough<T>(
  url: string,
  limit = 100,
): AsyncGenerator<T> {
  let cursor: string | null = null;
  do {
    const address = new URL(url);
    address.searchParams.set("limit", String(limit));
    if (cursor !== null) address.searchParams.set("cursor", cursor);

    const response = await fetch(address);
    if (!response.ok) {
      throw new Error(`${response.status} ${await response.text()}`);
    }

    const page = (await response.json()) as Page<T>;
    yield* page.data;
    // Keep every other query value the same: a cursor only works with the query that made it.
    cursor = page.next_cursor;
  } while (cursor !== null);
}

const url = process.argv[2];
if (!url) {
  console.error("Pass the URL of a list.");
  process.exit(1);
}

let count = 0;
for await (const item of pageThrough<{ id: string }>(url)) {
  console.log(item.id);
  count++;
}
console.log(`${count} items.`);
