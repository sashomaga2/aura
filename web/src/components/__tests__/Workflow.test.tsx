import '@testing-library/jest-dom/vitest';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { App } from '../../App';
import { createApiClient, ProblemDetailsError, type AuraApiClient } from '../../api/client';
import type {
  ActorContext,
  DiffDto,
  PolicyDto,
  PolicyQueryResponse,
  ProblemDetails,
  VersionDto,
} from '../../api/types';
import { ComplianceConsole } from '../ComplianceConsole';
import { ErrorBanner } from '../ErrorBanner';
import { LeakCheckDemo } from '../LeakCheckDemo';
import { RoleSwitcher } from '../RoleSwitcher';
import { SupportQuery } from '../SupportQuery';

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
});

function makeVersion(overrides: Partial<VersionDto> = {}): VersionDto {
  return {
    id: 'ver-1',
    policyId: 'pol-1',
    versionNumber: 1,
    state: 'Draft',
    content: '# TechZone Return Policy\n\nItems may be returned within 30 days.',
    author: 'merchant.alice',
    approvedBy: null,
    createdAt: '2026-12-10T10:00:00Z',
    approvedAt: null,
    activatedAt: null,
    lastIndexingError: null,
    indexingAttempts: 0,
    ...overrides,
  };
}

function makePolicy(overrides: Partial<PolicyDto> = {}): PolicyDto {
  const version = makeVersion();
  return {
    id: 'pol-1',
    merchantId: 'm_techzone',
    policyType: 'Return',
    createdAt: '2026-12-10T09:00:00Z',
    versions: [version],
    auditEvents: [
      {
        id: 'aud-1',
        policyId: 'pol-1',
        versionId: version.id,
        actor: 'merchant.alice',
        actorRole: 'Merchant',
        action: 'Created',
        fromState: null,
        toState: 'Draft',
        reason: null,
        createdAt: '2026-12-10T10:00:00Z',
      },
    ],
    ...overrides,
  };
}

function makeDiff(overrides: Partial<DiffDto> = {}): DiffDto {
  return {
    policyId: 'pol-1',
    candidateVersionId: 'ver-1',
    candidateVersionNumber: 1,
    activeVersionId: null,
    activeVersionNumber: null,
    lines: [
      {
        kind: 'Added',
        text: '# TechZone Return Policy',
        oldLineNumber: null,
        newLineNumber: 1,
      },
    ],
    ...overrides,
  };
}

function createDeferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function createMockClient(overrides: Partial<AuraApiClient> = {}): AuraApiClient {
  const defaultPolicy = makePolicy();
  return {
    getHealth: vi.fn().mockResolvedValue({ status: 'ok', database: 'connected' }),
    listActiveMerchants: vi.fn().mockResolvedValue(['m_techzone']),
    listPolicies: vi.fn().mockResolvedValue([defaultPolicy]),
    getPolicy: vi.fn().mockResolvedValue(defaultPolicy),
    getVersionDiff: vi.fn().mockResolvedValue(makeDiff()),
    createPolicy: vi.fn().mockResolvedValue(defaultPolicy.versions[0]),
    createDraftVersion: vi.fn().mockResolvedValue(defaultPolicy.versions[0]),
    updateDraft: vi.fn().mockResolvedValue(defaultPolicy.versions[0]),
    submitVersion: vi.fn().mockResolvedValue(makeVersion({ state: 'InReview' })),
    withdrawVersion: vi.fn().mockResolvedValue(makeVersion({ state: 'Withdrawn' })),
    approveVersion: vi.fn().mockResolvedValue(makeVersion({ state: 'ApprovedIndexing', approvedBy: 'officer.ivanova' })),
    rejectVersion: vi.fn().mockResolvedValue(makeVersion({ state: 'Rejected' })),
    revokeVersion: vi.fn().mockResolvedValue(makeVersion({ state: 'Revoked' })),
    queryPolicies: vi.fn().mockResolvedValue({
      answer: 'No approved policy found',
      citations: [],
      retrievalSnapshotAt: '2026-12-10T12:00:00Z',
    }),
    ...overrides,
  };
}

describe('AuraMarket API client', () => {
  it('attaches X-Aura-Role and X-Aura-Actor headers and throws structured ProblemDetailsError', async () => {
    const actor: ActorContext = { role: 'ComplianceOfficer', actor: 'officer.ivanova' };
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      )
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            type: 'https://auramarket.dev/errors/forbidden',
            title: 'Forbidden',
            status: 403,
            detail: 'Four-eyes violation: author cannot approve own version',
            errors: { actor: ['Author cannot approve own version.'] },
          }),
          {
            status: 403,
            headers: { 'Content-Type': 'application/problem+json' },
          }
        )
      );

    const client = createApiClient(() => actor);
    await client.listPolicies('m_techzone');

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [firstUrl, firstInit] = fetchMock.mock.calls[0];
    expect(firstUrl).toBe('/api/policies?merchantId=m_techzone');
    const firstHeaders = new Headers(firstInit?.headers);
    expect(firstHeaders.get('X-Aura-Role')).toBe('ComplianceOfficer');
    expect(firstHeaders.get('X-Aura-Actor')).toBe('officer.ivanova');

    let thrown: unknown;
    try {
      await client.approveVersion('ver-1', 'Try self-approve');
    } catch (err) {
      thrown = err;
    }

    expect(thrown).toBeInstanceOf(ProblemDetailsError);
    const problemErr = thrown as ProblemDetailsError;
    expect(problemErr.status).toBe(403);
    expect(problemErr.problem.title).toBe('Forbidden');
    expect(problemErr.problem.detail).toBe('Four-eyes violation: author cannot approve own version');
    expect(problemErr.problem.errors).toEqual({ actor: ['Author cannot approve own version.'] });
  });

  it('fetches active merchants via GET /api/merchants with actor headers', async () => {
    const actor: ActorContext = { role: 'SupportAgent', actor: 'agent.bob' };
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(JSON.stringify(['m_homestyle', 'm_techzone']), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      })
    );

    const client = createApiClient(() => actor);
    const merchants = await client.listActiveMerchants();

    expect(merchants).toEqual(['m_homestyle', 'm_techzone']);
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('/api/merchants');
    const headers = new Headers(init?.headers);
    expect(headers.get('X-Aura-Role')).toBe('SupportAgent');
    expect(headers.get('X-Aura-Actor')).toBe('agent.bob');
  });

  it('allows switching role and customizing actor via RoleSwitcher', async () => {
    const user = userEvent.setup();
    const onChange = vi.fn();

    render(
      <RoleSwitcher
        value={{ role: 'Merchant', actor: 'merchant.alice' }}
        onChange={onChange}
      />
    );

    await user.click(screen.getByRole('button', { name: /ComplianceOfficer/i }));
    expect(onChange).toHaveBeenCalledWith({
      role: 'ComplianceOfficer',
      actor: 'officer.ivanova',
    });

    const actorInput = screen.getByLabelText(/Actor ID/i);
    fireEvent.change(actorInput, { target: { value: 'officer.custom' } });
    expect(onChange).toHaveBeenLastCalledWith({
      role: 'Merchant',
      actor: 'officer.custom',
    });
  });
});

describe('AuraMarket AURA-7 Workflows', () => {
  it('ComplianceConsole_PollsIndexingVersion_AndUpdatesBadgeToActiveWithoutReload', async () => {
    vi.useFakeTimers();

    const indexingVersion = makeVersion({
      id: 'ver-2',
      versionNumber: 2,
      state: 'ApprovedIndexing',
      approvedBy: 'officer.ivanova',
      approvedAt: '2026-12-10T12:00:00Z',
    });
    const activeVersion = makeVersion({
      id: 'ver-2',
      versionNumber: 2,
      state: 'Active',
      approvedBy: 'officer.ivanova',
      approvedAt: '2026-12-10T12:00:00Z',
      activatedAt: '2026-12-10T12:00:01Z',
    });

    const indexingPolicy = makePolicy({ versions: [indexingVersion] });
    const activePolicy = makePolicy({ versions: [activeVersion] });

    const listPolicies = vi
      .fn()
      .mockResolvedValueOnce([indexingPolicy])
      .mockResolvedValue([activePolicy]);
    const getPolicy = vi
      .fn()
      .mockResolvedValueOnce(indexingPolicy)
      .mockResolvedValue(activePolicy);

    const client = createMockClient({
      listPolicies,
      getPolicy,
      getVersionDiff: vi.fn().mockResolvedValue(makeDiff({ candidateVersionId: 'ver-2', candidateVersionNumber: 2 })),
    });

    render(
      <ComplianceConsole
        client={client}
        actorContext={{ role: 'ComplianceOfficer', actor: 'officer.ivanova' }}
        onError={vi.fn()}
      />
    );

    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getAllByText('Indexing…').length).toBeGreaterThan(0);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1000);
    });

    expect(screen.queryByText('Indexing…')).not.toBeInTheDocument();
    expect(screen.getAllByText('Active').length).toBeGreaterThan(0);

    const callsAfterActivation = listPolicies.mock.calls.length;
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000);
    });
    expect(listPolicies.mock.calls.length).toBe(callsAfterActivation);
  });

  it('ComplianceConsole_DisplaysIndexingFailedRedBadge_WithAttemptCountAndLastError', async () => {
    const failedVersion = makeVersion({
      id: 'ver-failed',
      versionNumber: 3,
      state: 'IndexingFailed',
      approvedBy: 'officer.ivanova',
      approvedAt: '2026-12-10T12:00:00Z',
      indexingAttempts: 5,
      lastIndexingError: 'Embedding provider timeout after 5 retries.',
    });
    const failedPolicy = makePolicy({ versions: [failedVersion] });

    const client = createMockClient({
      listPolicies: vi.fn().mockResolvedValue([failedPolicy]),
      getPolicy: vi.fn().mockResolvedValue(failedPolicy),
      getVersionDiff: vi.fn().mockResolvedValue(makeDiff({ candidateVersionId: 'ver-failed', candidateVersionNumber: 3 })),
    });

    render(
      <ComplianceConsole
        client={client}
        actorContext={{ role: 'ComplianceOfficer', actor: 'officer.ivanova' }}
        onError={vi.fn()}
      />
    );

    const badges = await screen.findAllByText('Indexing failed');
    expect(badges.length).toBeGreaterThan(0);
    expect(badges[0]).toHaveAttribute('data-state', 'IndexingFailed');
    expect(badges[0].className).toMatch(/indexing-failed/i);
    expect(screen.getByText(/Attempt 5/i)).toBeInTheDocument();
    expect(screen.getByText(/Embedding provider timeout after 5 retries\./i)).toBeInTheDocument();
  });

  it('SupportQuery_RendersAnswerAndCitationCardsWithMetadata', async () => {
    const user = userEvent.setup();
    const response: PolicyQueryResponse = {
      answer: 'Unopened electronics may be returned within 30 days of delivery [1].',
      retrievalSnapshotAt: '2026-12-10T12:05:00Z',
      citations: [
        {
          ref: 1,
          documentId: 'doc-1111-2222',
          merchantId: 'm_techzone',
          policyType: 'Return',
          versionId: 'ver-2',
          versionNumber: 2,
          approvedAt: '2026-12-10T10:00:00Z',
          approvedBy: 'officer.ivanova',
          excerpt: 'Unopened electronics may be returned within 30 days of delivery with original packaging.',
        },
      ],
    };

    const queryPolicies = vi.fn().mockResolvedValue(response);
    const client = createMockClient({ queryPolicies });

    render(
      <SupportQuery
        client={client}
        actorContext={{ role: 'SupportAgent', actor: 'agent.bob' }}
        merchants={['m_techzone', 'm_homestyle']}
        onError={vi.fn()}
      />
    );

    await user.selectOptions(screen.getByLabelText(/Merchant Filter/i), 'm_techzone');
    await user.type(screen.getByLabelText(/Policy Question/i), 'What is the return window?');
    await user.click(screen.getByRole('button', { name: /Ask Policy Assistant/i }));

    await waitFor(() => {
      expect(queryPolicies).toHaveBeenCalledWith({
        question: 'What is the return window?',
        merchantId: 'm_techzone',
      });
    });

    expect(
      await screen.findByText(/Unopened electronics may be returned within 30 days of delivery \[1\]\./i)
    ).toBeInTheDocument();
    expect(screen.getByText(/2026-12-10T12:05:00Z|Dec 10, 2026/i)).toBeInTheDocument();

    const citationButton = screen.getByRole('button', { name: /\[1\].*m_techzone/i });
    expect(citationButton).toHaveTextContent('doc-1111-2222');
    expect(citationButton).toHaveTextContent('Return');
    expect(citationButton).toHaveTextContent('v2');
    expect(citationButton).toHaveTextContent('officer.ivanova');
    expect(citationButton).toHaveTextContent(
      'Unopened electronics may be returned within 30 days of delivery with original packaging.'
    );

    await user.click(citationButton);
    expect(citationButton).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText(/Selected Citation \[1\]/i)).toBeInTheDocument();
  });

  it('LeakCheckDemo_ShowsNoResultBeforeApproval_AndNewVersionAfter', async () => {
    const activeV2 = makeVersion({
      id: 'ver-2',
      versionNumber: 2,
      state: 'Active',
      content: '# TechZone Standard Return Policy\n\nStandard 30-day return window.',
      approvedBy: 'officer.ivanova',
      approvedAt: '2026-12-10T10:00:00Z',
      activatedAt: '2026-12-10T10:01:00Z',
    });
    const draftV3 = makeVersion({
      id: 'ver-3',
      versionNumber: 3,
      state: 'Draft',
      content: '# TechZone VIP Return Draft\n\nGold members get 60-day VIP return window with code PROMO-60VIP.',
      author: 'merchant.techzone',
    });
    const inReviewV3 = { ...draftV3, state: 'InReview' as const };
    const indexingV3 = {
      ...draftV3,
      state: 'ApprovedIndexing' as const,
      approvedBy: 'officer.ivanova',
      approvedAt: '2026-12-10T12:10:00Z',
    };
    const activeV3 = {
      ...indexingV3,
      state: 'Active' as const,
      activatedAt: '2026-12-10T12:10:01Z',
    };

    const initialPolicy = makePolicy({
      id: 'pol-tech-return',
      merchantId: 'm_techzone',
      policyType: 'Return',
      versions: [activeV2, draftV3],
    });
    const activePolicyAfter = makePolicy({
      id: 'pol-tech-return',
      merchantId: 'm_techzone',
      policyType: 'Return',
      versions: [{ ...activeV2, state: 'Superseded' }, activeV3],
    });

    const queryPolicies = vi
      .fn()
      .mockResolvedValueOnce({
        answer: 'No approved policy found',
        citations: [],
        retrievalSnapshotAt: '2026-12-10T12:09:00Z',
      })
      .mockResolvedValueOnce({
        answer: 'Gold members get 60-day VIP return window with code PROMO-60VIP [1].',
        retrievalSnapshotAt: '2026-12-10T12:10:05Z',
        citations: [
          {
            ref: 1,
            documentId: 'doc-vip-3',
            merchantId: 'm_techzone',
            policyType: 'Return',
            versionId: 'ver-3',
            versionNumber: 3,
            approvedAt: '2026-12-10T12:10:00Z',
            approvedBy: 'officer.ivanova',
            excerpt: 'Gold members get 60-day VIP return window with code PROMO-60VIP.',
          },
        ],
      });

    const submitVersion = vi.fn().mockResolvedValue(inReviewV3);
    const approveVersion = vi.fn().mockResolvedValue(indexingV3);
    const getPolicy = vi
      .fn()
      .mockResolvedValueOnce(activePolicyAfter);

    const client = createMockClient({
      queryPolicies,
      submitVersion,
      approveVersion,
      getPolicy,
    });

    render(
      <LeakCheckDemo
        client={client}
        actorContext={{ role: 'ComplianceOfficer', actor: 'officer.ivanova' }}
        policies={[initialPolicy]}
        onError={vi.fn()}
      />
    );

    vi.useFakeTimers();

    fireEvent.click(screen.getByRole('button', { name: /1\. Query Before Approval/i }));
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText('No approved policy found')).toBeInTheDocument();
    expect(queryPolicies).toHaveBeenNthCalledWith(
      1,
      expect.objectContaining({ merchantId: 'm_techzone' }),
      expect.objectContaining({ role: 'SupportAgent' })
    );

    fireEvent.click(screen.getByRole('button', { name: /Submit Draft for Review/i }));
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(submitVersion).toHaveBeenCalledWith(
      'ver-3',
      expect.any(String),
      expect.objectContaining({ role: 'Merchant' })
    );

    fireEvent.click(screen.getByRole('button', { name: /Approve & Index/i }));
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(approveVersion).toHaveBeenCalledWith(
      'ver-3',
      expect.any(String),
      { role: 'ComplianceOfficer', actor: 'officer.ivanova' }
    );
    expect(screen.getByText('Indexing…')).toBeInTheDocument();

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1000);
    });

    expect(screen.getByText(/Activated \(v3\)/i)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: /3\. Re-run Same Query/i }));
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    const step3 = screen.getByRole('region', { name: /Step 3 Re-run Same Query/i });
    expect(
      within(step3).getByText(/Gold members get 60-day VIP return window with code PROMO-60VIP \[1\]\./i)
    ).toBeInTheDocument();
    expect(within(step3).getByText(/^v3$/i)).toBeInTheDocument();
  });

  it('ErrorBanner_DisplaysProblemDetailsTitleDetailAndFieldErrors', async () => {
    const user = userEvent.setup();
    const onDismiss = vi.fn();
    const problem: ProblemDetails = {
      type: 'https://auramarket.dev/errors/validation',
      title: 'Validation failed',
      status: 400,
      detail: 'One or more policy fields failed validation.',
      errors: {
        merchantId: ['Merchant ID is required.'],
        content: ['Content must not be empty.', 'Content contains blocked pattern.'],
      },
    };

    render(<ErrorBanner problem={problem} onDismiss={onDismiss} />);

    const alert = screen.getByRole('alert');
    expect(alert).toHaveTextContent('Validation failed');
    expect(alert).toHaveTextContent('400');
    expect(alert).toHaveTextContent('One or more policy fields failed validation.');
    expect(alert).toHaveTextContent('merchantId');
    expect(alert).toHaveTextContent('Merchant ID is required.');
    expect(alert).toHaveTextContent('content');
    expect(alert).toHaveTextContent('Content must not be empty.');
    expect(alert).toHaveTextContent('Content contains blocked pattern.');

    await user.click(screen.getByRole('button', { name: /Dismiss/i }));
    expect(onDismiss).toHaveBeenCalledTimes(1);
  });

  it('ComplianceConsole_RendersDiffAndAuditTrail_AndForwardsActionProblemDetailsToOnError', async () => {
    const user = userEvent.setup();
    const onError = vi.fn();

    const activeV1 = makeVersion({
      id: 'ver-1',
      versionNumber: 1,
      state: 'Active',
      content: 'Old return rule: 15 days.',
      author: 'merchant.alice',
      approvedBy: 'officer.ivanova',
      approvedAt: '2026-12-09T10:00:00Z',
      activatedAt: '2026-12-09T10:01:00Z',
    });
    const inReviewV2 = makeVersion({
      id: 'ver-2',
      versionNumber: 2,
      state: 'InReview',
      content: 'New return rule: 30 days.',
      author: 'merchant.alice',
    });
    const policy = makePolicy({
      versions: [activeV1, inReviewV2],
      auditEvents: [
        {
          id: 'aud-1',
          policyId: 'pol-1',
          versionId: 'ver-2',
          actor: 'merchant.alice',
          actorRole: 'Merchant',
          action: 'Submitted',
          fromState: 'Draft',
          toState: 'InReview',
          reason: 'Ready for compliance check',
          createdAt: '2026-12-10T11:00:00Z',
        },
      ],
    });

    const diff: DiffDto = {
      policyId: 'pol-1',
      candidateVersionId: 'ver-2',
      candidateVersionNumber: 2,
      activeVersionId: 'ver-1',
      activeVersionNumber: 1,
      lines: [
        { kind: 'Removed', text: 'Old return rule: 15 days.', oldLineNumber: 1, newLineNumber: null },
        { kind: 'Added', text: 'New return rule: 30 days.', oldLineNumber: null, newLineNumber: 1 },
      ],
    };

    const approveProblem = new ProblemDetailsError({
      type: 'https://auramarket.dev/errors/forbidden',
      title: 'Forbidden',
      status: 403,
      detail: 'Four-eyes violation: author cannot approve own version',
    });

    const client = createMockClient({
      listPolicies: vi.fn().mockResolvedValue([policy]),
      getPolicy: vi.fn().mockResolvedValue(policy),
      getVersionDiff: vi.fn().mockResolvedValue(diff),
      approveVersion: vi.fn().mockRejectedValue(approveProblem),
    });

    render(
      <ComplianceConsole
        client={client}
        actorContext={{ role: 'ComplianceOfficer', actor: 'merchant.alice' }}
        onError={onError}
      />
    );

    const diffRegion = await screen.findByRole('region', { name: /Policy Version Diff/i });
    expect(diffRegion).toHaveTextContent('Old return rule: 15 days.');
    expect(diffRegion).toHaveTextContent('New return rule: 30 days.');

    expect(screen.getByText('Submitted')).toBeInTheDocument();
    expect(screen.getByText('Ready for compliance check')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Approve$/i }));
    await waitFor(() => {
      expect(onError).toHaveBeenCalledWith(
        expect.objectContaining({
          title: 'Forbidden',
          status: 403,
          detail: 'Four-eyes violation: author cannot approve own version',
        })
      );
    });
  });

  it('ComplianceConsole_IgnoresStaleDetailResponse_WhenSwitchingPoliciesRapidly', async () => {
    const user = userEvent.setup();

    const policyA = makePolicy({
      id: 'pol-a',
      merchantId: 'm_alpha',
      versions: [
        makeVersion({
          id: 'ver-a',
          policyId: 'pol-a',
          state: 'InReview',
          content: 'Alpha policy body content',
        }),
      ],
    });
    const policyB = makePolicy({
      id: 'pol-b',
      merchantId: 'm_beta',
      versions: [
        makeVersion({
          id: 'ver-b',
          policyId: 'pol-b',
          state: 'InReview',
          content: 'Beta delayed policy body content',
        }),
      ],
    });
    const policyC = makePolicy({
      id: 'pol-c',
      merchantId: 'm_gamma',
      versions: [
        makeVersion({
          id: 'ver-c',
          policyId: 'pol-c',
          state: 'InReview',
          content: 'Gamma fast policy body content',
        }),
      ],
    });

    const deferredB = createDeferred<PolicyDto>();
    const deferredC = createDeferred<PolicyDto>();

    const getPolicy = vi.fn((policyId: string) => {
      if (policyId === 'pol-a') return Promise.resolve(policyA);
      if (policyId === 'pol-b') return deferredB.promise;
      if (policyId === 'pol-c') return deferredC.promise;
      return Promise.reject(new Error(`Unexpected policyId ${policyId}`));
    });
    const approveVersion = vi.fn().mockResolvedValue(
      makeVersion({ id: 'ver-c', policyId: 'pol-c', state: 'ApprovedIndexing' })
    );

    const client = createMockClient({
      listPolicies: vi.fn().mockResolvedValue([policyA, policyB, policyC]),
      getPolicy,
      approveVersion,
    });

    render(
      <ComplianceConsole
        client={client}
        actorContext={{ role: 'ComplianceOfficer', actor: 'officer.ivanova' }}
        onError={vi.fn()}
      />
    );

    expect(await screen.findByText('Alpha policy body content')).toBeInTheDocument();

    const policyList = screen.getByRole('complementary', { name: /Policies List/i });
    await user.click(within(policyList).getByRole('button', { name: /m_beta/i }));
    await user.click(within(policyList).getByRole('button', { name: /m_gamma/i }));

    await act(async () => {
      deferredC.resolve(policyC);
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText('Gamma fast policy body content')).toBeInTheDocument();

    await act(async () => {
      deferredB.resolve(policyB);
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText('Gamma fast policy body content')).toBeInTheDocument();
    expect(screen.queryByText('Beta delayed policy body content')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Approve$/i }));
    expect(approveVersion).toHaveBeenCalledWith('ver-c', '');
  });

  it('ComplianceConsole_IgnoresStaleFilterAndPollResponses_WhenMerchantFilterOrSelectionChanges', async () => {
    const techPolicy = makePolicy({
      id: 'pol-tech',
      merchantId: 'm_techzone',
      versions: [
        makeVersion({
          id: 'ver-tech',
          policyId: 'pol-tech',
          state: 'ApprovedIndexing',
          content: 'TechZone indexing policy content',
        }),
      ],
    });
    const homePolicy = makePolicy({
      id: 'pol-home',
      merchantId: 'm_homestyle',
      versions: [
        makeVersion({
          id: 'ver-home',
          policyId: 'pol-home',
          state: 'Active',
          content: 'HomeStyle active policy content',
        }),
      ],
    });

    const deferredTechFilter = createDeferred<PolicyDto[]>();
    const deferredHomeFilter = createDeferred<PolicyDto[]>();
    const deferredPoll = createDeferred<PolicyDto[]>();

    let initialUnfilteredDone = false;
    let pollInFlightUsed = false;

    const listPolicies = vi.fn((merchantId?: string) => {
      if (!merchantId) {
        if (!initialUnfilteredDone) {
          initialUnfilteredDone = true;
          return Promise.resolve([techPolicy, homePolicy]);
        }
        if (!pollInFlightUsed) {
          pollInFlightUsed = true;
          return deferredPoll.promise;
        }
        return Promise.resolve([techPolicy, homePolicy]);
      }
      if (merchantId === 'm_techzone') {
        return deferredTechFilter.promise;
      }
      if (merchantId === 'm_homestyle') {
        return deferredHomeFilter.promise;
      }
      return Promise.resolve([]);
    });

    const getPolicy = vi.fn((policyId: string) =>
      Promise.resolve(policyId === 'pol-home' ? homePolicy : techPolicy)
    );

    const client = createMockClient({ listPolicies, getPolicy });

    render(
      <ComplianceConsole
        client={client}
        actorContext={{ role: 'ComplianceOfficer', actor: 'officer.ivanova' }}
        onError={vi.fn()}
      />
    );

    expect(await screen.findByText('TechZone indexing policy content')).toBeInTheDocument();

    vi.useFakeTimers();

    // Trigger a 1s poll tick while unfiltered so deferredPoll is in flight.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1000);
    });

    const filterSelect = screen.getByLabelText(/Filter Policies by Merchant/i);
    fireEvent.change(filterSelect, { target: { value: 'm_techzone' } });
    fireEvent.change(filterSelect, { target: { value: 'm_homestyle' } });

    await act(async () => {
      deferredHomeFilter.resolve([homePolicy]);
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText('HomeStyle active policy content')).toBeInTheDocument();

    // Late resolution of both the superseded m_techzone filter and the earlier unfiltered poll tick
    // must NOT overwrite the active m_homestyle view.
    await act(async () => {
      deferredTechFilter.resolve([techPolicy]);
      deferredPoll.resolve([techPolicy, homePolicy]);
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(screen.getByText('HomeStyle active policy content')).toBeInTheDocument();
    expect(screen.queryByText('TechZone indexing policy content')).not.toBeInTheDocument();
    const policyList = screen.getByRole('complementary', { name: /Policies List/i });
    expect(within(policyList).getByText('Policies (1)')).toBeInTheDocument();
    expect(within(policyList).queryByText('m_techzone')).not.toBeInTheDocument();
  });

  it('App_PreservesAllMerchantsAndPoliciesInSupportQueryAndLeakCheckDemo_WhenComplianceConsoleIsFiltered', async () => {
    const user = userEvent.setup();

    const techPolicy = makePolicy({
      id: 'pol-tech',
      merchantId: 'm_techzone',
      policyType: 'Return',
      versions: [
        makeVersion({
          id: 'ver-tech',
          policyId: 'pol-tech',
          state: 'Draft',
          content: 'TechZone draft return window',
        }),
      ],
    });
    const homePolicy = makePolicy({
      id: 'pol-home',
      merchantId: 'm_homestyle',
      policyType: 'Return',
      versions: [
        makeVersion({
          id: 'ver-home',
          policyId: 'pol-home',
          state: 'Draft',
          content: 'HomeStyle draft return window',
        }),
      ],
    });
    const urbanPolicy = makePolicy({
      id: 'pol-urban',
      merchantId: 'm_urbanwear',
      policyType: 'Warranty',
      versions: [
        makeVersion({
          id: 'ver-urban',
          policyId: 'pol-urban',
          state: 'Active',
          content: 'UrbanWear active warranty',
        }),
      ],
    });

    const allPolicies = [techPolicy, homePolicy, urbanPolicy];

    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
      if (url === '/health') {
        return new Response(JSON.stringify({ status: 'ok', database: 'connected' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/merchants') {
        return new Response(JSON.stringify(['m_urbanwear']), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/policies') {
        return new Response(JSON.stringify(allPolicies), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/policies?merchantId=m_techzone') {
        return new Response(JSON.stringify([techPolicy]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.startsWith('/api/policies/') && url.endsWith('/diff')) {
        return new Response(JSON.stringify(makeDiff()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/policies/pol-tech') {
        return new Response(JSON.stringify(techPolicy), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/policies/pol-home') {
        return new Response(JSON.stringify(homePolicy), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/policies/pol-urban') {
        return new Response(JSON.stringify(urbanPolicy), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      return new Response(JSON.stringify({ title: 'Not found', status: 404 }), {
        status: 404,
        headers: { 'Content-Type': 'application/problem+json' },
      });
    });

    render(<App />);

    const policyList = screen.getByRole('complementary', { name: /Policies List/i });
    expect(await within(policyList).findByText('Policies (3)')).toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText(/Filter Policies by Merchant/i), 'm_techzone');
    expect(await within(policyList).findByText('Policies (1)')).toBeInTheDocument();

    await user.click(screen.getByRole('tab', { name: /Support Query/i }));
    const supportMerchantSelect = screen.getByLabelText(/Merchant Filter/i);
    expect(
      await within(supportMerchantSelect).findByRole('option', { name: 'm_urbanwear' })
    ).toBeInTheDocument();
    expect(
      within(supportMerchantSelect).queryByRole('option', { name: 'm_techzone' })
    ).not.toBeInTheDocument();
    expect(
      within(supportMerchantSelect).queryByRole('option', { name: 'm_homestyle' })
    ).not.toBeInTheDocument();

    await user.click(screen.getByRole('tab', { name: /Leak-Check Demo/i }));
    const demoPolicySelect = screen.getByLabelText(/Demo Policy/i);
    expect(within(demoPolicySelect).getByRole('option', { name: /m_techzone · Return/i })).toBeInTheDocument();
    expect(within(demoPolicySelect).getByRole('option', { name: /m_homestyle · Return/i })).toBeInTheDocument();
  });

  it('App_SupportQueryTabAsSupportAgent_CallsListActiveMerchantsNeverListPolicies_AndRefreshesOnActorChange', async () => {
    const user = userEvent.setup();
    const calls: Array<{ url: string; role: string | null; actor: string | null }> = [];
    let activeTabRequestsStarted = false;
    const callsOnSupportTab: string[] = [];

    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
      const headers = new Headers(init?.headers);
      calls.push({
        url,
        role: headers.get('X-Aura-Role'),
        actor: headers.get('X-Aura-Actor'),
      });
      if (activeTabRequestsStarted) {
        callsOnSupportTab.push(url);
      }

      if (url === '/health') {
        return new Response(JSON.stringify({ status: 'ok', database: 'connected' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/merchants') {
        return new Response(JSON.stringify(['m_techzone', 'm_urbanwear']), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.startsWith('/api/policies')) {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      return new Response(JSON.stringify({ title: 'Not found', status: 404 }), {
        status: 404,
        headers: { 'Content-Type': 'application/problem+json' },
      });
    });

    render(<App />);

    await waitFor(() => {
      expect(calls.some((c) => c.url === '/api/policies')).toBe(true);
    });

    activeTabRequestsStarted = true;

    await user.click(screen.getByRole('button', { name: /SupportAgent \(agent\.bob\)/i }));
    await user.click(screen.getByRole('tab', { name: /Support Query/i }));

    const supportMerchantSelect = screen.getByLabelText(/Merchant Filter/i);
    expect(
      await within(supportMerchantSelect).findByRole('option', { name: 'm_techzone' })
    ).toBeInTheDocument();
    expect(
      within(supportMerchantSelect).getByRole('option', { name: 'm_urbanwear' })
    ).toBeInTheDocument();

    expect(
      calls.some(
        (c) =>
          c.url === '/api/merchants' &&
          c.role === 'SupportAgent' &&
          c.actor === 'agent.bob'
      )
    ).toBe(true);

    // Changing actor on Support Query refreshes active merchants and never calls /api/policies
    const callsOnSupportBeforeActorChange = callsOnSupportTab.length;
    const actorInput = screen.getByLabelText(/Actor ID/i);
    fireEvent.change(actorInput, { target: { value: 'agent.carol' } });

    await waitFor(() => {
      expect(
        calls.some(
          (c) =>
            c.url === '/api/merchants' &&
            c.role === 'SupportAgent' &&
            c.actor === 'agent.carol'
        )
      ).toBe(true);
    });

    const supportTabUrls = callsOnSupportTab.slice(callsOnSupportBeforeActorChange);
    expect(supportTabUrls).toContain('/api/merchants');
    expect(callsOnSupportTab.filter((u) => u.startsWith('/api/policies'))).toHaveLength(0);
  });
});
