import { spawn, spawnSync } from 'node:child_process';
import type { ChildProcess } from 'node:child_process';
import { mkdirSync, openSync, readFileSync, closeSync } from 'node:fs';
import path from 'node:path';
import { baseURL, e2eDir, outDir, statePath, testPassword, testUser } from './paths';

interface State {
  database: string;
  connection: string;
  apiExe: string;
  keysPath: string;
}

/** The environment for child processes, without the user's own Job Radar or ASP.NET Core settings. */
function cleanEnv(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = {};
  for (const [key, value] of Object.entries(process.env)) {
    const k = key.toUpperCase();
    if (k.startsWith('JOBRADAR_') || k.startsWith('ASPNETCORE_') || k.startsWith('DOTNET_ENVIRONMENT') || k.startsWith('CONNECTIONSTRINGS')) continue;
    env[key] = value;
  }
  return env;
}

function seed(args: string[]) {
  const result = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-File', path.join(e2eDir, 'seed.ps1'), ...args], {
    stdio: 'inherit',
    env: { ...cleanEnv(), E2E_TEST_PASSWORD: testPassword },
  });
  if (result.status !== 0) throw new Error(`e2e/seed.ps1 ${args.join(' ')} failed (exit ${result.status ?? result.error?.message}).`);
}

async function waitForApi(api: ChildProcess, logPath: string) {
  const deadline = Date.now() + 60_000;
  while (Date.now() < deadline) {
    if (api.exitCode !== null) {
      throw new Error(`The API exited with code ${api.exitCode}. Log:\n${readFileSync(logPath, 'utf8')}`);
    }
    try {
      const res = await fetch(`${baseURL}/login`);
      if (res.ok) return;
    } catch {
      // Not listening yet.
    }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error(`The API did not answer on ${baseURL} within 60 s. Log:\n${readFileSync(logPath, 'utf8')}`);
}

/**
 * Builds and seeds (e2e/seed.ps1), then starts the API on the scratch database. Returns the teardown: stop the API,
 * drop the database.
 */
export default async function globalSetup() {
  seed(['-UserName', testUser]);
  const state = JSON.parse(readFileSync(statePath, 'utf8')) as State;
  const drop = () => seed(['-Drop', '-Database', state.database]);

  let api: ChildProcess | undefined;
  try {
    mkdirSync(outDir, { recursive: true });
    const logPath = path.join(outDir, 'api.log');
    const log = openSync(logPath, 'w');
    // Testing skips user secrets and JOBRADAR_ variables, so only these arguments and appsettings.json apply:
    // nothing here can reach the real database or the real cookie keys.
    api = spawn(
      state.apiExe,
      [
        `--ConnectionStrings:JobRadar=${state.connection}`,
        `--Web:Url=${baseURL}`,
        '--Web:InsecureCookiesForLocalDev=true',
        `--Web:KeysPath=${state.keysPath}`,
        `--Web:LogsPath=${path.join(outDir, 'logs')}`,
        '--Web:WorkerPath=',
        '--AllowedHosts=127.0.0.1;localhost',
      ],
      { env: { ...cleanEnv(), ASPNETCORE_ENVIRONMENT: 'Testing' }, stdio: ['ignore', log, log], windowsHide: true },
    );
    closeSync(log);
    await waitForApi(api, logPath);
  } catch (e) {
    api?.kill();
    drop();
    throw e;
  }

  return async () => {
    if (api && api.exitCode === null) {
      const exited = new Promise((r) => api!.once('exit', r));
      api.kill();
      await exited;
    }
    drop();
  };
}
