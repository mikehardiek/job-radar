import { useState } from 'react';
export interface FilterState {
  newOnly: boolean;
  hasPay: boolean;
  stackHit: boolean;
  employerType: string | null;
  flags: string[];
}

export const noFilters: FilterState = { newOnly: false, hasPay: false, stackHit: false, employerType: null, flags: [] };

export const employerTypes = ['direct', 'agency_named_client', 'agency_unnamed_client', 'reposting_account'];

interface Props {
  value: FilterState;
  onChange: (next: FilterState) => void;
  /** Flags seen on the rows loaded so far. */
  flagOptions: string[];
}

function Chip({ label, on, onToggle }: { label: string; on: boolean; onToggle: () => void }) {
  return (
    <button type="button" className={on ? 'chip chip-on' : 'chip'} aria-pressed={on} onClick={onToggle}>
      {label}
    </button>
  );
}

/**
 * One row on the phone: the three daily filters as chips, then "More filters" for employer type and flag, which
 * open below as two dropdowns. The button counts the filters it hides, so a hidden one is never forgotten.
 */
export default function Filters({ value, onChange, flagOptions }: Props) {
  const [open, setOpen] = useState(false);
  const flags = [...new Set([...flagOptions, ...value.flags])].sort();
  const hidden = (value.employerType ? 1 : 0) + value.flags.length;
  return (
    <div className="filters-wrap">
      <div className="filters" role="group" aria-label="Filters">
        <Chip label="New only" on={value.newOnly} onToggle={() => onChange({ ...value, newOnly: !value.newOnly })} />
        <Chip label="Has pay" on={value.hasPay} onToggle={() => onChange({ ...value, hasPay: !value.hasPay })} />
        <Chip label="Stack hit" on={value.stackHit} onToggle={() => onChange({ ...value, stackHit: !value.stackHit })} />
        <button
          type="button"
          className={hidden > 0 ? 'chip chip-on' : 'chip'}
          aria-expanded={open}
          aria-controls="more-filters"
          onClick={() => setOpen(!open)}
        >
          {hidden > 0 ? `More filters (${hidden})` : 'More filters'}
        </button>
      </div>
      {open && (
        <div id="more-filters" className="filters-more">
          <label>
            Employer
            <select
              value={value.employerType ?? ''}
              onChange={(e) => onChange({ ...value, employerType: e.target.value || null })}
            >
              <option value="">Any</option>
              {employerTypes.map((t) => (
                <option key={t} value={t}>
                  {t.replaceAll('_', ' ')}
                </option>
              ))}
            </select>
          </label>
          <label>
            Flag
            <select
              value={value.flags[0] ?? ''}
              onChange={(e) => onChange({ ...value, flags: e.target.value ? [e.target.value] : [] })}
            >
              <option value="">Any</option>
              {flags.map((f) => (
                <option key={f} value={f}>
                  {f}
                </option>
              ))}
            </select>
          </label>
        </div>
      )}
    </div>
  );
}
