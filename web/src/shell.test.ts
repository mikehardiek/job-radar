import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

// Vitest runs from the web folder.
const web = (p: string) => resolve(process.cwd(), p);

describe('page shell', () => {
  it('Index_links_an_svg_favicon_that_exists', () => {
    const html = readFileSync(web('index.html'), 'utf8');
    expect(html).toContain('<link rel="icon" type="image/svg+xml" href="/favicon.svg" />');
    const svg = readFileSync(web('public/favicon.svg'), 'utf8');
    expect(svg).toMatch(/^<svg [^>]*xmlns="http:\/\/www\.w3\.org\/2000\/svg"/);
  });

  it('Pages_widen_on_desktop_only', () => {
    const css = readFileSync(web('src/styles/pages.css'), 'utf8');
    const desktop = css.slice(css.indexOf('@media (min-width: 64rem)'));
    expect(desktop).toMatch(/\.page-narrow\s*{\s*max-width: 64rem;/);
    expect(desktop).toMatch(/\.page-wide\s*{\s*max-width: 80rem;/);
    // Phones keep the narrow column.
    expect(css).toMatch(/\.page-narrow\s*{\s*max-width: 40rem;/);
  });

  it('Wide_prep_code_and_tables_scroll_inside_the_document', () => {
    const css = readFileSync(web('src/styles/pages.css'), 'utf8');
    // A long code line or a wide table scrolls on its own instead of widening the page on a phone.
    expect(css).toMatch(/\.prep pre,\s*\.prep table\s*{[^}]*overflow-x: auto;/);
    expect(css).toMatch(/\.prep table\s*{[^}]*display: block;/);
  });
});
