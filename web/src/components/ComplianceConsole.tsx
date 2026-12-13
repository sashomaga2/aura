import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { toProblemDetails, type AuraApiClient } from '../api/client';
import type {
  ActorContext,
  DiffDto,
  PolicyDto,
  PolicyType,
  ProblemDetails,
  VersionDto,
} from '../api/types';
import { formatTimestamp, PolicyStateBadge } from './PolicyStateBadge';

interface ComplianceConsoleProps {
  client: AuraApiClient;
  actorContext: ActorContext;
  onError: (problem: ProblemDetails) => void;
  onPoliciesLoaded?: (policies: PolicyDto[]) => void;
}

const POLICY_TYPES: ReadonlyArray<PolicyType> = ['Return', 'Warranty', 'Fulfillment'];

function pickDefaultVersion(policy: PolicyDto | null): VersionDto | null {
  if (!policy || policy.versions.length === 0) {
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
    ) ?? ordered[0]
  );
}

function getPolicySummaryVersion(policy: PolicyDto): VersionDto | null {
  if (policy.versions.length === 0) {
    return null;
  }
  const ordered = [...policy.versions].sort((a, b) => b.versionNumber - a.versionNumber);
  return (
    ordered.find((v) => v.state !== 'Active' && v.state !== 'Superseded') ??
    ordered.find((v) => v.state === 'Active') ??
    ordered[0]
  );
}

export function ComplianceConsole({
  client,
  actorContext,
  onError,
  onPoliciesLoaded,
}: ComplianceConsoleProps) {
  const [policies, setPolicies] = useState<PolicyDto[]>([]);
  const [knownMerchants, setKnownMerchants] = useState<string[]>([]);
  const [merchantFilter, setMerchantFilter] = useState<string>('');
  const [selectedPolicyId, setSelectedPolicyId] = useState<string | null>(null);
  const [selectedPolicy, setSelectedPolicy] = useState<PolicyDto | null>(null);
  const [selectedVersionId, setSelectedVersionId] = useState<string | null>(null);
  const [diff, setDiff] = useState<DiffDto | null>(null);
  const [decisionReason, setDecisionReason] = useState<string>('');
  const [editContent, setEditContent] = useState<string>('');
  const [newDraftContent, setNewDraftContent] = useState<string>('');
  const [showCreatePolicy, setShowCreatePolicy] = useState<boolean>(false);
  const [createMerchantId, setCreateMerchantId] = useState<string>('');
  const [createPolicyType, setCreatePolicyType] = useState<PolicyType>('Return');
  const [createContent, setCreateContent] = useState<string>('');
  const [isLoading, setIsLoading] = useState<boolean>(false);
  const [isMutating, setIsMutating] = useState<boolean>(false);

  const isMountedRef = useRef(true);
  const merchantFilterRef = useRef(merchantFilter);
  merchantFilterRef.current = merchantFilter;
  const selectedPolicyIdRef = useRef(selectedPolicyId);
  selectedPolicyIdRef.current = selectedPolicyId;
  const onErrorRef = useRef(onError);
  onErrorRef.current = onError;
  const onPoliciesLoadedRef = useRef(onPoliciesLoaded);
  onPoliciesLoadedRef.current = onPoliciesLoaded;
  const isPollingRef = useRef(false);
  const listRequestSeqRef = useRef(0);
  const detailRequestSeqRef = useRef(0);

  useEffect(() => {
    isMountedRef.current = true;
    return () => {
      isMountedRef.current = false;
    };
  }, []);

  const applyPoliciesList = useCallback((list: PolicyDto[], isUnfiltered: boolean) => {
    setPolicies(list);
    setKnownMerchants((prev) => {
      const merged = new Set(prev);
      for (const p of list) {
        merged.add(p.merchantId);
      }
      return Array.from(merged).sort();
    });
    if (isUnfiltered) {
      onPoliciesLoadedRef.current?.(list);
    }
  }, []);

  const applyPolicyDetail = useCallback((detail: PolicyDto) => {
    setSelectedPolicy(detail);
    setPolicies((prev) => prev.map((p) => (p.id === detail.id ? detail : p)));
    setSelectedVersionId((prevVersionId) => {
      if (prevVersionId && detail.versions.some((v) => v.id === prevVersionId)) {
        return prevVersionId;
      }
      return pickDefaultVersion(detail)?.id ?? null;
    });
  }, []);

  const loadPoliciesAndSelection = useCallback(
    async (filterMerchant: string, preferredPolicyId?: string | null) => {
      const listSeq = ++listRequestSeqRef.current;
      const detailBaselineSeq = ++detailRequestSeqRef.current;
      const capturedFilter = filterMerchant;
      setIsLoading(true);
      try {
        const list = await client.listPolicies(capturedFilter || undefined);
        if (
          !isMountedRef.current ||
          listSeq !== listRequestSeqRef.current ||
          capturedFilter !== merchantFilterRef.current
        ) {
          return;
        }
        applyPoliciesList(list, capturedFilter === '');

        const userSwitchedPolicyDuringList = detailRequestSeqRef.current !== detailBaselineSeq;
        if (
          userSwitchedPolicyDuringList &&
          selectedPolicyIdRef.current &&
          list.some((p) => p.id === selectedPolicyIdRef.current)
        ) {
          return;
        }

        const candidateId =
          preferredPolicyId && list.some((p) => p.id === preferredPolicyId)
            ? preferredPolicyId
            : selectedPolicyIdRef.current && list.some((p) => p.id === selectedPolicyIdRef.current)
              ? selectedPolicyIdRef.current
              : list[0]?.id ?? null;

        selectedPolicyIdRef.current = candidateId;
        setSelectedPolicyId(candidateId);

        if (candidateId) {
          const detailSeq = ++detailRequestSeqRef.current;
          const detail = await client.getPolicy(candidateId);
          if (
            !isMountedRef.current ||
            listSeq !== listRequestSeqRef.current ||
            detailSeq !== detailRequestSeqRef.current ||
            candidateId !== selectedPolicyIdRef.current ||
            capturedFilter !== merchantFilterRef.current
          ) {
            return;
          }
          applyPolicyDetail(detail);
        } else {
          detailRequestSeqRef.current++;
          setSelectedPolicy(null);
          setSelectedVersionId(null);
          setDiff(null);
        }
      } catch (err) {
        if (
          isMountedRef.current &&
          listSeq === listRequestSeqRef.current &&
          capturedFilter === merchantFilterRef.current
        ) {
          onErrorRef.current(toProblemDetails(err));
        }
      } finally {
        if (isMountedRef.current && listSeq === listRequestSeqRef.current) {
          setIsLoading(false);
        }
      }
    },
    [client, applyPoliciesList, applyPolicyDetail]
  );

  useEffect(() => {
    void loadPoliciesAndSelection(merchantFilter);
  }, [merchantFilter, loadPoliciesAndSelection]);

  const selectedVersion = useMemo(() => {
    if (!selectedPolicy) {
      return null;
    }
    return (
      selectedPolicy.versions.find((v) => v.id === selectedVersionId) ??
      pickDefaultVersion(selectedPolicy)
    );
  }, [selectedPolicy, selectedVersionId]);

  useEffect(() => {
    if (selectedVersion?.state === 'Draft') {
      setEditContent(selectedVersion.content);
    }
  }, [selectedVersion?.id, selectedVersion?.state, selectedVersion?.content]);

  useEffect(() => {
    if (!selectedPolicy || !selectedVersion) {
      setDiff(null);
      return;
    }
    let cancelled = false;
    void client
      .getVersionDiff(selectedPolicy.id, selectedVersion.id)
      .then((result) => {
        if (!cancelled && isMountedRef.current) {
          setDiff(result);
        }
      })
      .catch((err) => {
        if (!cancelled && isMountedRef.current) {
          setDiff(null);
          onErrorRef.current(toProblemDetails(err));
        }
      });

    return () => {
      cancelled = true;
    };
  }, [client, selectedPolicy?.id, selectedVersion?.id, selectedVersion?.content]);

  const hasIndexingVersion = useMemo(() => {
    const inList = policies.some((p) => p.versions.some((v) => v.state === 'ApprovedIndexing'));
    const inSelected =
      selectedPolicy?.versions.some((v) => v.state === 'ApprovedIndexing') ?? false;
    return inList || inSelected;
  }, [policies, selectedPolicy]);

  useEffect(() => {
    if (!hasIndexingVersion) {
      return;
    }

    let cancelled = false;
    const intervalId = window.setInterval(() => {
      if (cancelled || !isMountedRef.current || isPollingRef.current) {
        return;
      }
      isPollingRef.current = true;
      const capturedFilter = merchantFilterRef.current;
      const capturedListSeq = listRequestSeqRef.current;

      void (async () => {
        try {
          const list = await client.listPolicies(capturedFilter || undefined);
          if (
            cancelled ||
            !isMountedRef.current ||
            capturedFilter !== merchantFilterRef.current ||
            capturedListSeq !== listRequestSeqRef.current
          ) {
            return;
          }
          applyPoliciesList(list, capturedFilter === '');

          const targetId =
            selectedPolicyIdRef.current && list.some((p) => p.id === selectedPolicyIdRef.current)
              ? selectedPolicyIdRef.current
              : list[0]?.id ?? null;

          if (targetId) {
            const capturedDetailSeq = detailRequestSeqRef.current;
            const detail = await client.getPolicy(targetId);
            if (
              cancelled ||
              !isMountedRef.current ||
              capturedFilter !== merchantFilterRef.current ||
              capturedListSeq !== listRequestSeqRef.current ||
              capturedDetailSeq !== detailRequestSeqRef.current ||
              targetId !== selectedPolicyIdRef.current
            ) {
              return;
            }
            applyPolicyDetail(detail);
          }
        } catch (err) {
          if (
            !cancelled &&
            isMountedRef.current &&
            capturedFilter === merchantFilterRef.current &&
            capturedListSeq === listRequestSeqRef.current
          ) {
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
  }, [hasIndexingVersion, client, applyPoliciesList, applyPolicyDetail]);

  function handleMerchantFilterChange(nextFilter: string) {
    merchantFilterRef.current = nextFilter;
    listRequestSeqRef.current++;
    detailRequestSeqRef.current++;
    setMerchantFilter(nextFilter);
  }

  async function handleSelectPolicy(policyId: string) {
    const detailSeq = ++detailRequestSeqRef.current;
    selectedPolicyIdRef.current = policyId;
    setSelectedPolicyId(policyId);
    setSelectedVersionId(null);
    try {
      const detail = await client.getPolicy(policyId);
      if (
        !isMountedRef.current ||
        detailSeq !== detailRequestSeqRef.current ||
        selectedPolicyIdRef.current !== policyId
      ) {
        return;
      }
      applyPolicyDetail(detail);
      const nextDefault = pickDefaultVersion(detail);
      setSelectedVersionId(nextDefault?.id ?? null);
    } catch (err) {
      if (
        isMountedRef.current &&
        detailSeq === detailRequestSeqRef.current &&
        selectedPolicyIdRef.current === policyId
      ) {
        onErrorRef.current(toProblemDetails(err));
      }
    }
  }

  async function runMutation(action: () => Promise<VersionDto | void>, focusPolicyId?: string) {
    setIsMutating(true);
    try {
      const updated = await action();
      const targetPolicyId = focusPolicyId ?? updated?.policyId ?? selectedPolicyId;
      await loadPoliciesAndSelection(merchantFilter, targetPolicyId);
      if (updated?.id) {
        setSelectedVersionId(updated.id);
      }
    } catch (err) {
      onError(toProblemDetails(err));
    } finally {
      setIsMutating(false);
    }
  }

  async function handleCreatePolicy(event: React.FormEvent) {
    event.preventDefault();
    await runMutation(async () => {
      const created = await client.createPolicy({
        merchantId: createMerchantId,
        policyType: createPolicyType,
        content: createContent,
      });
      setCreateMerchantId('');
      setCreateContent('');
      setShowCreatePolicy(false);
      return created;
    });
  }

  async function handleCreateDraftVersion(event: React.FormEvent) {
    event.preventDefault();
    if (!selectedPolicy) {
      return;
    }
    await runMutation(async () => {
      const created = await client.createDraftVersion(selectedPolicy.id, {
        content: newDraftContent,
      });
      setNewDraftContent('');
      return created;
    }, selectedPolicy.id);
  }

  async function handleSaveDraft(versionId: string) {
    await runMutation(
      () => client.updateDraft(versionId, { content: editContent }),
      selectedPolicy?.id
    );
  }

  async function handleTransition(
    versionId: string,
    kind: 'submit' | 'withdraw' | 'approve' | 'reject' | 'revoke'
  ) {
    await runMutation(async () => {
      switch (kind) {
        case 'submit':
          return client.submitVersion(versionId, decisionReason);
        case 'withdraw':
          return client.withdrawVersion(versionId, decisionReason);
        case 'approve':
          return client.approveVersion(versionId, decisionReason);
        case 'reject':
          return client.rejectVersion(versionId, decisionReason);
        case 'revoke':
          return client.revokeVersion(versionId, decisionReason);
      }
    }, selectedPolicy?.id);
  }

  const orderedVersions = useMemo(() => {
    if (!selectedPolicy) {
      return [];
    }
    return [...selectedPolicy.versions].sort((a, b) => b.versionNumber - a.versionNumber);
  }, [selectedPolicy]);

  return (
    <section className="console-root" aria-label="Compliance Console">
      <div className="panel-toolbar card">
        <div className="toolbar-left">
          <h2 className="section-title">Compliance Console</h2>
          <span className="muted-text">
            Acting as <strong>{actorContext.role}</strong> ({actorContext.actor || 'unset'})
            {hasIndexingVersion && ' · Auto-polling indexing status every 1s'}
          </span>
        </div>

        <div className="toolbar-actions">
          <label className="field-inline">
            <span>Merchant</span>
            <select
              aria-label="Filter Policies by Merchant"
              value={merchantFilter}
              onChange={(event) => handleMerchantFilterChange(event.target.value)}
            >
              <option value="">All merchants</option>
              {knownMerchants.map((merchant) => (
                <option key={merchant} value={merchant}>
                  {merchant}
                </option>
              ))}
            </select>
          </label>

          <button
            type="button"
            className="btn btn-secondary"
            disabled={isLoading || isMutating}
            onClick={() => void loadPoliciesAndSelection(merchantFilter, selectedPolicyId)}
          >
            Refresh
          </button>

          <button
            type="button"
            className="btn btn-primary"
            onClick={() => setShowCreatePolicy((prev) => !prev)}
          >
            {showCreatePolicy ? 'Close New Policy' : 'New Policy'}
          </button>
        </div>
      </div>

      {showCreatePolicy && (
        <form className="card form-panel" onSubmit={(e) => void handleCreatePolicy(e)}>
          <h3>Create New Policy (POST /api/policies)</h3>
          <div className="form-grid">
            <label className="field-stack">
              <span>Merchant ID</span>
              <input
                type="text"
                aria-label="New Policy Merchant ID"
                value={createMerchantId}
                placeholder="e.g. m_techzone"
                onChange={(e) => setCreateMerchantId(e.target.value)}
              />
            </label>

            <label className="field-stack">
              <span>Policy Type</span>
              <select
                aria-label="New Policy Type"
                value={createPolicyType}
                onChange={(e) => setCreatePolicyType(e.target.value as PolicyType)}
              >
                {POLICY_TYPES.map((pt) => (
                  <option key={pt} value={pt}>
                    {pt}
                  </option>
                ))}
              </select>
            </label>
          </div>

          <label className="field-stack">
            <span>Draft Policy Markdown</span>
            <textarea
              aria-label="New Policy Content"
              rows={4}
              value={createContent}
              placeholder="# Return Policy..."
              onChange={(e) => setCreateContent(e.target.value)}
            />
          </label>

          <div className="form-actions">
            <button type="submit" className="btn btn-primary" disabled={isMutating}>
              Create Policy Draft
            </button>
          </div>
        </form>
      )}

      <div className="console-layout">
        <aside className="card policy-list-panel" aria-label="Policies List">
          <h3>Policies ({policies.length})</h3>
          {policies.length === 0 ? (
            <p className="muted-text">{isLoading ? 'Loading policies...' : 'No policies found.'}</p>
          ) : (
            <ul className="policy-list">
              {policies.map((policy) => {
                const activeVersion = policy.versions.find((v) => v.state === 'Active');
                const summaryVersion = getPolicySummaryVersion(policy);
                const isSelected = policy.id === selectedPolicyId;
                return (
                  <li key={policy.id}>
                    <button
                      type="button"
                      className={`policy-list-item${isSelected ? ' selected' : ''}`}
                      aria-pressed={isSelected}
                      onClick={() => void handleSelectPolicy(policy.id)}
                    >
                      <div className="policy-item-top">
                        <strong>{policy.merchantId}</strong>
                        <span className="pill-subtle">{policy.policyType}</span>
                      </div>
                      <div className="policy-item-bottom">
                        <span className="muted-text">
                          {activeVersion ? `Active: v${activeVersion.versionNumber}` : 'No active version'}
                        </span>
                        {summaryVersion && <PolicyStateBadge state={summaryVersion.state} />}
                      </div>
                    </button>
                  </li>
                );
              })}
            </ul>
          )}
        </aside>

        <div className="console-detail">
          {!selectedPolicy ? (
            <div className="card">
              <p className="muted-text">Select a policy to inspect versions, diff, and audit trail.</p>
            </div>
          ) : (
            <>
              <div className="card">
                <div className="detail-header">
                  <div>
                    <h3>
                      {selectedPolicy.merchantId} · {selectedPolicy.policyType} Policy
                    </h3>
                    <p className="muted-text">
                      Policy ID: <code>{selectedPolicy.id}</code>
                    </p>
                  </div>
                  <label className="field-inline">
                    <span>Decision Reason</span>
                    <input
                      type="text"
                      aria-label="Decision Reason"
                      value={decisionReason}
                      placeholder="Optional reason for audit log"
                      onChange={(e) => setDecisionReason(e.target.value)}
                    />
                  </label>
                </div>

                <h4>Version Timeline</h4>
                <div className="version-timeline">
                  {orderedVersions.map((version) => {
                    const isFocused = selectedVersion?.id === version.id;
                    return (
                      <article
                        key={version.id}
                        className={`version-card${isFocused ? ' focused' : ''}`}
                      >
                        <div className="version-card-header">
                          <div className="version-title-group">
                            <strong>v{version.versionNumber}</strong>
                            <PolicyStateBadge state={version.state} />
                            <span className="muted-text">Author: {version.author}</span>
                          </div>
                          <button
                            type="button"
                            className="btn btn-ghost"
                            onClick={() => setSelectedVersionId(version.id)}
                          >
                            {isFocused ? 'Inspecting' : 'Inspect / Diff'}
                          </button>
                        </div>

                        <div className="version-meta">
                          <span>Created: {formatTimestamp(version.createdAt)}</span>
                          {version.approvedBy && (
                            <span>
                              Approved by {version.approvedBy} ({formatTimestamp(version.approvedAt)})
                            </span>
                          )}
                          {version.activatedAt && (
                            <span>Activated: {formatTimestamp(version.activatedAt)}</span>
                          )}
                        </div>

                        {(version.state === 'IndexingFailed' ||
                          version.indexingAttempts > 0 ||
                          version.lastIndexingError) && (
                          <div className="indexing-error-box" role="status">
                            <strong>Attempt {version.indexingAttempts}</strong>
                            {version.lastIndexingError && (
                              <span className="indexing-error-text">{version.lastIndexingError}</span>
                            )}
                          </div>
                        )}

                        <pre className="version-content-preview">{version.content}</pre>

                        {isFocused && version.state === 'Draft' && (
                          <div className="draft-editor">
                            <label className="field-stack">
                              <span>Edit Draft Content (PUT /api/versions/{version.id})</span>
                              <textarea
                                aria-label={`Edit Draft v${version.versionNumber}`}
                                rows={4}
                                value={editContent}
                                onChange={(e) => setEditContent(e.target.value)}
                              />
                            </label>
                            <div className="version-actions">
                              <button
                                type="button"
                                className="btn btn-secondary"
                                disabled={isMutating}
                                onClick={() => void handleSaveDraft(version.id)}
                              >
                                Save Draft
                              </button>
                            </div>
                          </div>
                        )}

                        <div className="version-actions">
                          {version.state === 'Draft' && (
                            <>
                              <button
                                type="button"
                                className="btn btn-primary"
                                disabled={isMutating}
                                onClick={() => void handleTransition(version.id, 'submit')}
                              >
                                Submit for Review
                              </button>
                              <button
                                type="button"
                                className="btn btn-secondary"
                                disabled={isMutating}
                                onClick={() => void handleTransition(version.id, 'withdraw')}
                              >
                                Withdraw
                              </button>
                            </>
                          )}
                          {version.state === 'InReview' && (
                            <>
                              <button
                                type="button"
                                className="btn btn-primary"
                                disabled={isMutating}
                                onClick={() => void handleTransition(version.id, 'approve')}
                              >
                                Approve
                              </button>
                              <button
                                type="button"
                                className="btn btn-danger"
                                disabled={isMutating}
                                onClick={() => void handleTransition(version.id, 'reject')}
                              >
                                Reject
                              </button>
                              <button
                                type="button"
                                className="btn btn-secondary"
                                disabled={isMutating}
                                onClick={() => void handleTransition(version.id, 'withdraw')}
                              >
                                Withdraw
                              </button>
                            </>
                          )}
                          {version.state === 'Active' && (
                            <button
                              type="button"
                              className="btn btn-danger"
                              disabled={isMutating}
                              onClick={() => void handleTransition(version.id, 'revoke')}
                            >
                              Revoke
                            </button>
                          )}
                        </div>
                      </article>
                    );
                  })}
                </div>

                <form
                  className="new-draft-form"
                  onSubmit={(e) => void handleCreateDraftVersion(e)}
                >
                  <h4>Create New Draft Version</h4>
                  <label className="field-stack">
                    <span>New Version Content</span>
                    <textarea
                      aria-label="New Draft Version Content"
                      rows={3}
                      value={newDraftContent}
                      placeholder="Enter updated policy markdown for the next version..."
                      onChange={(e) => setNewDraftContent(e.target.value)}
                    />
                  </label>
                  <div className="form-actions">
                    <button type="submit" className="btn btn-secondary" disabled={isMutating}>
                      Create Draft Version
                    </button>
                  </div>
                </form>
              </div>

              <div className="card">
                <h4>
                  Diff Against Active{' '}
                  {diff && (
                    <span className="muted-text">
                      (v{diff.candidateVersionNumber} vs{' '}
                      {diff.activeVersionNumber !== null
                        ? `v${diff.activeVersionNumber}`
                        : 'no active baseline'}
                      )
                    </span>
                  )}
                </h4>
                {!diff ? (
                  <p className="muted-text">Select a version to view diff.</p>
                ) : (
                  <div className="diff-viewer" role="region" aria-label="Policy Version Diff">
                    {diff.lines.map((line, index) => {
                      const marker =
                        line.kind === 'Added' ? '+' : line.kind === 'Removed' ? '-' : ' ';
                      return (
                        <div
                          key={`${index}-${line.kind}`}
                          className={`diff-line diff-${line.kind.toLowerCase()}`}
                        >
                          <span className="diff-line-no">{line.oldLineNumber ?? ''}</span>
                          <span className="diff-line-no">{line.newLineNumber ?? ''}</span>
                          <span className="diff-marker">{marker}</span>
                          <span className="diff-text">{line.text}</span>
                        </div>
                      );
                    })}
                  </div>
                )}
              </div>

              <div className="card">
                <h4>Audit Trail ({selectedPolicy.auditEvents.length})</h4>
                {selectedPolicy.auditEvents.length === 0 ? (
                  <p className="muted-text">No audit events recorded.</p>
                ) : (
                  <div className="table-scroll">
                    <table className="audit-table">
                      <thead>
                        <tr>
                          <th>Timestamp</th>
                          <th>Actor</th>
                          <th>Role</th>
                          <th>Action</th>
                          <th>Transition</th>
                          <th>Reason</th>
                        </tr>
                      </thead>
                      <tbody>
                        {selectedPolicy.auditEvents.map((evt) => (
                          <tr key={evt.id}>
                            <td>{formatTimestamp(evt.createdAt)}</td>
                            <td>{evt.actor}</td>
                            <td>{evt.actorRole}</td>
                            <td>{evt.action}</td>
                            <td>
                              {evt.fromState ?? '—'} &rarr; {evt.toState ?? '—'}
                            </td>
                            <td>{evt.reason ?? '—'}</td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  </div>
                )}
              </div>
            </>
          )}
        </div>
      </div>
    </section>
  );
}
