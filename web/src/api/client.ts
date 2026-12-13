import type {
  ActorContext,
  CreateDraftVersionRequest,
  CreatePolicyRequest,
  DiffDto,
  HealthResponse,
  PolicyDto,
  PolicyQueryRequest,
  PolicyQueryResponse,
  ProblemDetails,
  UpdateDraftRequest,
  VersionDto,
} from './types';

export class ProblemDetailsError extends Error {
  readonly problem: ProblemDetails;
  readonly status: number;

  constructor(problem: ProblemDetails, status?: number) {
    const resolvedStatus = status ?? problem.status;
    const message =
      problem.detail ||
      problem.title ||
      (resolvedStatus !== undefined
        ? `Request failed with status ${resolvedStatus}`
        : 'Request failed');
    super(message);
    this.name = 'ProblemDetailsError';
    this.status = resolvedStatus ?? 0;
    this.problem = {
      ...problem,
      ...(resolvedStatus !== undefined ? { status: resolvedStatus } : {}),
    };
  }
}

export function toProblemDetails(error: unknown): ProblemDetails {
  if (error instanceof ProblemDetailsError) {
    return error.problem;
  }

  if (error instanceof Error) {
    return {
      title: 'Request failed',
      detail: error.message,
    };
  }

  return {
    title: 'Request failed',
    detail: 'An unexpected error occurred.',
  };
}

export interface AuraApiClient {
  getHealth(): Promise<HealthResponse>;
  listActiveMerchants(actorOverride?: ActorContext): Promise<string[]>;
  listPolicies(merchantId?: string, actorOverride?: ActorContext): Promise<PolicyDto[]>;
  getPolicy(policyId: string, actorOverride?: ActorContext): Promise<PolicyDto>;
  getVersionDiff(policyId: string, versionId: string, actorOverride?: ActorContext): Promise<DiffDto>;
  createPolicy(request: CreatePolicyRequest, actorOverride?: ActorContext): Promise<VersionDto>;
  createDraftVersion(
    policyId: string,
    request: CreateDraftVersionRequest,
    actorOverride?: ActorContext
  ): Promise<VersionDto>;
  updateDraft(
    versionId: string,
    request: UpdateDraftRequest,
    actorOverride?: ActorContext
  ): Promise<VersionDto>;
  submitVersion(versionId: string, reason?: string, actorOverride?: ActorContext): Promise<VersionDto>;
  withdrawVersion(versionId: string, reason?: string, actorOverride?: ActorContext): Promise<VersionDto>;
  approveVersion(versionId: string, reason?: string, actorOverride?: ActorContext): Promise<VersionDto>;
  rejectVersion(versionId: string, reason?: string, actorOverride?: ActorContext): Promise<VersionDto>;
  revokeVersion(versionId: string, reason?: string, actorOverride?: ActorContext): Promise<VersionDto>;
  queryPolicies(request: PolicyQueryRequest, actorOverride?: ActorContext): Promise<PolicyQueryResponse>;
}

async function parseErrorResponse(response: Response): Promise<ProblemDetails> {
  const fallbackTitle = response.statusText || 'Request failed';
  let rawText = '';

  try {
    rawText = await response.text();
  } catch {
    return {
      title: fallbackTitle,
      status: response.status,
      detail: `HTTP ${response.status} error while reading response.`,
    };
  }

  if (rawText.trim().length > 0) {
    try {
      const parsed = JSON.parse(rawText) as ProblemDetails;
      if (parsed && typeof parsed === 'object') {
        return {
          type: parsed.type,
          title: parsed.title ?? fallbackTitle,
          status: parsed.status ?? response.status,
          detail: parsed.detail,
          errors: parsed.errors,
        };
      }
    } catch {
      // Non-JSON response body; fall back to plain text detail below.
    }
  }

  return {
    title: fallbackTitle,
    status: response.status,
    detail: rawText.trim() || `HTTP ${response.status} error.`,
  };
}

export function createApiClient(getActorContext: () => ActorContext): AuraApiClient {
  async function requestJson<T>(
    url: string,
    options: { method?: string; body?: unknown; includeActorHeaders?: boolean } = {},
    actorOverride?: ActorContext
  ): Promise<T> {
    const { method = 'GET', body, includeActorHeaders = true } = options;
    const headers = new Headers();

    if (includeActorHeaders) {
      const actorContext = actorOverride ?? getActorContext();
      headers.set('X-Aura-Role', actorContext.role);
      headers.set('X-Aura-Actor', actorContext.actor);
    }

    if (body !== undefined) {
      headers.set('Content-Type', 'application/json');
    }

    let response: Response;
    try {
      response = await fetch(url, {
        method,
        headers,
        body: body !== undefined ? JSON.stringify(body) : undefined,
      });
    } catch (err) {
      throw new ProblemDetailsError({
        title: 'Network error',
        detail: err instanceof Error ? err.message : 'Unable to reach AuraMarket API.',
      });
    }

    if (!response.ok) {
      const problem = await parseErrorResponse(response);
      throw new ProblemDetailsError(problem, response.status);
    }

    return (await response.json()) as T;
  }

  function postTransition(
    versionId: string,
    action: 'submit' | 'withdraw' | 'approve' | 'reject' | 'revoke',
    reason?: string,
    actorOverride?: ActorContext
  ): Promise<VersionDto> {
    const trimmedReason = reason?.trim();
    return requestJson<VersionDto>(
      `/api/versions/${encodeURIComponent(versionId)}/${action}`,
      {
        method: 'POST',
        body: trimmedReason ? { reason: trimmedReason } : {},
      },
      actorOverride
    );
  }

  return {
    getHealth() {
      return requestJson<HealthResponse>('/health', { includeActorHeaders: false });
    },

    listActiveMerchants(actorOverride?: ActorContext) {
      return requestJson<string[]>('/api/merchants', {}, actorOverride);
    },

    listPolicies(merchantId?: string, actorOverride?: ActorContext) {
      const trimmed = merchantId?.trim();
      const query = trimmed ? `?merchantId=${encodeURIComponent(trimmed)}` : '';
      return requestJson<PolicyDto[]>(`/api/policies${query}`, {}, actorOverride);
    },

    getPolicy(policyId: string, actorOverride?: ActorContext) {
      return requestJson<PolicyDto>(`/api/policies/${encodeURIComponent(policyId)}`, {}, actorOverride);
    },

    getVersionDiff(policyId: string, versionId: string, actorOverride?: ActorContext) {
      return requestJson<DiffDto>(
        `/api/policies/${encodeURIComponent(policyId)}/versions/${encodeURIComponent(versionId)}/diff`,
        {},
        actorOverride
      );
    },

    createPolicy(request: CreatePolicyRequest, actorOverride?: ActorContext) {
      return requestJson<VersionDto>(
        '/api/policies',
        { method: 'POST', body: request },
        actorOverride
      );
    },

    createDraftVersion(
      policyId: string,
      request: CreateDraftVersionRequest,
      actorOverride?: ActorContext
    ) {
      return requestJson<VersionDto>(
        `/api/policies/${encodeURIComponent(policyId)}/versions`,
        { method: 'POST', body: request },
        actorOverride
      );
    },

    updateDraft(versionId: string, request: UpdateDraftRequest, actorOverride?: ActorContext) {
      return requestJson<VersionDto>(
        `/api/versions/${encodeURIComponent(versionId)}`,
        { method: 'PUT', body: request },
        actorOverride
      );
    },

    submitVersion(versionId: string, reason?: string, actorOverride?: ActorContext) {
      return postTransition(versionId, 'submit', reason, actorOverride);
    },

    withdrawVersion(versionId: string, reason?: string, actorOverride?: ActorContext) {
      return postTransition(versionId, 'withdraw', reason, actorOverride);
    },

    approveVersion(versionId: string, reason?: string, actorOverride?: ActorContext) {
      return postTransition(versionId, 'approve', reason, actorOverride);
    },

    rejectVersion(versionId: string, reason?: string, actorOverride?: ActorContext) {
      return postTransition(versionId, 'reject', reason, actorOverride);
    },

    revokeVersion(versionId: string, reason?: string, actorOverride?: ActorContext) {
      return postTransition(versionId, 'revoke', reason, actorOverride);
    },

    queryPolicies(request: PolicyQueryRequest, actorOverride?: ActorContext) {
      return requestJson<PolicyQueryResponse>(
        '/api/query',
        {
          method: 'POST',
          body: {
            question: request.question,
            merchantId: request.merchantId?.trim() || null,
          },
        },
        actorOverride
      );
    },
  };
}
