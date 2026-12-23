# 0100. Landing page: rationale

The decision record behind [index.md](index.md).

## Context

The scope gives the public beta (feature 100) a front door: one page at `orvano.dev` on the same static site as the docs. Today `/` redirects to `/docs/`, whose overview page is written for someone who already decided to use Orvano. A full marketing site is deferred by the user's decision.

Two forces shape the page. First, honesty: the repo is public, the only releases are early alphas that do not carry the install script, and `get.orvano.dev` does not answer yet. A page that shows a one line install and says nothing sends every visitor into an error. Second, drift: the page repeats commands the docs own, a sibling feature (90) is restructuring those docs at the same time, and a front page is the last thing anyone rereads.

The design system is built for a dense console. It has one accent, no shadows, no motion and a type scale that stops at 32px. The page has to look like the same product without borrowing effects the system rules out.

## Options considered

### Where the page lives

**Option 1: a hand written Astro page outside Starlight (chosen).** Full control of markup, weight and look; no docs CSS or script on the page. It needs its own header and a few lines of theme script.

**Option 2: Starlight's `StarlightPage` with the splash template.** Gives the header, search and theme select for nothing. It also brings the docs shell's CSS and scripts, puts the page's look at the mercy of Starlight's layout, and ties it to files feature 90 is changing now.

**Option 3: a docs page with Starlight's hero at `src/content/docs/index.mdx`.** The least code. It would enter the docs collection, so it would appear in `llms.txt`'s sources, the `.md` route and the server's embedded docs pack, and break spec 0085's parity rules.

### How the commands stay true

**Option 1: read them from the docs source at build time (chosen).** Nothing to keep in step, and a missing source fails the build. The page may change without anyone touching it, which the `startsWith` guard and the drift test bound.

**Option 2: type them on the page and compare in a test.** Simpler by one function. Every docs change then needs a second edit, and the first signal is a red CI run on someone else's pull request.

**Option 3: move the commands into a shared file both pages import.** One source as well, but the docs pages may use no component but `<Sample>` and `<Starter>` (spec 0069), so their inline `bash` blocks could not read it.

### What the hero shows

**Option 1: an agent's session with the change that waits (chosen).** It shows the two things that set Orvano apart, agents do the work and a person keeps the last word, with real tool names in the console's own table style.

**Option 2: the design system's cover art.** On brand, but it says nothing about the product.

**Option 3: a console screenshot.** It would age with every console change (feature 89 is changing it now), weigh far more, and need a light, a dark and a phone version.

## Rationale

The page is small enough that a framework, a theme or a content system costs more than it gives. Option 1 in each case keeps the page readable in one sitting and independent of the docs shell, while the build reads the few facts that would rot.

The OAuth setup is shown rather than the pasted token: it is the shortest, it puts no secret in a file, and the docs call it what most clients can do. The other ways are one link away.

The status sits next to the install command, not only in the header, because that is where a reader acts on it. AC-7 ties it to the docs page's own sentence, so the two can only change together.

The hero title goes past the type scale because a front page is read from further away than a console. It is one recorded exception, not a new token, so nothing in the console changes.
