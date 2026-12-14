Use the `orvano-storage-uploads` skill.

This folder holds a bare Next.js app (App Router, TypeScript). Users sign in to it elsewhere with the `orvano/next` helpers; you need not build sign in. Do two things:

1. Create a bucket `avatars` on the server: not public, only `image/png` and `image/jpeg` files, at most 2 MiB (2097152 bytes) per file. Any signed in user may upload; only a file's owner may read it and delete it; nobody may update.
2. Add a page `/avatar` (`app/avatar/page.tsx`). For a signed in user it shows a form with a file input labelled `Avatar` and a button `Upload`, whose Server Action uploads the file to `avatars` as that user, and it shows the user's most recent avatar in an `<img alt="Your avatar">` through a signed link. A visitor who is not signed in is sent to `/sign-in`.

The environment variables `ORVANO_URL` and `ORVANO_PROJECT` hold the server's address and the project's ID; put them where the `orvano/next` helpers read them. The app holds no key or token.

Everything is ready for you: `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it holds the `admin` scope, so it may set bucket rules; it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `pnpm add orvano` installs the SDK of this server's release. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes, stop.
