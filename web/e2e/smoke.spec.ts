import { expect, test } from '@playwright/test';
import type { Page } from '@playwright/test';
import { testPassword, testUser } from './paths';

// The whole daily loop against the real built app on a seeded scratch database (see e2e/seed.ps1).
// Jobs, companies and answers are invented.
const interestedJob = { title: 'Platform Engineer, Build Systems', company: 'Northwind Lattice' };
const passedJob = { title: 'Backend Developer, Payments', company: 'Bluefin Orchard' };
// Seeded as Claude's connector would leave it; the web app only shows it.
const tracked = { title: 'Senior Backend Engineer', company: 'Harborview Instruments' };

async function signIn(page: Page) {
  await page.getByLabel('User name').fill(testUser);
  await page.getByLabel('Password').fill(testPassword);
  await page.getByRole('button', { name: 'Sign in' }).click();
}

function row(page: Page, title: string) {
  return page.locator('li.job-row, li.inbox-row').filter({ has: page.getByRole('link', { name: title, exact: true }) });
}

test('the daily loop: sort, shortlist, view a tracked application, and a session that expires', async ({ page, context }) => {
  // Not signed in: the inbox call answers 401 and the app goes to the login, keeping where it was.
  await page.goto('/');
  await expect(page).toHaveURL(/\/login\?next=%2F$/);
  await signIn(page);

  // The inbox lists the seeded jobs, best first.
  await expect(page.getByRole('heading', { name: 'Inbox' })).toBeVisible();
  await expect(row(page, interestedJob.title)).toBeVisible();
  await expect(row(page, passedJob.title)).toBeVisible();

  // Interested, from the job open beside the list (the PC split view): the row leaves the inbox.
  await row(page, interestedJob.title).getByRole('link', { name: interestedJob.title, exact: true }).click();
  const selectedJob = page.getByRole('region', { name: 'Selected job' });
  await expect(selectedJob.getByRole('heading', { name: interestedJob.title })).toBeVisible();
  await selectedJob.getByRole('button', { name: 'Interested' }).click();
  await expect(page.getByRole('status')).toContainText('Marked interested');
  await expect(row(page, interestedJob.title)).toHaveCount(0);

  // Pass, undo (the row comes back), then pass for good.
  await row(page, passedJob.title).getByRole('button', { name: 'Pass', exact: true }).click();
  await expect(page.getByRole('status')).toContainText('Passed');
  await expect(row(page, passedJob.title)).toHaveCount(0);
  await page.getByRole('status').getByRole('button', { name: 'Undo' }).click();
  await expect(row(page, passedJob.title)).toBeVisible();
  await row(page, passedJob.title).getByRole('button', { name: 'Pass', exact: true }).click();
  await expect(row(page, passedJob.title)).toHaveCount(0);

  // The shortlist has the interested job, and nothing there records an application (Claude's connector does that).
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Shortlist' }).click();
  await expect(page.getByRole('heading', { name: 'Shortlist' })).toBeVisible();
  await expect(row(page, passedJob.title)).toHaveCount(0);
  await row(page, interestedJob.title).getByRole('link', { name: interestedJob.title, exact: true }).click();
  const shortlisted = page.getByRole('region', { name: 'Selected job' });
  await expect(shortlisted.getByRole('heading', { name: interestedJob.title })).toBeVisible();
  await expect(shortlisted.getByRole('button', { name: 'Not for me' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'I applied' })).toHaveCount(0);

  // The applications board shows the seeded application under Interviewing.
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Applications' }).click();
  const inMotion = page.locator('section.board-col[data-stage="INTERVIEWING"]');
  await expect(inMotion.getByRole('link', { name: tracked.company })).toBeVisible();

  // Its page shows the posting copy, what was sent and the note, read only.
  await inMotion.getByRole('link', { name: tracked.company }).click();
  await expect(page).toHaveURL(/\/applications\/\d+$/);
  await expect(page.getByRole('heading', { name: tracked.title })).toBeVisible();
  const statusBar = page.getByRole('region', { name: 'Status bar' });
  await expect(statusBar.getByText('Interviewing', { exact: true })).toBeVisible();
  await expect(page.getByRole('tabpanel', { name: 'Posting' })).toContainText('telemetry pipeline');
  await page.getByRole('tab', { name: 'What I sent' }).click();
  const sent = page.getByRole('tabpanel', { name: 'What I sent' });
  await expect(sent.getByRole('link', { name: 'resume.pdf' })).toHaveAttribute('href', /\/api\/applications\/\d+\/files\/\d+$/);
  await expect(sent).toContainText('Why this team?');
  await expect(sent).toContainText('Build tooling is the work I enjoy most.');
  await page.getByRole('tab', { name: 'Notes' }).click();
  await expect(page.getByRole('tabpanel', { name: 'Notes' })).toContainText('Recruiter screen booked.');
  await expect(page.getByRole('button', { name: 'Set status' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Add note' })).toHaveCount(0);
  await expect(page.getByRole('textbox')).toHaveCount(0);

  // Back to the board for the session check.
  await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Applications' }).click();
  await expect(inMotion.getByRole('link', { name: tracked.company })).toBeVisible();

  // The session ends (cookie gone): a reload lands on the login with next kept, and signing in comes back here.
  await context.clearCookies({ name: 'jr.auth' });
  await page.reload();
  await expect(page).toHaveURL(/\/login\?next=%2Fapplications$/);
  await signIn(page);
  await expect(page).toHaveURL(/\/applications$/);
  await expect(inMotion.getByRole('link', { name: tracked.company })).toBeVisible();
});
