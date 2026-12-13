"use client";

import { Settings } from "lucide-react";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/empty-state";
import { PageHeader } from "@/components/page-header";
import { instanceSettingsItem } from "@/shell/nav";

import { EmailSection } from "./email-section";
import { GitHubSection } from "./github/github-section";
import { RecentAccountEmailsSection } from "./recent-account-emails-section";

/**
 * `/console/settings/` (spec 0017, AC-19): the instance's own settings. Admins get Email, then GitHub (spec 0066,
 * AC-16), then Recent account emails (spec 0024); domains, backups and updates come in later features. Someone who is
 * not an admin gets a message and no email call, and sees the GitHub section read only.
 */
export function InstanceSettingsPage() {
  const isAdmin = hasRole(useRole(), "admin");
  return (
    <div className="mx-auto flex w-full max-w-7xl flex-col gap-6">
      <PageHeader
        title={instanceSettingsItem.title}
        description={instanceSettingsItem.description}
      />
      {isAdmin ? (
        <>
          <EmailSection />
          <GitHubSection />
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
    </div>
  );
}
