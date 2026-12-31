import { ApolloClient, InMemoryCache, HttpLink } from '@apollo/client';

type Unauthorized = (loginPath: string) => void;

let onUnauthorized: Unauthorized = (loginPath) => {
  window.location.assign(loginPath);
};

export function setUnauthorizedHandler(handler: Unauthorized): void {
  onUnauthorized = handler;
}

export function loginPathFor(current: string): string {
  return `/login?next=${encodeURIComponent(current)}`;
}

/**
 * Only a same-origin relative path may be followed after login. Control characters and spaces are refused outright
 * (browsers strip tab and newline, so "/\t/evil" would become "//evil"), then the path is resolved against this origin
 * and only its path, query and fragment are returned.
 */
export function safeNext(next: string | null | undefined): string {
  if (!next || !next.startsWith('/') || next.startsWith('//') || next.includes('\\')) return '/';
  for (let i = 0; i < next.length; i++) {
    if (next.charCodeAt(i) <= 0x20 || next.charCodeAt(i) === 0x7f) return '/';
  }
  let url: URL;
  try {
    url = new URL(next, window.location.origin);
  } catch {
    return '/';
  }
  if (url.origin !== window.location.origin) return '/';
  // Dot segments can normalize to a protocol-relative path ("/.//evil" becomes "//evil"), so the output is checked too,
  // and a path the parser had to rewrite at all is refused (the app only ever sends its own serialized location).
  const out = url.pathname + url.search + url.hash;
  if (out !== next || !out.startsWith('/') || out.startsWith('//') || out.startsWith('/\\')) return '/';
  for (let i = 0; i < out.length; i++) {
    if (out.charCodeAt(i) <= 0x20) return '/';
  }
  return out;
}

export interface ApiFetchOptions {
  /** The login page itself handles 401 as a wrong password or code. */
  redirectOn401?: boolean;
}

/** fetch wrapper used by REST and GraphQL: adds the forged-request header and handles 401. */
export async function apiFetch(
  input: RequestInfo | URL,
  init: RequestInit = {},
  options: ApiFetchOptions = {},
): Promise<Response> {
  const headers = new Headers(init.headers);
  headers.set('X-JobRadar', '1');
  const response = await fetch(input, { ...init, headers, credentials: 'same-origin' });
  if (response.status === 401 && options.redirectOn401 !== false) {
    const { pathname, search } = window.location;
    if (pathname !== '/login') {
      onUnauthorized(loginPathFor(pathname + search));
    }
  }
  return response;
}

export function createClient(): ApolloClient {
  return new ApolloClient({
    cache: new InMemoryCache(),
    link: new HttpLink({
      uri: '/graphql',
      fetch: (input, init) => apiFetch(input, init),
    }),
  });
}
