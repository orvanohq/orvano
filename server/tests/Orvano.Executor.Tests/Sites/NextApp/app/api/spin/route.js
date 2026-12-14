export const dynamic = 'force-dynamic';

// Blocks the event loop for good: the instance stops answering anything, its readiness probe included.
export async function GET() {
  for (;;) {
    // spin
  }
}
