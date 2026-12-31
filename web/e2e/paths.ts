import { fileURLToPath } from 'node:url';
import path from 'node:path';

/** Where the smoke test keeps its build output, logs and the scratch database's state (all git-ignored). */
export const e2eDir = path.dirname(fileURLToPath(import.meta.url));
export const secretsDir = path.join(e2eDir, '.secrets');
export const outDir = path.join(e2eDir, '.out');
export const statePath = path.join(secretsDir, 'state.json');

export const port = 5081;
export const baseURL = `http://127.0.0.1:${port}`;

// A throwaway login on a throwaway database; never a real password.
export const testUser = 'e2e-user';
export const testPassword = 'scratch-passphrase-for-the-smoke-test';
