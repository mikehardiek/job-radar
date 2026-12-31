import { render } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import Inbox from '../pages/Inbox';
import type { Call } from './fetchMock';
import { operationOf } from './fetchMock';
import { job } from './jobFixtures';

export function item(over: Record<string, unknown> = {}) {
  return {
    __typename: 'InboxItem',
    jobId: 1,
    score: 82,
    title: 'Platform Engineer',
    company: 'Northwind Test Co',
    location: 'Springfield, IL',
    pay: '$120k to $150k',
    ageDays: 3,
    stackHits: ['Python', 'Kubernetes'],
    flags: ['agency'],
    isNew: true,
    closed: false,
    ...over,
  };
}

export function inboxData(nodes: unknown[], hasNextPage = false, endCursor: string | null = hasNextPage ? 'c1' : null) {
  return {
    data: {
      inbox: {
        __typename: 'InboxConnection',
        pageInfo: { __typename: 'PageInfo', hasNextPage, endCursor },
        nodes,
      },
    },
  };
}

export function renderInbox(initialEntries: string[] = ['/']) {
  return render(
    <ApolloProvider client={createClient()}>
      <MemoryRouter initialEntries={initialEntries}>
        <Inbox />
      </MemoryRouter>
    </ApolloProvider>,
  );
}

/** Answers the pane's JobDetail query for any id: a NEW job titled like its inbox row, or `byId` overrides. */
export function jobDetailFor(rows: { jobId: number; title: string; company: string }[], byId: Record<number, unknown> = {}) {
  return (c: Call) => {
    if (operationOf(c) !== 'JobDetail') return undefined;
    const id = (c.body as { variables: { id: number } }).variables.id;
    if (id in byId) return { status: 200, json: { data: { job: byId[id] } } };
    const row = rows.find((r) => r.jobId === id);
    if (!row) return { status: 200, json: { data: { job: null } } };
    return { status: 200, json: { data: { job: job('NEW', null, null, { jobId: id, title: row.title, company: row.company }) } } };
  };
}
