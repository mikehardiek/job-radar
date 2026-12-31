import { describe, expect, it } from 'vitest';

// The web app is view only: Claude's connector makes every tracker change. Only the triage actions (and sign-in and
// sign-out) may write.
const sources = Object.entries(
  import.meta.glob<string>('./**/*.{ts,tsx}', { query: '?raw', import: 'default', eager: true }),
).filter(([path]) => !path.startsWith('./gql/') && !path.includes('.test.'));

describe('Web writes', () => {
  it('The_only_mutations_are_the_triage_actions', () => {
    expect(sources.length).toBeGreaterThan(10);
    const names = sources.flatMap(([, text]) => [...text.matchAll(/mutation\s+(\w+)/g)].map((m) => m[1])).sort();
    expect(names).toEqual(['MarkInterested', 'NotForMe', 'PassJob', 'UndoAction']);
  });

  it('No_fetch_deletes_and_posts_only_for_sign_in_and_sign_out', () => {
    expect(sources.filter(([, text]) => /method:\s*'(DELETE)'/.test(text)).map(([path]) => path)).toEqual([]);
    const posting = sources.filter(([, text]) => text.includes("'POST'")).map(([path]) => path).sort();
    expect(posting).toEqual(['./components/Header.tsx', './pages/Login.tsx']);
  });
});
