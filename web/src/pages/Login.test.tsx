import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import Login from './Login';
import { mockFetch } from '../test/fetchMock';

function renderLogin(path: string) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/login" element={<Login />} />
        <Route path="/jobs/:id" element={<p>Job page</p>} />
        <Route path="/" element={<p>Inbox page</p>} />
      </Routes>
    </MemoryRouter>,
  );
}

async function signIn(user: ReturnType<typeof userEvent.setup>) {
  await user.type(screen.getByLabelText('User name'), 'sample-user');
  await user.type(screen.getByLabelText('Password'), 'pw-1');
  await user.click(screen.getByRole('button', { name: 'Sign in' }));
}

describe('Login', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Login_with_name_and_password_navigates_to_next', async () => {
    const { calls } = mockFetch((c) => (c.url === '/api/auth/login' ? { status: 200, json: { ok: true } } : undefined));
    const user = userEvent.setup();
    renderLogin('/login?next=%2Fjobs%2F5%3Fx%3D1');

    await signIn(user);

    expect(await screen.findByText('Job page')).toBeInTheDocument();
    expect(calls.map((c) => c.url)).toEqual(['/api/auth/login']);
    expect(calls[0].body).toEqual({ userName: 'sample-user', password: 'pw-1' });
    expect(calls[0].method).toBe('POST');
    expect(calls[0].headers.get('X-JobRadar')).toBe('1');
  });

  it('Login_has_no_code_field', () => {
    renderLogin('/login');
    expect(screen.queryByLabelText('Authenticator code')).toBeNull();
  });

  it('Open_redirect_target_falls_back_to_inbox', async () => {
    mockFetch(() => ({ status: 200, json: { ok: true } }));
    const user = userEvent.setup();
    renderLogin('/login?next=%2F%2Fevil.example');
    await signIn(user);
    expect(await screen.findByText('Inbox page')).toBeInTheDocument();
  });

  it('Wrong_password_shows_error_and_stays_on_the_form', async () => {
    mockFetch(() => ({ status: 401, json: { error: 'invalid' } }));
    const user = userEvent.setup();
    renderLogin('/login');
    await signIn(user);
    expect(await screen.findByRole('alert')).toHaveTextContent('User name or password was not accepted.');
    expect(screen.getByLabelText('Password')).toBeInTheDocument();
    expect(screen.queryByText('Inbox page')).not.toBeInTheDocument();
  });

  it('Login_signout_failed_shows_alert_and_retry_clears_it', async () => {
    let status = 500;
    const { calls } = mockFetch((c) => (c.url === '/api/auth/logout' ? { status, json: {} } : undefined));
    const user = userEvent.setup();
    renderLogin('/login?signout=failed');
    expect(screen.getByRole('alert')).toHaveTextContent('Your session may still be active.');
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Your session may still be active.');
    status = 200;
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => expect(screen.queryByText('Your session may still be active.')).toBeNull());
    expect(calls.filter((c) => c.url === '/api/auth/logout')).toHaveLength(2);
    expect(calls[0].method).toBe('POST');
    expect(calls[0].headers.get('X-JobRadar')).toBe('1');
  });

  it('Login_signout_retry_with_401_also_clears_alert', async () => {
    mockFetch((c) => (c.url === '/api/auth/logout' ? { status: 401, json: {} } : undefined));
    const user = userEvent.setup();
    renderLogin('/login?signout=failed');
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => expect(screen.queryByText('Your session may still be active.')).toBeNull());
  });

  it('Login_without_signout_param_has_no_session_alert', () => {
    renderLogin('/login');
    expect(screen.queryByText('Your session may still be active.')).toBeNull();
  });
});
