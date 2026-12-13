import { useState } from 'react';
import { toProblemDetails, type AuraApiClient } from '../api/client';
import type {
  ActorContext,
  CitationDto,
  PolicyQueryResponse,
  ProblemDetails,
} from '../api/types';
import { formatTimestamp } from './PolicyStateBadge';

interface SupportQueryProps {
  client: AuraApiClient;
  actorContext: ActorContext;
  merchants: string[];
  onError: (problem: ProblemDetails) => void;
}

const NO_APPROVED_POLICY_ANSWER = 'No approved policy found';

export function SupportQuery({
  client,
  actorContext,
  merchants,
  onError,
}: SupportQueryProps) {
  const [question, setQuestion] = useState<string>('');
  const [merchantId, setMerchantId] = useState<string>('');
  const [response, setResponse] = useState<PolicyQueryResponse | null>(null);
  const [selectedCitation, setSelectedCitation] = useState<CitationDto | null>(null);
  const [isQuerying, setIsQuerying] = useState<boolean>(false);

  async function handleSubmit(event: React.FormEvent) {
    event.preventDefault();
    setIsQuerying(true);
    try {
      const result = await client.queryPolicies({
        question,
        merchantId: merchantId || null,
      });
      setResponse(result);
      setSelectedCitation(null);
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsQuerying(false);
    }
  }

  const isFailClosed =
    response !== null &&
    (response.citations.length === 0 || response.answer === NO_APPROVED_POLICY_ANSWER);

  return (
    <section className="card support-query" aria-label="Support Query">
      <div className="section-header-row">
        <div>
          <h2 className="section-title">Support Policy Assistant</h2>
          <p className="muted-text">
            Queries active, approved policy chunks only. Acting as{' '}
            <strong>{actorContext.role}</strong> ({actorContext.actor || 'unset'}).
          </p>
        </div>
      </div>

      <form className="query-form" onSubmit={(e) => void handleSubmit(e)}>
        <div className="form-grid">
          <label className="field-stack">
            <span>Merchant Filter</span>
            <select
              aria-label="Merchant Filter"
              value={merchantId}
              onChange={(e) => setMerchantId(e.target.value)}
            >
              <option value="">All merchants</option>
              {merchants.map((merchant) => (
                <option key={merchant} value={merchant}>
                  {merchant}
                </option>
              ))}
            </select>
          </label>
        </div>

        <label className="field-stack">
          <div className="label-row">
            <span>Policy Question</span>
            <span
              className={`char-hint${question.length > 1000 ? ' char-hint-over' : ''}`}
            >
              {question.length} / 1,000 characters
            </span>
          </div>
          <textarea
            aria-label="Policy Question"
            rows={3}
            value={question}
            placeholder="e.g. What is TechZone's return window for unopened electronics?"
            onChange={(e) => setQuestion(e.target.value)}
          />
        </label>

        <div className="form-actions">
          <button type="submit" className="btn btn-primary" disabled={isQuerying}>
            {isQuerying ? 'Searching Active Policies...' : 'Ask Policy Assistant'}
          </button>
        </div>
      </form>

      {response && (
        <div className="query-result">
          <div className={`answer-box${isFailClosed ? ' answer-fail-closed' : ''}`}>
            <div className="answer-header">
              <strong>{isFailClosed ? 'Fail-Closed Response' : 'Grounded Answer'}</strong>
              <span className="muted-text">
                Snapshot at: {formatTimestamp(response.retrievalSnapshotAt)}
              </span>
            </div>
            <p className="answer-text">{response.answer}</p>
          </div>

          <h4>Citations ({response.citations.length})</h4>
          {response.citations.length === 0 ? (
            <p className="muted-text">No active policy citations matched this query.</p>
          ) : (
            <div className="citations-grid">
              {response.citations.map((citation) => {
                const isSelected =
                  selectedCitation?.ref === citation.ref &&
                  selectedCitation?.versionId === citation.versionId;
                return (
                  <button
                    key={`${citation.ref}-${citation.versionId}`}
                    type="button"
                    className={`citation-card${isSelected ? ' selected' : ''}`}
                    aria-pressed={isSelected}
                    onClick={() => setSelectedCitation(isSelected ? null : citation)}
                  >
                    <div className="citation-card-top">
                      <span className="citation-ref">[{citation.ref}]</span>
                      <strong>{citation.merchantId}</strong>
                      <span className="pill-subtle">
                        {citation.policyType} · v{citation.versionNumber}
                      </span>
                    </div>
                    <div className="citation-meta">
                      <span>doc: {citation.documentId}</span>
                      <span>
                        Approved by {citation.approvedBy} at {formatTimestamp(citation.approvedAt)}
                      </span>
                    </div>
                    <blockquote className="citation-excerpt">{citation.excerpt}</blockquote>
                  </button>
                );
              })}
            </div>
          )}

          {selectedCitation && (
            <div className="citation-inspector" role="region" aria-label="Citation Detail">
              <h5>
                Selected Citation [{selectedCitation.ref}] — {selectedCitation.merchantId}{' '}
                {selectedCitation.policyType} v{selectedCitation.versionNumber}
              </h5>
              <dl className="citation-dl">
                <dt>Document ID</dt>
                <dd>{selectedCitation.documentId}</dd>
                <dt>Version ID</dt>
                <dd>{selectedCitation.versionId}</dd>
                <dt>Approved By</dt>
                <dd>{selectedCitation.approvedBy}</dd>
                <dt>Approved At</dt>
                <dd>{formatTimestamp(selectedCitation.approvedAt)}</dd>
                <dt>Verbatim Excerpt</dt>
                <dd>{selectedCitation.excerpt}</dd>
              </dl>
            </div>
          )}
        </div>
      )}
    </section>
  );
}
