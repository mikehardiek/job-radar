import { useState } from 'react';
import type { FormEvent } from 'react';
import { useNavigate, useSearchParams } from 'react-router';
import { apiFetch, safeNext } from '../apollo';

export default function Login() {
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const [userName, setUserName] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [stillActive, setStillActive] = useState(params.get('signout') === 'failed');
  const [retrying, setRetrying] = useState(false);

  async function post(url: string, body: unknown): Promise<Response | null> {
    setBusy(true);
    setError(null);
    try {
      return await apiFetch(
        url,
        { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
        { redirectOn401: false },
      );
    } catch {
      setError('Could not reach the server. Try again.');
      return null;
    } finally {
      setBusy(false);
    }
  }

  async function retrySignOut() {
    setRetrying(true);
    try {
      const res = await apiFetch('/api/auth/logout', { method: 'POST' }, { redirectOn401: false });
      if (res.ok || res.status === 401) setStillActive(false);
    } catch {
      // Still not confirmed; the alert stays.
    } finally {
      setRetrying(false);
    }
  }

  async function submit(e: FormEvent) {
    e.preventDefault();
    const res = await post('/api/auth/login', { userName, password });
    if (!res) return;
    if (res.ok) {
      navigate(safeNext(params.get('next')), { replace: true });
    } else if (res.status === 401) {
      setError('User name or password was not accepted.');
    } else {
      setError('Sign in failed. Try again.');
    }
  }

  return (
    <main className="login">
      <h1>Job Radar</h1>
      {stillActive && (
        <div role="alert" className="error">
          <p>Your session may still be active.</p>
          <button type="button" disabled={retrying} onClick={() => void retrySignOut()}>
            Try again
          </button>
        </div>
      )}
      <form onSubmit={(e) => void submit(e)}>
        <label>
          User name
          <input value={userName} onChange={(e) => setUserName(e.target.value)} autoComplete="username" required />
        </label>
        <label>
          Password
          <input
            type="password"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            autoComplete="current-password"
            required
          />
        </label>
        {error && (
          <p role="alert" className="error">
            {error}
          </p>
        )}
        <button type="submit" disabled={busy}>
          Sign in
        </button>
      </form>
    </main>
  );
}
