// Lists every member of your Orvano organization with their role.
// It runs in the browser on your Orvano console's own address, where the console session cookie is sent.
type MemberRole = "admin" | "developer" | "viewer";

type Member = {
  id: string;
  account_id: string;
  email: string | null;
  name: string | null;
  role: MemberRole;
  created_at: string;
  updated_at: string;
  last_seen_at: string | null;
};

type Page<T> = { data: T[]; next_cursor: string | null };

export async function listMembers(): Promise<Member[]> {
  const members: Member[] = [];
  let cursor: string | null = null;
  do {
    const path: string = cursor
      ? `/v1/members?cursor=${encodeURIComponent(cursor)}`
      : "/v1/members";
    const response = await fetch(path, {
      credentials: "same-origin",
      headers: { Accept: "application/json" },
    });
    if (!response.ok) {
      const problem = (await response.json()) as {
        detail: string;
        hint: string;
      };
      throw new Error(`${problem.detail} ${problem.hint}`);
    }

    const page = (await response.json()) as Page<Member>;
    members.push(...page.data);
    cursor = page.next_cursor;
  } while (cursor);

  return members;
}

for (const member of await listMembers()) {
  console.log(
    `${member.name ?? "A removed member"} (${member.email ?? "no email"}): ${member.role}`,
  );
}
