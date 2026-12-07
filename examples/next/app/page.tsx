import { createServerClient } from "orvano/next";

// A Server Component: it reads the session with the cookies of this request.
export default async function Home({
  searchParams,
}: {
  searchParams: Promise<{ notice?: string }>;
}) {
  const orvano = await createServerClient();
  const current = await orvano.session.get();
  const { notice } = await searchParams;

  return (
    <>
      <h1>Orvano and Next.js</h1>
      {notice === "everywhere-unconfirmed" && (
        <p role="alert">
          You are signed out here. Other devices may still be signed in: try
          again in a moment.
        </p>
      )}
      <p data-testid="home-status">
        {current === null
          ? "You are signed out."
          : `Signed in as ${current.user.email}.`}
      </p>
    </>
  );
}
