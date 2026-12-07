// A static page: it reads no cookie, so Next prerenders it. The proxy still refreshes on it.
export default function About() {
  return (
    <>
      <h1>About</h1>
      <p>
        This sample signs in with Orvano in Server Actions and keeps the session
        in two httpOnly cookies.
      </p>
    </>
  );
}
