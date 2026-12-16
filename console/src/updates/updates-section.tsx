import { useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";

import type { UpdateStatusReport } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { CopyBlock, copyOutcomeText } from "@/components/copy-block";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { Button } from "@/components/ui/button";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";
import { SettingsSection } from "@/project-settings/settings-section";

import {
  checkNow,
  errorText,
  releasesUrl,
  unknownText,
  useUpdateStatusQuery,
} from "./updates";

const titleId = "updates-title";

/**
 * Instance settings, Updates (`#updates`, spec 0095, AC-4): the version this server runs and, from the server's last
 * check of the release feed, whether a newer one is out, with the two commands that upgrade to it. Admins only.
 */
export function UpdatesSection() {
  return (
    <StatusRegion>
      <UpdatesContent />
    </StatusRegion>
  );
}

function UpdatesContent() {
  const isAdmin = hasRole(useRole(), "admin");
  const section = useRef<HTMLElement>(null);
  const client = useQueryClient();
  const query = useUpdateStatusQuery(isAdmin);
  const announce = useAnnounce();
  const [checking, setChecking] = useState(false);
  const [checkError, setCheckError] = useState<unknown>(null);

  const check = async () => {
    setChecking(true);
    setCheckError(null);
    try {
      const report = await checkNow(client);
      announce?.(
        report.status === "update_available" && report.latest
          ? `Orvano ${report.latest.version} is available.`
          : report.status === "up_to_date"
            ? "Orvano is up to date."
            : "Checked.",
      );
    } catch (error) {
      setCheckError(error);
    } finally {
      setChecking(false);
    }
  };

  usePaletteAction(
    "updates.open",
    () => {
      section.current?.scrollIntoView({ block: "start" });
      section.current?.focus({ preventScroll: true });
    },
    { enabled: isAdmin },
  );

  const canCheck =
    isAdmin &&
    !checking &&
    query.data?.check === "on" &&
    query.data.reason !== "not_a_release";

  return (
    <div id="updates" className="scroll-mt-16">
      <SettingsSection
        sectionRef={section}
        id={titleId}
        title="Updates"
        description="Once a day this server reads the list of Orvano releases. The request carries nothing about this server."
        actions={
          query.data?.check === "on" && (
            <Button
              type="button"
              variant="secondary"
              disabled={!canCheck}
              onClick={() => void check()}
            >
              {checking ? "Checking…" : "Check now"}
            </Button>
          )
        }
      >
        {query.isPending ? (
          <Loading thing="the update status" />
        ) : query.isError ? (
          <LoadError error={query.error} retry={() => void query.refetch()} />
        ) : (
          <UpdateFacts report={query.data} />
        )}
        {checkError !== null && (
          <LoadError error={checkError} retry={() => void check()} />
        )}
      </SettingsSection>
    </div>
  );
}

function UpdateFacts({ report }: { report: UpdateStatusReport }) {
  const announce = useAnnounce();
  return (
    <div className="flex flex-col gap-4">
      <p className="text-body text-ink">
        This server runs Orvano{" "}
        <span className="font-mono tabular-nums">{report.current_version}</span>
        .
      </p>
      {report.status === "up_to_date" && (
        <p className="text-body text-ink-muted">
          It is up to date. Last checked{" "}
          <When value={report.checked_at} fallback="never" />.
        </p>
      )}
      {report.status === "update_available" && report.latest && (
        <>
          <p className="rounded-md border border-border bg-brand-subtle p-3 text-body text-ink">
            Orvano{" "}
            <span className="font-mono tabular-nums">
              {report.latest.version}
            </span>{" "}
            is available
            {report.latest.published_at && (
              <>
                {" "}
                (published <When value={report.latest.published_at} />)
              </>
            )}
            .{" "}
            <a
              href={report.latest.release_url}
              target="_blank"
              rel="noreferrer"
              className="text-brand-ink underline underline-offset-2"
            >
              Read the release notes
              <span className="sr-only"> (opens in a new tab)</span>
            </a>
          </p>
          <p className="text-body text-ink-muted">
            Run these on the server, in order. The upgrade backs up first, then
            stops Orvano for a few minutes while it runs the database
            migrations. <code>sudo orvano server rollback</code> undoes it.
          </p>
          {report.upgrade_commands.map((command, index) => (
            <CopyBlock
              key={command}
              text={command}
              label={
                index === 0 ? "Command that updates the CLI" : "Upgrade command"
              }
              onCopied={(outcome) => announce?.(copyOutcomeText[outcome])}
            />
          ))}
          <p className="text-small text-ink-muted">
            Installed the CLI with Homebrew, Scoop, winget or npm? Update it
            with that tool instead of the first command.
          </p>
        </>
      )}
      {report.status === "unknown" &&
        (report.reason === "check_off" ? (
          <p className="text-body text-ink-muted">
            Update checks are off (<code>ORVANO_UPDATE_CHECK=false</code>). See
            the{" "}
            <a
              href={releasesUrl}
              target="_blank"
              rel="noreferrer"
              className="text-brand-ink underline underline-offset-2"
            >
              releases on GitHub
              <span className="sr-only"> (opens in a new tab)</span>
            </a>
            .
          </p>
        ) : (
          <p className="text-body text-ink-muted">
            {unknownText[report.reason ?? ""] ??
              "The server does not know whether an update is out."}
          </p>
        ))}
      {report.last_error && report.reason !== "check_off" && (
        <p className="text-small text-ink-muted">
          {errorText[report.last_error] ?? "The last check failed."}
        </p>
      )}
    </div>
  );
}
