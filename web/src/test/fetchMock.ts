import { vi } from 'vitest';

export interface Call {
  url: string;
  method: string;
  headers: Headers;
  body: unknown;
  /** The unparsed request body (FormData for uploads). */
  rawBody?: BodyInit | null;
}

type Result = Response | { status: number; json?: unknown } | undefined;
type Handler = (call: Call) => Result;

export function jsonResponse(status: number, json: unknown): Response {
  return new Response(JSON.stringify(json), { status, headers: { 'Content-Type': 'application/json' } });
}

/** Installs a fake fetch; the handler sees every call and returns a Response or {status, json}. */
export function mockFetch(handler: Handler) {
  const calls: Call[] = [];
  const fn = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
    const headers = new Headers(init?.headers);
    let body: unknown = undefined;
    if (typeof init?.body === 'string') {
      try {
        body = JSON.parse(init.body);
      } catch {
        body = init.body;
      }
    }
    const call: Call = { url, method: init?.method ?? 'GET', headers, body, rawBody: init?.body };
    calls.push(call);
    const result = handler(call);
    if (!result) throw new Error(`Unexpected request ${call.method} ${url}`);
    if (result instanceof Response) return result;
    return jsonResponse(result.status, result.json ?? {});
  });
  vi.stubGlobal('fetch', fn);
  return { calls, fn };
}

export function operationOf(call: Call): string | undefined {
  return (call.body as { operationName?: string } | undefined)?.operationName;
}
