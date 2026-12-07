"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import type { MouseEvent } from "react";

import { signInRoute } from "./session";

export const linkClass =
  "rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring";

/** A link back to sign in that keeps `next`, so signing in still lands where the person was going. */
export function BackToSignIn({ onLeave }: { onLeave?: () => void }) {
  const router = useRouter();
  return (
    <Link
      href={signInRoute}
      className={`w-fit ${linkClass}`}
      onClick={(event: MouseEvent<HTMLAnchorElement>) => {
        onLeave?.();
        if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
          return;
        }
        event.preventDefault();
        router.push(signInRoute + window.location.search);
      }}
    >
      Back to sign in
    </Link>
  );
}
