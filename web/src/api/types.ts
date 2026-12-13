export type ActorRole = 'Merchant' | 'ComplianceOfficer' | 'SupportAgent';

export type PolicyType = 'Return' | 'Warranty' | 'Fulfillment';

export type PolicyState =
  | 'Draft'
  | 'InReview'
  | 'ApprovedIndexing'
  | 'Active'
  | 'Rejected'
  | 'Superseded'
  | 'Revoked'
  | 'Withdrawn'
  | 'IndexingFailed';

export type DiffLineKind = 'Unchanged' | 'Added' | 'Removed';

export interface ActorContext {
  role: ActorRole;
  actor: string;
}

export interface HealthResponse {
  status: string;
  database: string;
}

export interface VersionDto {
  id: string;
  policyId: string;
  versionNumber: number;
  state: PolicyState;
  content: string;
  author: string;
  approvedBy: string | null;
  createdAt: string;
  approvedAt: string | null;
  activatedAt: string | null;
  lastIndexingError: string | null;
  indexingAttempts: number;
}

export interface AuditEventDto {
  id: string;
  policyId: string | null;
  versionId: string | null;
  actor: string;
  actorRole: string;
  action: string;
  fromState: PolicyState | null;
  toState: PolicyState | null;
  reason: string | null;
  createdAt: string;
}

export interface PolicyDto {
  id: string;
  merchantId: string;
  policyType: PolicyType;
  createdAt: string;
  versions: VersionDto[];
  auditEvents: AuditEventDto[];
}

export interface DiffLineDto {
  kind: DiffLineKind;
  text: string;
  oldLineNumber: number | null;
  newLineNumber: number | null;
}

export interface DiffDto {
  policyId: string;
  candidateVersionId: string;
  candidateVersionNumber: number;
  activeVersionId: string | null;
  activeVersionNumber: number | null;
  lines: DiffLineDto[];
}

export interface CitationDto {
  ref: number;
  documentId: string;
  merchantId: string;
  policyType: PolicyType;
  versionId: string;
  versionNumber: number;
  approvedAt: string;
  approvedBy: string;
  excerpt: string;
}

export interface PolicyQueryRequest {
  question: string;
  merchantId?: string | null;
}

export interface PolicyQueryResponse {
  answer: string;
  citations: CitationDto[];
  retrievalSnapshotAt: string;
}

export interface CreatePolicyRequest {
  merchantId: string;
  policyType: PolicyType;
  content: string;
}

export interface CreateDraftVersionRequest {
  content: string;
}

export interface UpdateDraftRequest {
  content: string;
}

export interface ProblemDetails {
  type?: string;
  title?: string;
  status?: number;
  detail?: string;
  errors?: Record<string, string[]>;
}

export const ROLE_PRESETS: ReadonlyArray<ActorContext> = [
  { role: 'Merchant', actor: 'merchant.alice' },
  { role: 'ComplianceOfficer', actor: 'officer.ivanova' },
  { role: 'SupportAgent', actor: 'agent.bob' },
];
