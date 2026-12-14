### Stack

- Next.js App Router app on the `orvano` SDK and its `orvano/next` helpers.
- `proxy.ts` refreshes the session cookie on every request; `app/page.tsx` reads the user in a Server Component with `createServerClient`; `app/sign-in/actions.ts` holds the sign in, sign up and sign out Server Actions.
- `.env.local` holds `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT`.
- Run it with `npm install` then `npm run dev`.
