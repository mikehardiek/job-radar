export const hostile = '<script>window.hacked=1</script>';

/** A JobDetail query result; `item` overrides fields of the job's row (jobId, title, company, pay...). */
export function job(
  state = 'NEW',
  applicationId: number | null = null,
  takenDownAt: string | null = null,
  item: Record<string, unknown> = {},
) {
  return {
    __typename: 'JobDetail',
    state,
    applicationId,
    item: {
      __typename: 'InboxItem',
      jobId: 7,
      score: 70,
      title: `Backend Engineer ${hostile}`,
      company: 'Fabrikam Test Inc',
      location: 'Remote',
      pay: null,
      ageDays: 0,
      stackHits: ['Python', 'PostgreSQL'],
      flags: ['agency'],
      isNew: false,
      closed: false,
      takenDownAt,
      ...item,
    },
    descriptionHtml: '<p>Build <mark>Python</mark> services.</p>',
    reasons: [
      { __typename: 'ScoreReason', text: 'stack hits 2 (+24)', points: 24 },
      { __typename: 'ScoreReason', text: 'IaC mentioned (-6)', points: -6 },
      { __typename: 'ScoreReason', text: 'salary published', points: null },
    ],
    facts: [{ __typename: 'FactLine', label: 'Employer', value: '<b>direct</b>' }],
    url: 'https://example.test/jobs/7',
    applyUrl: 'javascript:alert(1)',
  };
}

