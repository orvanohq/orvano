import { Settings } from "lucide-react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { PageHeader } from "@/components/page-header";
import { instanceSettingsItem } from "@/shell/nav";

import { BackupsSection } from "./backups-section";
import { EmailSection } from "./email-section";
import { GitHubSection } from "./github/github-section";
import { RecentAccountEmailsSection } from "./recent-account-emails-section";
import { SetupCheckSettingsSection } from "@/setup-check/setup-check-notice";
import { UpdatesSection } from "@/updates/updates-section";
import { Page } from "@/components/page";
import { FeedbackSection } from "@/feedback/feedback-section";

/**
 * `/console/settings/` (spec 0017, AC-19): the instance's own settings. Admins get the Setup check link (spec 0091,
 * AC-20), then Email (`#email`), then GitHub (`#github`, spec 0066,
 * AC-16), then Backups (`#backups`, spec 0092, AC-20), then Updates (`#updates`, spec 0095, AC-4), then Recent account
 * emails (spec 0024). Feedback (spec 0102) is the last section for every role. Someone who is
 * not an admin gets a message and no email call, and sees the GitHub section read only.
 */
export function InstanceSettingsPage() {
  const isAdmin = hasRole(useRole(), "admin");
  return (
    <Page width="form">
      <PageHeader
        title={instanceSettingsItem.title}
        description={instanceSettingsItem.description}
      />
      {isAdmin ? (
        <>
          <SetupCheckSettingsSection />
          <div id="email" className="scroll-mt-16">
            <EmailSection />
          </div>
          <div id="github" className="scroll-mt-16">
            <GitHubSection />
          </div>
          <BackupsSection />
          <UpdatesSection />
          <RecentAccountEmailsSection />
        </>
      ) : (
        <>
          <EmptyState
            icon={Settings}
            title="Only admins can change instance settings."
          >
            Ask an admin of this instance if the email settings need a change.
            The GitHub App below is shown read only.
          </EmptyState>
          <GitHubSection />
        </>
      )}
      <FeedbackSection />
    </Page>
  );
}
