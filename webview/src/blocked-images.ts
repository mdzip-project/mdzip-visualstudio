// Images from the web that a page's Content-Security-Policy blocked (it
// allows them only when Visual Studio loads the page's -web-images copy).
// Counted from what the browser actually refused, each address once, and
// posted as { type: 'blockedImages', count } so Visual Studio can show its
// bar. Plain http images aren't counted: they never load, even with web
// images on. Used by the editor (main.ts) and the compare tab (compare.ts).
export function watchBlockedImages(post: (message: Record<string, unknown>) => void): { reset(): void } {
  const blocked = new Set<string>();
  let timer: number | undefined;
  let reported = 0;
  const report = (): void => {
    window.clearTimeout(timer);
    timer = window.setTimeout(() => {
      if (blocked.size === reported) return;
      reported = blocked.size;
      post({ type: 'blockedImages', count: reported });
    }, 250);
  };
  document.addEventListener('securitypolicyviolation', (event) => {
    if (event.effectiveDirective !== 'img-src' || !/^https:\/\//i.test(event.blockedURI)) return;
    blocked.add(event.blockedURI);
    report();
  });
  // Something new is shown: count again.
  return { reset(): void { blocked.clear(); report(); } };
}
