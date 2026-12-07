import type { Metadata } from "next";

import { ConfirmForm } from "./confirm-form";

// The token stays out of the Referer header of anything this page loads.
export const metadata: Metadata = { referrer: "no-referrer" };

function first(value: string | string[] | undefined): string {
  return (Array.isArray(value) ? value[0] : value) ?? "";
}

export default async function Confirm({
  searchParams,
}: {
  searchParams: Promise<Record<string, string | string[] | undefined>>;
}) {
  const params = await searchParams;
  const token = first(params.orvano_token);
  return (
    <>
      <h1>Finish signing in</h1>
      {token === "" ? (
        <p role="alert">This link has no token. Ask for a new one.</p>
      ) : (
        <ConfirmForm token={token} action={first(params.orvano_action)} />
      )}
    </>
  );
}
