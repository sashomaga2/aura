import type { ProblemDetails } from '../api/types';

interface ErrorBannerProps {
  problem: ProblemDetails | null;
  onDismiss: () => void;
}

export function ErrorBanner({ problem, onDismiss }: ErrorBannerProps) {
  if (!problem) {
    return null;
  }

  const errorEntries = problem.errors ? Object.entries(problem.errors) : [];

  return (
    <section className="error-banner" role="alert" aria-live="assertive">
      <div className="error-banner-header">
        <div className="error-banner-title-row">
          {problem.status !== undefined && (
            <span className="error-status-badge">HTTP {problem.status}</span>
          )}
          <strong>{problem.title || 'Request failed'}</strong>
        </div>
        <button
          type="button"
          className="btn btn-ghost"
          aria-label="Dismiss error"
          onClick={onDismiss}
        >
          Dismiss
        </button>
      </div>

      {problem.detail && <p className="error-banner-detail">{problem.detail}</p>}

      {errorEntries.length > 0 && (
        <ul className="error-banner-fields">
          {errorEntries.map(([field, messages]) => (
            <li key={field}>
              <code>{field}</code>: {messages.join('; ')}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
