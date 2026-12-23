import { announce } from "@/palette/store";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2, Power } from "lucide-react";
import { useState } from "react";
import type { Webhook } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";

import { updateWebhook, webhooksKey } from "./webhooks";
import { formatDate } from "@/lib/time";

/**
 * The banner of an endpoint that turned itself off after failing too long (spec 0058, AC-13, AC-18): since when it
 * failed, and for developers a Turn on button, which starts its health again. Nothing for an endpoint a member
 * turned off.
 */
export function OffBanner({
  project,
  webhook,
  canChange,
}: {
  project: string;
  webhook: Webhook;
  canChange: boolean;
}) {
  const client = useQueryClient();
  const [pending, setPending] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  if (webhook.enabled || webhook.disabled_reason !== "failing") {
    return null;
  }

  const turnOn = async () => {
    setProblem(null);
    setPending(true);
    try {
      await updateWebhook(project, webhook.id, { enabled: true });
      await client.invalidateQueries({ queryKey: webhooksKey(project) });
      announce("The webhook is on.");
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setPending(false);
    }
  };

  return (
    <div className="flex flex-col gap-2 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
      <p className="font-semibold">{webhook.url} turned itself off</p>
      <p>
        Every message to it failed
        {webhook.failing_since
          ? ` since ${formatDate(webhook.failing_since)}`
          : ""}
        , so Orvano stopped sending and told the organization&apos;s admins. Fix
        the endpoint, then turn it back on. Messages made while it was off are
        not sent; use Recover failed for the ones that failed before.
      </p>
      {canChange && (
        <div>
          <Button
            variant="secondary"
            size="sm"
            disabled={pending}
            onClick={() => void turnOn()}
          >
            {pending ? (
              <Loader2 aria-hidden="true" className="animate-spin" />
            ) : (
              <Power aria-hidden="true" />
            )}
            Turn on {webhook.url}
          </Button>
        </div>
      )}
      <ActionAlert problem={problem} />
    </div>
  );
}
