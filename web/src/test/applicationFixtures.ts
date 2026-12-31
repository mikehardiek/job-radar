export function summary(over: Record<string, unknown> = {}) {
  return {
    __typename: 'ApplicationSummary',
    id: 9,
    jobId: 5,
    company: 'Contoso Test Labs',
    title: 'Platform Engineer',
    status: 'APPLIED',
    appliedOn: '2026-11-20',
    statusChangedOn: '2026-11-20',
    resumeVariant: 'Backend v2',
    whereItStands: null,
    comp: null,
    nextStep: null,
    deadOn: '2999-01-01',
    manualNeeded: false,
    source: 'ui',
    ...over,
  };
}

export function detail(over: Record<string, unknown> = {}, sum: Record<string, unknown> = {}) {
  return {
    __typename: 'ApplicationDetail',
    summary: summary(sum),
    url: 'https://example.test/jobs/5',
    legacyNotes: null,
    posting: {
      __typename: 'PostingCopyView',
      id: 3,
      title: 'Platform Engineer',
      company: 'Contoso Test Labs',
      location: 'Remote',
      paySummary: null,
      url: 'https://example.test/jobs/5',
      applyUrl: null,
      descriptionHtml: '<p>Frozen posting body.</p>',
      descriptionText: 'Frozen posting body.',
      capturedAt: '2026-11-19T10:00:00Z',
      source: 'job',
    },
    files: [],
    answers: [],
    notes: [],
    repostedOn: null,
    contacts: [],
    rounds: [],
    prepHtml: null,
    ...over,
  };
}

export function answer(id: number, position: number, question: string, text: string) {
  return { __typename: 'ApplicationAnswer', id, position, question, answer: text };
}

export function note(id: number, on: string, text: string) {
  return { __typename: 'ApplicationNote', id, on, text };
}

export function contact(id: number, name: string, over: Record<string, unknown> = {}) {
  return {
    __typename: 'ContactView', id, name, role: null, relationship: 'recruiter', email: null, linkedInUrl: null, note: null, ...over,
  };
}

export function round(id: number, on: string, over: Record<string, unknown> = {}, text: Record<string, unknown> = {}) {
  return {
    __typename: 'RoundDetail',
    summary: {
      __typename: 'RoundSummary', id, applicationId: 9, on, at: '10:00', kind: 'technical', format: 'video', lengthMinutes: 60,
      status: 'scheduled', title: null, outcome: null, with: [], ...over,
    },
    prepNotes: null, questionsAsked: null, wentWell: null, weakSpots: null, read: null, ...text,
  };
}
