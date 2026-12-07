import type { NextConfig } from "next";

const config: NextConfig = {
  // The workspace's orvano package exports its TypeScript source; an app that installs it from npm drops this.
  transpilePackages: ["orvano"],
};

export default config;
