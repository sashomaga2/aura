import type { PolicyState } from '../api/types';

export function formatPolicyStateLabel(state: PolicyState): string {
  switch (state) {
    case 'ApprovedIndexing':
      return 'Indexing\u2026';
    case 'IndexingFailed':
      return 'Indexing failed';
    default:
      return state;
  }
}

export function policyStateSlug(state: PolicyState): string {
  return state
    .replace(/([a-z0-9])([A-Z])/g, '$1-$2')
    .toLowerCase();
}

export function formatTimestamp(iso: string | null | undefined): string {
  if (!iso) {
    return '—';
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return iso;
  }
  return `${date.toLocaleString()} (${iso})`;
}

interface PolicyStateBadgeProps {
  state: PolicyState;
}

export function PolicyStateBadge({ state }: PolicyStateBadgeProps) {
  return (
    <span
      className={`state-badge state-${policyStateSlug(state)}`}
      data-state={state}
    >
      {formatPolicyStateLabel(state)}
    </span>
  );
}
