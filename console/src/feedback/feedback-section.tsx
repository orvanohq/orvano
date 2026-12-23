import { SettingsSection } from "@/project-settings/settings-section";

import { feedbackUrl } from "./feedback";

/** Instance settings, Feedback (spec 0102, AC-2): the link every role sees. */
export function FeedbackSection() {
  return (
    <SettingsSection
      id="feedback-title"
      title="Feedback"
      description="Tell the people who build Orvano what broke or what you miss. The page is public, and nothing about this server is sent."
    >
      <p className="text-body text-ink">
        <a
          href={feedbackUrl}
          target="_blank"
          rel="noreferrer"
          className="text-brand-ink underline underline-offset-2"
        >
          Report a problem on GitHub
          <span className="sr-only"> (opens in a new tab)</span>
        </a>
      </p>
    </SettingsSection>
  );
}
