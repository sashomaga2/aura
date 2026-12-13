import { useEffect, useMemo, useRef, useState } from 'react';
import { toProblemDetails, type AuraApiClient } from '../api/client';
import type {
  ActorContext,
  PolicyDto,
  PolicyQueryResponse,
  ProblemDetails,
  VersionDto,
} from '../api/types';
import { formatTimestamp, PolicyStateBadge } from './PolicyStateBadge';

interface LeakCheckDemoProps {
  client: AuraApiClient;
  actorContext: ActorContext;
  policies: PolicyDto[];
  onPolicyUpdated?: () => void | Promise<void>;
  onError: (problem: ProblemDetails) => void;
}

function getCandidateVersion(policy: PolicyDto | null): VersionDto | null {
  if (!policy) {
    return null;
  }
  const ordered = [...policy.versions].sort((a, b) => b.versionNumber - a.versionNumber);
  return (
    ordered.find(
      (v) =>
        v.state === 'Draft' ||
        v.state === 'InReview' ||
        v.state === 'ApprovedIndexing' ||
        v.state === 'IndexingFailed'
    ) ?? null
  );
}

function suggestQuestionFromDraft(policy: PolicyDto | null, candidate: VersionDto | null): string {
  if (!policy || !candidate) {
    return 'What is the promotional VIP return window?';
  }
  const text = candidate.content;
  if (text.includes('PROMO-60VIP') || text.includes('60-day VIP')) {
    return 'What is the PROMO-60VIP 60-day VIP promotional return window?';
  }
  if (text.includes('90-day seasonal trial')) {
    return 'Does HomeStyle offer a 90-day seasonal trial return program?';
  }
  if (text.includes('45-day loyalty member exchange')) {
    return 'What is the 45-day loyalty member exchange policy on seasonal footwear?';
  }
  const firstMeaningfulLine =
    text
      .split(/\r?\n/)
      .map((line) => line.replace(/^#+\s*/, '').trim())
      .find((line) => line.length > 0) ?? '';
  return firstMeaningfulLine
    ? `What does ${policy.merchantId} ${policy.policyType} policy state about: ${firstMeaningfulLine}?`
    : `What are the pending ${policy.policyType.toLowerCase()} policy terms for ${policy.merchantId}?`;
}

export function LeakCheckDemo({
  client,
  actorContext,
  policies,
  onPolicyUpdated,
  onError,
}: LeakCheckDemoProps) {
  const sortedPolicies = useMemo(() => {
    return [...policies].sort((a, b) => {
      const aHasPending = getCandidateVersion(a) ? 0 : 1;
      const bHasPending = getCandidateVersion(b) ? 0 : 1;
      if (aHasPending !== bHasPending) {
        return aHasPending - bHasPending;
      }
      return `${a.merchantId}:${a.policyType}`.localeCompare(`${b.merchantId}:${b.policyType}`);
    });
  }, [policies]);

  const defaultPolicy = sortedPolicies[0] ?? null;
  const [selectedPolicyId, setSelectedPolicyId] = useState<string>(defaultPolicy?.id ?? '');
  const [demoPolicy, setDemoPolicy] = useState<PolicyDto | null>(defaultPolicy);
  const [activatedVersionId, setActivatedVersionId] = useState<string | null>(null);
  const [question, setQuestion] = useState<string>(() =>
    suggestQuestionFromDraft(defaultPolicy, getCandidateVersion(defaultPolicy))
  );
  const [approverActor, setApproverActor] = useState<string>(
    actorContext.role === 'ComplianceOfficer' && actorContext.actor.trim()
      ? actorContext.actor
      : 'officer.ivanova'
  );
  const [newDraftContent, setNewDraftContent] = useState<string>(
    '# Draft Leak-Check Clause\n\nExclusive code LEAK-CHECK-999 grants a 75-day return window.'
  );
  const [beforeResult, setBeforeResult] = useState<PolicyQueryResponse | null>(null);
  const [afterResult, setAfterResult] = useState<PolicyQueryResponse | null>(null);
  const [isBusy, setIsBusy] = useState<boolean>(false);

  const onErrorRef = useRef(onError);
  onErrorRef.current = onError;
  const onPolicyUpdatedRef = useRef(onPolicyUpdated);
  onPolicyUpdatedRef.current = onPolicyUpdated;
  const isPollingRef = useRef(false);

  useEffect(() => {
    if (actorContext.role === 'ComplianceOfficer' && actorContext.actor.trim()) {
      setApproverActor(actorContext.actor);
    }
  }, [actorContext.role, actorContext.actor]);

  useEffect(() => {
    if (!selectedPolicyId && sortedPolicies.length > 0) {
      const first = sortedPolicies[0];
      setSelectedPolicyId(first.id);
      setDemoPolicy(first);
      setQuestion(suggestQuestionFromDraft(first, getCandidateVersion(first)));
      return;
    }
    const matching = sortedPolicies.find((p) => p.id === selectedPolicyId);
    if (matching && !demoPolicy) {
      setDemoPolicy(matching);
      setQuestion(suggestQuestionFromDraft(matching, getCandidateVersion(matching)));
    }
  }, [sortedPolicies, selectedPolicyId, demoPolicy]);

  const candidateVersion = useMemo(() => {
    const pending = getCandidateVersion(demoPolicy);
    if (pending) {
      return pending;
    }
    if (demoPolicy && activatedVersionId) {
      return demoPolicy.versions.find((v) => v.id === activatedVersionId) ?? null;
    }
    return null;
  }, [demoPolicy, activatedVersionId]);

  const isIndexing = candidateVersion?.state === 'ApprovedIndexing';

  useEffect(() => {
    if (!isIndexing || !demoPolicy) {
      return;
    }
    let cancelled = false;
    const policyId = demoPolicy.id;

    const intervalId = window.setInterval(() => {
      if (cancelled || isPollingRef.current) {
        return;
      }
      isPollingRef.current = true;
      void (async () => {
        try {
          const refreshed = await client.getPolicy(policyId);
          if (cancelled) {
            return;
          }
          setDemoPolicy(refreshed);
          const tracked = refreshed.versions.find((v) => v.id === candidateVersion?.id);
          if (tracked && tracked.state !== 'ApprovedIndexing') {
            await onPolicyUpdatedRef.current?.();
          }
        } catch (err) {
          if (!cancelled) {
            onErrorRef.current(toProblemDetails(err));
          }
        } finally {
          isPollingRef.current = false;
        }
      })();
    }, 1000);

    return () => {
      cancelled = true;
      window.clearInterval(intervalId);
    };
  }, [isIndexing, demoPolicy?.id, candidateVersion?.id, client]);

  function handleSelectPolicy(nextId: string) {
    setSelectedPolicyId(nextId);
    const chosen = sortedPolicies.find((p) => p.id === nextId) ?? null;
    setDemoPolicy(chosen);
    setActivatedVersionId(null);
    setBeforeResult(null);
    setAfterResult(null);
    setQuestion(suggestQuestionFromDraft(chosen, getCandidateVersion(chosen)));
  }

  function getSupportActor(): ActorContext {
    return {
      role: 'SupportAgent',
      actor:
        actorContext.role === 'SupportAgent' && actorContext.actor.trim()
          ? actorContext.actor
          : 'agent.bob',
    };
  }

  async function handleStep1QueryBeforeApproval() {
    if (!demoPolicy) {
      return;
    }
    setIsBusy(true);
    try {
      const result = await client.queryPolicies(
        { question, merchantId: demoPolicy.merchantId },
        getSupportActor()
      );
      setBeforeResult(result);
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsBusy(false);
    }
  }

  async function handleCreateDemoDraft() {
    if (!demoPolicy) {
      return;
    }
    setIsBusy(true);
    try {
      const created = await client.createDraftVersion(
        demoPolicy.id,
        { content: newDraftContent },
        {
          role: 'Merchant',
          actor:
            actorContext.role === 'Merchant' && actorContext.actor.trim()
              ? actorContext.actor
              : `merchant.${demoPolicy.merchantId.replace(/^m_/, '')}`,
        }
      );
      const updated = await client.getPolicy(demoPolicy.id);
      setDemoPolicy(updated);
      setActivatedVersionId(created.id);
      setQuestion(suggestQuestionFromDraft(updated, created));
      await onPolicyUpdated?.();
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsBusy(false);
    }
  }

  async function handleSubmitDraft() {
    if (!demoPolicy || !candidateVersion) {
      return;
    }
    setIsBusy(true);
    try {
      const submitted = await client.submitVersion(
        candidateVersion.id,
        'Submitted in leak-check demo',
        {
          role: 'Merchant',
          actor:
            actorContext.role === 'Merchant' && actorContext.actor.trim()
              ? actorContext.actor
              : candidateVersion.author,
        }
      );
      setDemoPolicy((prev) =>
        prev
          ? {
              ...prev,
              versions: prev.versions.map((v) => (v.id === submitted.id ? submitted : v)),
            }
          : prev
      );
      await onPolicyUpdated?.();
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsBusy(false);
    }
  }

  async function handleApproveDraft() {
    if (!demoPolicy || !candidateVersion) {
      return;
    }
    setIsBusy(true);
    try {
      const approved = await client.approveVersion(
        candidateVersion.id,
        'Approved in leak-check demo',
        {
          role: 'ComplianceOfficer',
          actor: approverActor,
        }
      );
      setActivatedVersionId(approved.id);
      setDemoPolicy((prev) =>
        prev
          ? {
              ...prev,
              versions: prev.versions.map((v) => (v.id === approved.id ? approved : v)),
            }
          : prev
      );
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsBusy(false);
    }
  }

  async function handleStep3QueryAfterApproval() {
    if (!demoPolicy) {
      return;
    }
    setIsBusy(true);
    try {
      const result = await client.queryPolicies(
        { question, merchantId: demoPolicy.merchantId },
        getSupportActor()
      );
      setAfterResult(result);
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsBusy(false);
    }
  }

  return (
    <section className="card leak-check-demo" aria-label="Leak-Check Demo">
      <div className="section-header-row">
        <div>
          <h2 className="section-title">Zero Draft-Leak Interactive Demo</h2>
          <p className="muted-text">
            Demonstrates that <code>Draft</code> and <code>InReview</code> policies never appear in
            RAG retrieval until Compliance approval and worker activation complete.
          </p>
        </div>
      </div>

      {sortedPolicies.length === 0 || !demoPolicy ? (
        <p className="muted-text">Load policies first to run the leak-check demo.</p>
      ) : (
        <div className="demo-steps">
          <div className="form-grid">
            <label className="field-stack">
              <span>Demo Policy</span>
              <select
                aria-label="Demo Policy"
                value={demoPolicy.id}
                onChange={(e) => handleSelectPolicy(e.target.value)}
              >
                {sortedPolicies.map((p) => {
                  const pending = getCandidateVersion(p);
                  return (
                    <option key={p.id} value={p.id}>
                      {p.merchantId} · {p.policyType}
                      {pending ? ` (v${pending.versionNumber} ${pending.state})` : ' (Active only)'}
                    </option>
                  );
                })}
              </select>
            </label>

            <label className="field-stack">
              <span>Compliance Approver Actor</span>
              <input
                type="text"
                aria-label="Compliance Approver Actor"
                value={approverActor}
                onChange={(e) => setApproverActor(e.target.value)}
              />
            </label>
          </div>

          <label className="field-stack">
            <span>Leak-Check Question</span>
            <input
              type="text"
              aria-label="Leak-Check Question"
              value={question}
              onChange={(e) => setQuestion(e.target.value)}
            />
          </label>

          {candidateVersion ? (
            <div className="demo-candidate-box">
              <div className="version-title-group">
                <strong>Candidate v{candidateVersion.versionNumber}</strong>
                <PolicyStateBadge state={candidateVersion.state} />
                {candidateVersion.state === 'Active' && (
                  <span className="pill-success">Activated (v{candidateVersion.versionNumber})</span>
                )}
              </div>
              <pre className="version-content-preview">{candidateVersion.content}</pre>
            </div>
          ) : (
            <div className="demo-candidate-box">
              <p className="muted-text">
                This policy currently has no pending Draft/InReview version. Create a demo draft to
                test pre-approval isolation:
              </p>
              <textarea
                aria-label="Demo Draft Content"
                rows={3}
                value={newDraftContent}
                onChange={(e) => setNewDraftContent(e.target.value)}
              />
              <div className="form-actions">
                <button
                  type="button"
                  className="btn btn-secondary"
                  disabled={isBusy}
                  onClick={() => void handleCreateDemoDraft()}
                >
                  Create Demo Draft
                </button>
              </div>
            </div>
          )}

          <div className="demo-step-card" role="region" aria-label="Step 1 Query Before Approval">
            <div className="demo-step-header">
              <h3>Step 1: Query Before Approval (SupportAgent)</h3>
              <button
                type="button"
                className="btn btn-primary"
                disabled={isBusy || !question.trim()}
                onClick={() => void handleStep1QueryBeforeApproval()}
              >
                1. Query Before Approval
              </button>
            </div>
            {beforeResult && (
              <div
                className={`answer-box${
                  beforeResult.citations.length === 0 ? ' answer-fail-closed' : ''
                }`}
              >
                <p className="answer-text">{beforeResult.answer}</p>
                <span className="muted-text">
                  Citations: {beforeResult.citations.length} · Snapshot:{' '}
                  {formatTimestamp(beforeResult.retrievalSnapshotAt)}
                </span>
              </div>
            )}
          </div>

          <div className="demo-step-card" role="region" aria-label="Step 2 Submit and Approve">
            <div className="demo-step-header">
              <h3>Step 2: Submit &amp; Approve via Compliance</h3>
              <div className="version-actions">
                {candidateVersion?.state === 'Draft' && (
                  <button
                    type="button"
                    className="btn btn-secondary"
                    disabled={isBusy}
                    onClick={() => void handleSubmitDraft()}
                  >
                    Submit Draft for Review
                  </button>
                )}
                {candidateVersion?.state === 'InReview' && (
                  <button
                    type="button"
                    className="btn btn-primary"
                    disabled={isBusy}
                    onClick={() => void handleApproveDraft()}
                  >
                    Approve &amp; Index
                  </button>
                )}
              </div>
            </div>
            {candidateVersion && (
              <p className="muted-text">
                {candidateVersion.state === 'ApprovedIndexing'
                  ? 'Polling every 1s until background worker completes indexing...'
                  : candidateVersion.state === 'Active'
                    ? 'Candidate version is now Active and indexed for retrieval.'
                    : candidateVersion.state === 'IndexingFailed'
                      ? `Indexing failed (${candidateVersion.lastIndexingError ?? 'unknown error'}).`
                      : 'Advance the candidate version through review and approval to activate it.'}
              </p>
            )}
          </div>

          <div className="demo-step-card" role="region" aria-label="Step 3 Re-run Same Query">
            <div className="demo-step-header">
              <h3>Step 3: Re-run Same Query After Activation</h3>
              <button
                type="button"
                className="btn btn-primary"
                disabled={isBusy || !question.trim()}
                onClick={() => void handleStep3QueryAfterApproval()}
              >
                3. Re-run Same Query
              </button>
            </div>
            {afterResult && (
              <div className="answer-box">
                <p className="answer-text">{afterResult.answer}</p>
                <span className="muted-text">
                  Snapshot: {formatTimestamp(afterResult.retrievalSnapshotAt)}
                </span>
                {afterResult.citations.length > 0 && (
                  <ul className="demo-citation-list">
                    {afterResult.citations.map((c) => (
                      <li key={`${c.ref}-${c.versionId}`}>
                        <strong>[{c.ref}]</strong> {c.merchantId} · {c.policyType} ·{' '}
                        <strong>v{c.versionNumber}</strong> (approved by {c.approvedBy}):{' '}
                        {c.excerpt}
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            )}
          </div>
        </div>
      )}
    </section>
  );
}
