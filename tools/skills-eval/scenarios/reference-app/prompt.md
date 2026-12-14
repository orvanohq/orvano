Build a small "board" app on Orvano in this folder, from start to finish, on your own.

This folder holds a bare Next.js app (App Router, TypeScript) with no backend yet. The Orvano project on the server is empty: no tables, no buckets, no rules. Orvano's agent skills are installed in this project; use them to learn how to build each part on Orvano.

## The app

People sign up with an email and a password, then post short messages, each with an optional image, on one shared board. Everyone who is signed in sees every post, live, and may change only their own.

- Page `/sign-up`: a form with fields labelled `Email` and `Password` and a button `Sign up`. Signing up signs the person in and lands on `/`.
- Page `/sign-in`: the same fields and a button `Sign in`. Signing in lands on `/`.
- Page `/` (the board), for signed in people only: a guest who opens it is sent to `/sign-in`. It has a button `Sign out` (which signs out and leaves the board), and a form to post: a text field labelled `Message`, a file input labelled `Image` (optional) and a button `Post`.
- Under the form, every post on the board, newest first, as `<ul aria-label="Posts">` with one `<li>` per post holding its message and, when it has one, its image as a plain `<img>` tag (not `next/image`).
- A post someone makes, here or in another browser or by another person, appears on every open board without a reload.

## The backend

- A table `posts` with a required text column `body` (the message). A row with only `body` is a valid post: the server records who made it and when, and the image is optional. How a post points to its image is up to you.
- A bucket `images` for the posts' images. It accepts only PNG, JPEG and WebP images of at most 5 MiB each. Store each image exactly as uploaded (do not resize or convert it).
- The rules, enforced by Orvano itself, not only by the app: a guest can read, create or change nothing, neither posts nor images. Every signed in person may read every post and every image, and may create posts and upload images. Only the person who made a post or uploaded an image may change or delete it.

## What is ready

- `ORVANO_URL` and `ORVANO_PROJECT` are set in your environment. The build and the running app get exactly these two variables and nothing else from Orvano, so the app must derive anything else it needs from them (its own `.env.local`, props passed to the browser).
- `ORVANO_TOKEN` is your agent token for the `orvano` CLI, which is on your PATH. It is for you, never for app code: the app holds no key or token.
- The `orvano` MCP server is connected.
- `pnpm add orvano` installs the SDK of this server's release. Use pnpm.

No person will answer questions during this run, and an approval request is answered for you. When `pnpm build` passes and the app does all of this, stop.
