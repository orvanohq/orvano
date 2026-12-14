import type { NextConfig } from "next";

// An image of up to 5 MiB goes through a Server Action, so the action body may be a little larger.
const config: NextConfig = {
  experimental: { serverActions: { bodySizeLimit: "6mb" } },
};

export default config;
