// The SSR fixture (spec 0082, AC-13): standalone output, no image optimization, no telemetry.
const config = {
  output: 'standalone',
  images: { unoptimized: true },
  poweredByHeader: false,
};

export default config;
