import type { ApplicationStatus } from './gql/graphql';

export const statusLabels: Record<ApplicationStatus, string> = {
  LEAD: 'Recruiter lead',
  APPLIED: 'Applied',
  INTERVIEWING: 'Interviewing',
  OFFER: 'Offer',
  REJECTED: 'Rejected',
  NO_RESPONSE: 'No response',
  JOB_FILLED: 'Job filled',
  WITHDRAWN: 'Withdrawn',
  NOT_SUBMITTED: 'Not submitted',
};

export function sectionOf(status: ApplicationStatus): 'In motion' | 'Pending' | 'Concluded' {
  if (status === 'LEAD' || status === 'INTERVIEWING' || status === 'OFFER') return 'In motion';
  if (status === 'APPLIED') return 'Pending';
  return 'Concluded';
}

/** Only http and https links are followed; anything else is not offered. */
export function safeHref(url: string | null | undefined): string | null {
  return url && /^https?:\/\//i.test(url) ? url : null;
}
