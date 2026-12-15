import { CircleAlert, CircleCheck, Clock } from "lucide-react";

import type { Domain } from "@orvano/management";

import { useNow, whenText } from "@/lib/time";

import { isFailingDomain } from "../sites";

/** A domain's status in words (spec 0090, AC-12), the failing case by `isFailingDomain`. */
export function useDomainStatusText(domain: Domain): string {
  // Read the shared clock, so a relative time refreshes.
  useNow();
  if (isFailingDomain(domain)) {
    return `Verified, checks failing since ${whenText(domain.verification.failing_since ?? "")}`;
  }
  return domain.status === "verified"
    ? "Verified"
    : domain.status === "pending"
      ? "Pending verification"
      : domain.status;
}

/** A domain's status as an icon and words, never colour alone. */
export function DomainStatus({ domain }: { domain: Domain }) {
  const text = useDomainStatusText(domain);
  const failing = isFailingDomain(domain);
  const Icon = failing
    ? CircleAlert
    : domain.status === "verified"
      ? CircleCheck
      : Clock;
  return (
    <span className="inline-flex items-center gap-1.5 text-body text-ink">
      <Icon
        aria-hidden="true"
        className={
          failing
            ? "size-4 shrink-0 text-warning"
            : domain.status === "verified"
              ? "size-4 shrink-0 text-success"
              : "size-4 shrink-0 text-ink-muted"
        }
      />
      {text}
    </span>
  );
}
