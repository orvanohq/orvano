// The last build step (spec 0055, AC-3): load the handler as the shim will, and fail the build when it is missing.
import { loadHandler } from './entry.mjs';

try {
  await loadHandler('/workspace');
  console.log('orvano: the handler loads');
} catch (error) {
  console.log(`orvano: ${error instanceof Error ? error.message : String(error)}`);
  process.exit(1);
}
