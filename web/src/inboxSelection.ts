/**
 * Where the Inbox selection goes after a decision on `actedId`: the first job below it that is still listed, else the
 * nearest one above, else none. `order` is every loaded job in list order (hidden ones included); `gone` holds the jobs
 * hidden now or by this action. A job that is not in `order` falls back to the first job still listed.
 */
export function nextSelection(order: number[], gone: ReadonlySet<number>, actedId: number): number | null {
  const at = order.indexOf(actedId);
  if (at < 0) return order.find((id) => !gone.has(id)) ?? null;
  for (let i = at + 1; i < order.length; i++) if (!gone.has(order[i])) return order[i];
  for (let i = at - 1; i >= 0; i--) if (!gone.has(order[i])) return order[i];
  return null;
}
