import { useId } from "react";

import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { SettingsSection } from "@/project-settings/settings-section";

import { clockTime } from "./inspector";
import { useRealtimeStatsQuery } from "./stats";

function Tile({
  label,
  value,
  large = false,
}: {
  label: string;
  value: number;
  large?: boolean;
}) {
  return (
    <div
      className={
        large
          ? "col-span-2 flex flex-col gap-1 rounded-md border border-border bg-surface-subtle p-4"
          : "flex flex-col gap-1 rounded-md border border-border bg-surface-subtle p-4"
      }
    >
      <dt className="text-small text-ink-muted">{label}</dt>
      <dd
        className={
          large ? "text-h1 font-semibold text-ink" : "text-h2 text-ink"
        }
      >
        {value.toLocaleString("en-US")}
      </dd>
    </div>
  );
}

/**
 * Connections (spec 0050, AC-12): the project's live sockets on the server that answered, by caller kind, with their
 * subscriptions and presence members. Every role sees it; it counts again every 5 seconds while the page is visible.
 */
export function ConnectionsSection({ project }: { project: string }) {
  const id = useId();
  const stats = useRealtimeStatsQuery(project);
  return (
    <SettingsSection
      id={`${id}-title`}
      title="Connections"
      description="Realtime sockets signed in to this project right now."
    >
      {stats.isPending ? (
        <TableSkeleton label="Counting connections" />
      ) : stats.isError ? (
        <LoadError error={stats.error} retry={() => void stats.refetch()} />
      ) : (
        <div className="flex flex-col gap-3">
          <dl className="grid grid-cols-2 gap-3 sm:grid-cols-4 lg:grid-cols-8">
            <Tile label="Connections" value={stats.data.connections} large />
            <Tile label="Users" value={stats.data.callers.users} />
            <Tile label="Guests" value={stats.data.callers.guests} />
            <Tile label="API keys" value={stats.data.callers.api_keys} />
            <Tile label="Agents" value={stats.data.callers.agents} />
            <Tile label="Subscriptions" value={stats.data.subscriptions} />
            <Tile
              label="Presence members"
              value={stats.data.presence_members}
            />
          </dl>
          <p className="text-caption text-ink-muted">
            Counted on the server that answered · updated{" "}
            <time dateTime={stats.data.measured_at}>
              {clockTime(stats.data.measured_at).slice(0, 8)}
            </time>
            {stats.data.connections === 0 &&
              " · No live connections right now."}
          </p>
        </div>
      )}
    </SettingsSection>
  );
}
