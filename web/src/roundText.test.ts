import { describe, expect, it } from 'vitest';
import { formatRoundWhen, roundLine } from './roundText';

describe('formatRoundWhen', () => {
  it('Shows_weekday_date_and_12_hour_time', () => {
    expect(formatRoundWhen('2026-12-15', '14:00')).toBe('Tue 12/15 2:00 PM');
  });
  it('Omits_the_time_when_there_is_none', () => {
    expect(formatRoundWhen('2026-12-15', null)).toBe('Tue 12/15');
  });
  it('Handles_midnight_and_noon', () => {
    expect(formatRoundWhen('2026-12-17', '00:05')).toBe('Thu 12/17 12:05 AM');
    expect(formatRoundWhen('2026-12-17', '12:30')).toBe('Thu 12/17 12:30 PM');
  });
});

describe('roundLine', () => {
  it('Joins_kind_length_and_format', () => {
    expect(roundLine({ kind: 'technical', lengthMinutes: 90, format: 'video', title: null })).toBe('Technical · 90 min video');
    expect(roundLine({ kind: 'recruiter_screen', lengthMinutes: 30, format: null, title: null })).toBe('Recruiter screen · 30 min');
    expect(roundLine({ kind: 'other', lengthMinutes: null, format: 'onsite', title: 'Team lunch' })).toBe('Team lunch · onsite');
  });
});
