import { vi } from 'vitest';

let wide = false;
const listeners = new Set<(e: { matches: boolean }) => void>();

/** Installs a window.matchMedia whose answer the test controls (true = the PC split layout). */
export function stubWide(on: boolean) {
  wide = on;
  listeners.clear();
  vi.stubGlobal('matchMedia', (query: string) => ({
    get matches() {
      return wide;
    },
    media: query,
    onchange: null,
    addEventListener: (_: string, fn: (e: { matches: boolean }) => void) => listeners.add(fn),
    removeEventListener: (_: string, fn: (e: { matches: boolean }) => void) => listeners.delete(fn),
    addListener: () => undefined,
    removeListener: () => undefined,
    dispatchEvent: () => false,
  }));
}

/** Changes the window width across 64rem: listeners get a change event. */
export function setWide(on: boolean) {
  wide = on;
  for (const fn of [...listeners]) fn({ matches: on });
}
