import { Suspense } from 'react';

export const dynamic = 'force-dynamic';

async function Late() {
  await new Promise((resolve) => setTimeout(resolve, 1500));
  return <p id="late">late part</p>;
}

// A streamed page: the shell goes out first, the late part about 1.5 seconds later.
export default function Stream() {
  return (
    <main>
      <p id="early">early part</p>
      <Suspense fallback={<p>loading</p>}>
        <Late />
      </Suspense>
    </main>
  );
}
