import { useId, useState } from "react";

import { CopyBlock, type CopyOutcome } from "@/components/copy-block";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { useMcpSetupQuery } from "@/ai/agents/mcp-setup";
import { usePlatformsQuery } from "@/project-settings/platforms";
import { Link } from "@/router/navigation";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

import { quickStartStorageKey, quickStarts, type QuickStart } from "./snippets";

const linkClass =
  "rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2";

function storedTab(): QuickStart["id"] {
  try {
    const stored = window.localStorage.getItem(quickStartStorageKey);
    return quickStarts.find((start) => start.id === stored)?.id ?? "flutter";
  } catch {
    return "flutter";
  }
}

/**
 * "Connect your app" (spec 0084, AC-16): Flutter, Next.js and TypeScript, each with its docs page's install text, a
 * block with this server's address and the project's ID, and a link to the full guide. The chosen tab is kept in
 * `localStorage`. With no platform yet it opens with a note, because browsers and apps reach Orvano only from one.
 */
export function QuickStartSection({
  project,
  onCopied,
}: {
  project: string;
  onCopied: (outcome: CopyOutcome) => void;
}) {
  const id = useId();
  const [tab, setTab] = useState<QuickStart["id"]>(storedTab);
  const setup = useMcpSetupQuery();
  const platforms = usePlatformsQuery(project);
  const noPlatform =
    platforms.isSuccess && (platforms.data.pages[0]?.data.length ?? 0) === 0;

  const choose = (value: string) => {
    const next = quickStarts.find((start) => start.id === value);
    if (!next) {
      return;
    }
    setTab(next.id);
    try {
      window.localStorage.setItem(quickStartStorageKey, next.id);
    } catch {
      // A browser that refuses storage keeps the choice for this visit only.
    }
  };

  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-4 rounded-lg border border-border bg-surface p-4 sm:p-6"
    >
      <h2 id={`${id}-title`} className="text-h2 text-ink">
        Connect your app
      </h2>
      {noPlatform && (
        <p className="rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink">
          Add your app as a platform first: browsers and apps reach Orvano only
          from a registered platform.{" "}
          <Link
            href={projectHref(pages.settingsPlatforms.path, project)}
            className={linkClass}
          >
            Open Settings, Platforms
          </Link>
        </p>
      )}
      <Tabs value={tab} onValueChange={choose} className="flex flex-col gap-4">
        <TabsList aria-label="Platforms" className="flex-wrap">
          {quickStarts.map((start) => (
            <TabsTrigger key={start.id} value={start.id}>
              {start.name}
            </TabsTrigger>
          ))}
        </TabsList>
        {quickStarts.map((start) => (
          <TabsContent
            key={start.id}
            value={start.id}
            className="flex flex-col gap-3"
          >
            <p className="text-body text-ink-muted">{start.install.intro}</p>
            <CopyBlock
              label={start.install.label}
              file={start.install.file}
              text={start.install.text}
              onCopied={onCopied}
            />
            <p className="text-body text-ink-muted">{start.code.intro}</p>
            {setup.isPending ? (
              <Loading thing="the server address" />
            ) : setup.isError ? (
              <LoadError
                error={setup.error}
                retry={() => void setup.refetch()}
                compact
              />
            ) : (
              <CopyBlock
                label={start.code.label}
                file={start.code.file}
                text={start.code.text({
                  serverUrl: setup.data.server_url,
                  project,
                })}
                onCopied={onCopied}
              />
            )}
            <p className="text-small text-ink-muted">
              <a href={start.guide} className={linkClass}>
                Full guide
                <span className="sr-only"> for {start.name}</span>
              </a>
            </p>
          </TabsContent>
        ))}
      </Tabs>
    </section>
  );
}
