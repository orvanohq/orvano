import { useMcpSetupQuery } from "@/ai/agents/mcp-setup";

/**
 * The address apps call, from the server's own settings: the console may be on another host (spec 0105, AC-13). Until it
 * is known, and when the read fails, a fixed width placeholder holds its place, never the address this page is on.
 */
export function InstanceAddress() {
  const setup = useMcpSetupQuery();
  if (!setup.data) {
    return <span aria-hidden="true" className="inline-block h-4 w-24" />;
  }
  return (
    <span className="truncate font-mono text-mono-small text-ink-muted">
      {new URL(setup.data.server_url).host}
    </span>
  );
}
