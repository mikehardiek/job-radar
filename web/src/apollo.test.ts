import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { gql } from '@apollo/client';
import { apiFetch, createClient, safeNext, setUnauthorizedHandler } from './apollo';
import { mockFetch } from './test/fetchMock';

const probe = gql`
  query Probe {
    lastRun {
      latest {
        id
      }
    }
  }
`;

describe('apollo and fetch plumbing', () => {
  beforeEach(() => {
    window.history.pushState({}, '', '/');
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('Every_request_sends_preflight_header', async () => {
    const { calls } = mockFetch(() => ({
      status: 200,
      json: { data: { lastRun: { __typename: 'LastRuns', latest: null } } },
    }));
    await apiFetch('/api/auth/logout', { method: 'POST' });
    await createClient().query({ query: probe, fetchPolicy: 'network-only' });
    expect(calls).toHaveLength(2);
    for (const c of calls) expect(c.headers.get('X-JobRadar')).toBe('1');
    expect(calls[1].method).toBe('POST');
    expect(calls[1].url).toBe('/graphql');
  });

  it('Unauthorized_response_redirects_to_login_with_next', async () => {
    window.history.pushState({}, '', '/applications/7?tab=notes');
    const handler = vi.fn();
    setUnauthorizedHandler(handler);
    mockFetch(() => ({ status: 401, json: { error: 'unauthorized' } }));
    await apiFetch('/api/auth/me');
    expect(handler).toHaveBeenCalledWith('/login?next=%2Fapplications%2F7%3Ftab%3Dnotes');
  });

  it('Unauthorized_graphql_http_status_redirects_too', async () => {
    window.history.pushState({}, '', '/shortlist');
    const handler = vi.fn();
    setUnauthorizedHandler(handler);
    mockFetch(() => ({ status: 401, json: {} }));
    await createClient()
      .query({ query: probe, fetchPolicy: 'network-only' })
      .catch(() => undefined);
    expect(handler).toHaveBeenCalledWith('/login?next=%2Fshortlist');
  });

  it('Login_page_401_does_not_redirect', async () => {
    window.history.pushState({}, '', '/login');
    const handler = vi.fn();
    setUnauthorizedHandler(handler);
    mockFetch(() => ({ status: 401, json: {} }));
    await apiFetch('/api/auth/login', { method: 'POST' });
    expect(handler).not.toHaveBeenCalled();
  });

  it.each([
    ['/jobs/5?x=1', '/jobs/5?x=1'],
    ['//evil.example', '/'],
    ['https://evil.example/x', '/'],
    ['/\\evil.example', '/'],
    ['', '/'],
    [null, '/'],
    ['/\t/evil.example', '/'],
    ['/\n/evil.example', '/'],
    ['/\r/evil.example', '/'],
    ['/x\u0000y', '/'],
    [' /jobs/5', '/'],
    ['\t//evil.example', '/'],
    ['javascript:alert(1)', '/'],
    ['%2F%2Fevil.example', '/'],
    ['/%2F/evil.example', '/%2F/evil.example'],
    ['/applications/7#notes', '/applications/7#notes'],
    ['/.//evil.example', '/'],
    ['/..//evil.example', '/'],
    ['/./\\evil', '/'],
    ['/%2e/%2fevil', '/'],
    ['/%2e%2e//evil.example', '/'],
    ['/jobs/../applications', '/'],
  ])('safeNext(%j) is %s', (input, expected) => {
    expect(safeNext(input)).toBe(expected);
  });

  it.each([
    ['%2F%09%2Fevil.example'],
    ['%2F%0A%2Fevil.example'],
    ['%2F%2Fevil.example'],
    ['%2F%5Cevil.example'],
    ['https%3A%2F%2Fevil.example'],
  ])('safeNext of the decoded query value %s is /', (encoded) => {
    const next = new URLSearchParams(`next=${encoded}`).get('next');
    expect(safeNext(next)).toBe('/');
  });
});
