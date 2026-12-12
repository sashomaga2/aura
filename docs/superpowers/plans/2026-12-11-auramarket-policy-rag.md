# AuraMarket Policy Management & RAG Query Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build AuraMarket — a governed merchant policy management and RAG query system where retrieval deterministically serves only the single currently approved, active version of each merchant policy, with defense-in-depth guards, hybrid Postgres search, and a React UI.

**Architecture:** Modular monolith in .NET 9 with strict project boundaries (`Governance`, `Ingestion`, `Retrieval`, `Infrastructure`, `Contracts`, `Api`) over a single PostgreSQL + pgvector database. Governance owns policy versions, state transitions, and the transactional outbox; Ingestion chunks, embeds, and activates versions atomically; Retrieval reads only the `active_policy_versions` SQL view (enforced by `NetArchTest`) and applies `ActiveVersionGuard`, deterministic citation/coverage verification, and LLM groundedness checking before failing closed.

**Tech Stack:** .NET 9 (ASP.NET Core, EF Core, Npgsql + Pgvector.EntityFrameworkCore), PostgreSQL 16 + pgvector (`pgvector/pgvector:pg16`), React + Vite + TypeScript, xUnit, NetArchTest.Rules, Testcontainers.PostgreSql, Docker Compose, GitHub Actions.

**Spec:** `docs/AuraMarket-Policy-RAG.md`

## Global Constraints

- **C1 / Runtime:** C# on **.NET 9 (`net9.0`)** (runs via local .NET 9 SDK or `mcr.microsoft.com/dotnet/sdk:9.0` container).
- **C2 / Module boundary:** `AuraMarket.Retrieval` MUST NEVER reference `AuraMarket.Governance` (enforced by `NetArchTest`). Retrieval reads only `policy_chunks JOIN active_policy_versions` (never `policy_versions`). `AuraMarket.Ingestion` routes activation and indexing-failure state transitions through `AuraMarket.Governance`'s `IVersionActivationPort` / `VersionStateMachine` inside the shared DB transaction (documented in `ADR-001`).
- **C3 / Store & providers:** Single PostgreSQL 16 + pgvector instance (Docker Compose locally, Testcontainers in integration tests). All providers (`IEmbeddingProvider`, `IChatProvider`, `IGroundednessJudge`, `IClock`) sit behind interfaces; default config runs offline with deterministic fakes/mocks (`DeterministicHashEmbeddingProvider`, `ExtractiveMockChatProvider`, deterministic `NumberDurationVerifier` + pass-through entailment fake for `IGroundednessJudge`). Real providers (Ollama `all-minilm` 384-dim embeddings, OpenAI-compatible chat, `Providers:Groundedness = "Llm"`) are enabled via config.
- **Embedding dimensions & relevance floor:** `Embedding:Dimensions` defaults to `384` (matching `vector(384)`, `DeterministicHashEmbeddingProvider`, and Ollama `all-minilm`); providers validate vector length before DB insert. `Retrieval:MinCosineSimilarity` defaults to `0.2` in the vector query/CTE so unrelated Active chunks are never returned (required for T5, T11, RF3).
- **Worker test control & test isolation:** `Worker:Enabled` defaults to `true`, set to `false` in `PostgresFixture` so integration tests drive `IndexingWorker.ProcessOneCycleAsync` deterministically. Every integration test generates a unique per-test `merchantId` so parallel xUnit classes never collide on shared seeded rows.
- **C4 / UI:** React + Vite + TypeScript under `web/` showing Compliance Console (timeline, diff, approve/reject/revoke, audit, live Indexing → Active), Support Query (merchant filter + citation cards), Role Switcher, and Leak-Check demo.
- **C5 / Citations:** Every answer includes ≥ 1 citation containing `ref`, `documentId`, `merchantId`, `policyType`, `versionId`, `versionNumber`, `approvedAt`, `approvedBy`, `excerpt`, plus response-level `retrievalSnapshotAt`.
- **C6 / Tests:** Automated xUnit unit + Testcontainers integration tests covering T1–T11, architecture rules, state machine transitions, concurrency, and re-indexing.
- **C7 / Docs:** `docs/adr/ADR-001.md` through `ADR-007.md` and final `README.md` with run/test steps, architecture diagram, ADR index, known failure modes, and AI usage notes.
- **C9–C13 / Governance invariants:**
  - Policy identity is `(merchant_id, policy_type)` where `policy_type ∈ {Return, Warranty, Fulfillment}` (Q1 default).
  - No effective-from future date; activation happens after approval + indexing (Q2 default).
  - Four-eyes rule enforced server-side: `approver != author` → `403 Forbidden` + audit log row (Q3 default, T10).
  - Revoking an Active version without replacement is allowed; queries then return `"No approved policy found"` (Q4 default, T4).
  - Drafts, InReview, Withdrawn, Rejected, and IndexingFailed versions are NEVER embedded (`0` rows in `policy_chunks`) (Q5 default, AURA-4 AC5).
  - Policies can never get stuck in `ux_policy_versions_one_in_progress`: merchants can withdraw a `Draft`/`InReview` version (`Withdrawn`), and `IndexingWorker` dead-letters permanently failing jobs after `MaxAttempts = 5` (`IndexingFailed`). Both free the slot.
  - Merchant filter on queries is optional; citations always include `merchantId` (Q6 default).
  - Content is immutable after submit (non-Draft edit → `409 Conflict`).
  - Content validation: non-empty, `<= 50_000` chars; query validation: non-empty, `<= 1_000` chars → `400 Bad Request` with `ProblemDetails` field errors.
  - DB unique partial indexes: `UNIQUE(merchant_id, policy_type) WHERE state = 'Active'` AND `UNIQUE(policy_id) WHERE state IN ('Draft', 'InReview', 'Approved')`.
  - DB-generated `now()` timestamps: `approved_at` is set **only** on approval (Task 3), `activated_at` is set **only** on activation (Task 4), and audit timestamps use DB `now()`.
  - Activation ordering: Postgres partial unique indexes are non-deferrable, so activation runs explicit SQL in fixed order inside one transaction: `Superseded` on old Active **before** `Active` on new version.
  - Fail-closed fallback message is exact: `"No approved policy found"` with empty `citations: []`.
- **Hybrid search ordering:** Vector-only retrieval and isolation tests (T1–T7) MUST pass before Hybrid Search (`tsvector` + `ts_rank` + RRF, Task 8) is added.
- **Auth simulation:** Simulated via `X-Aura-Role` (`Merchant`, `ComplianceOfficer`, `SupportAgent`) and `X-Aura-Actor` headers, enforced server-side on every endpoint (headers are trust-boundary inputs and can be spoofed in demo mode — documented under Known Limitations).

## Review Focus

- **RF1 — Excerpt whitespace & number boundary matching:** Excerpts with newlines/multiple spaces must match normalized chunk text, while `"30 days"` must NOT match `"300 days"` or `"130 days"` (word-boundary exact number/duration matching) → pinned in **Task 5**.
- **RF2 — Missing or unauthorized role headers:** Requests without `X-Aura-Role`/`X-Aura-Actor` or with the wrong role (e.g. `Merchant` calling Approve/Revoke/Reindex, `SupportAgent` editing drafts) must fail with `401`/`403` `ProblemDetails`, never default to an elevated role → pinned in **Task 3**.
- **RF3 — Cross-merchant isolation when scoped to a merchant with no Active policy:** If Merchant A has only a Draft/Revoked policy and Merchant B has an Active policy, querying with `merchantId = A` must return `"No approved policy found"`, never Merchant B's chunks → pinned in **Task 6**.
- **RF4 — Duplicate or partial outbox redelivery:** If `IndexingWorker` crashes after inserting some chunks or receives a duplicate `VersionApproved` outbox row for an already-`Active` version, retry must be idempotent (no duplicate `(version_id, chunk_no)`, no self-superseding) → pinned in **Task 4**.
- **RF5 — Hostile/punctuation FTS queries in Hybrid Search:** Queries containing punctuation, quotes, boolean operators, or hyphenated RMA codes (`"RMA-402"`, `"return? (30 days)!"`, `"'''"`) must not raise Postgres `tsquery` syntax errors and must remain strictly filtered to `Active` versions → pinned in **Task 8**.

---

## File Structure

```text
AuraMarket.sln
docker-compose.yml
.github/workflows/ci.yml
src/
  AuraMarket.Contracts/
    AuraMarket.Contracts.csproj
    Enums.cs                              # PolicyType, PolicyState, ActorRole
    GovernanceDtos.cs                     # CreatePolicyRequest, DraftRequests, DecisionRequest, PolicyDto, VersionDto, DiffDto, AuditEventDto
    QueryDtos.cs                          # PolicyQueryRequest, PolicyQueryResponse, CitationDto
    ProblemDetailsConstants.cs            # Error type URIs & fallback message constant
  AuraMarket.Governance/
    AuraMarket.Governance.csproj
    Entities/Policy.cs                    # Aggregate root: Id, MerchantId, PolicyType, Versions
    Entities/PolicyVersion.cs             # Id, PolicyId, VersionNumber, State, Content, Author, ApprovedBy, ApprovedAt, ActivatedAt, RowVersion(xmin)
    Entities/PolicyAuditEvent.cs          # Append-only audit row
    StateMachine/VersionStateMachine.cs   # Pure transition validator & transition rules
    Abstractions/IGovernanceRepository.cs # Persistence + outbox enqueue contract
    Abstractions/IVersionActivationPort.cs# State-machine-validated activation & failure transitions for Ingestion
    Abstractions/IClock.cs                # Injectable clock for deterministic tests
    Services/PolicyGovernanceService.cs   # Create/edit/withdraw/submit/approve/reject/revoke + four-eyes + validation
    Services/PolicyDiffService.cs         # Line-based diff against Active version
  AuraMarket.Ingestion/
    AuraMarket.Ingestion.csproj
    Entities/PolicyChunk.cs               # Id, VersionId, ChunkNo, Content, Embedding (Vector)
    Entities/OutboxMessage.cs             # Id, EventType, PayloadJson, VersionId, Attempts, LockedUntil, NextAttemptAt, ProcessedAt, LastError
    Abstractions/IPolicyChunker.cs
    Abstractions/IEmbeddingProvider.cs
    Abstractions/IIngestionRepository.cs
    Chunking/MarkdownPolicyChunker.cs     # Deterministic paragraph/heading-aware chunker
    Embedding/DeterministicHashEmbeddingProvider.cs  # Offline 384-dim hashing embedder
    Embedding/OllamaEmbeddingProvider.cs  # Optional HTTP Ollama all-minilm (384-dim) provider
    Workers/IndexingWorker.cs             # BackgroundService polling outbox with backoff + idempotent activation
    Services/ReindexService.cs            # Active-only per-version transactional re-indexing
  AuraMarket.Retrieval/
    AuraMarket.Retrieval.csproj           # MUST NOT reference AuraMarket.Governance
    Models/ActivePolicyVersionView.cs     # Read-only projection mapped to SQL view active_policy_versions
    Models/RetrievedChunk.cs              # Chunk + version metadata returned from SQL
    Models/ChatDraft.cs                   # Answer + draft citations from IChatProvider
    Abstractions/IRetrievalRepository.cs
    Abstractions/IChatProvider.cs
    Abstractions/IGroundednessJudge.cs
    Guards/ActiveVersionGuard.cs          # Re-validates candidate chunks against active_policy_versions
    Verification/CitationVerifier.cs      # Deterministic ref match + normalized verbatim excerpt + sentence coverage
    Verification/NumberDurationVerifier.cs# Word-boundary exact match for numbers, durations, currency amounts
    Providers/ExtractiveMockChatProvider.cs
    Providers/OpenAiCompatibleChatProvider.cs
    Providers/LlmGroundednessJudge.cs     # LLM entailment prompt + NumberDurationVerifier
    Services/AnswerComposer.cs            # Runs CitationVerifier -> Coverage -> Groundedness -> fail closed
    Services/PolicyQueryService.cs        # Validates query -> retrieves -> guards -> composes
  AuraMarket.Infrastructure/
    AuraMarket.Infrastructure.csproj
    Persistence/AuraMarketDbContext.cs    # Tables, partial unique indexes, xmin concurrency, active_policy_versions view, tsvector
    Persistence/Migrations/               # EF Core migrations (initial schema + FTS migration in Task 8)
    Persistence/GovernanceRepository.cs
    Persistence/IngestionRepository.cs
    Persistence/RetrievalRepository.cs    # Vector SQL in Task 6; Hybrid FTS+RRF SQL added in Task 8
    Persistence/SeedData.cs               # Idempotent seed: 3 merchants x 3 policy types (Active + Draft + Superseded)
    Time/SystemClock.cs
    DependencyInjection.cs                # Service registration + provider config switching
  AuraMarket.Api/
    AuraMarket.Api.csproj
    Dockerfile
    Program.cs                            # DI, migrations+seed on startup, OpenAPI, ProblemDetails, /health
    Middleware/ActorContextMiddleware.cs  # Parses & enforces X-Aura-Role + X-Aura-Actor
    Middleware/ExceptionMappingMiddleware.cs # Maps domain/conflict/forbidden/validation exceptions -> RFC 7807 ProblemDetails
    Endpoints/GovernanceEndpoints.cs
    Endpoints/QueryEndpoints.cs
    Endpoints/AdminEndpoints.cs           # POST /api/admin/reindex
web/
  package.json
  vite.config.ts
  Dockerfile
  src/
    api/client.ts                         # Typed fetch wrapper attaching X-Aura-Role/X-Aura-Actor + parsing ProblemDetails
    api/types.ts                          # TS types matching AuraMarket.Contracts
    components/RoleSwitcher.tsx
    components/ComplianceConsole.tsx      # Policy list, version timeline, diff viewer, Approve/Reject/Revoke, live Indexing poll, audit log
    components/SupportQuery.tsx           # Question form, merchant filter, answer + clickable citation cards
    components/LeakCheckDemo.tsx          # One-click draft-leak verification before & after approval
    components/ErrorBanner.tsx            # Readable ProblemDetails title + detail + field errors
    App.tsx
    main.tsx
tests/
  AuraMarket.Governance.Tests/
    AuraMarket.Governance.Tests.csproj
    ArchitectureTests.cs                  # NetArchTest: Retrieval never depends on Governance
    VersionStateMachineTests.cs           # Table-driven all legal & illegal transitions
    PolicyGovernanceServiceTests.cs       # Validation, immutability, four-eyes (T10), diff
  AuraMarket.Retrieval.Tests/
    AuraMarket.Retrieval.Tests.csproj
    ActiveVersionGuardTests.cs
    CitationVerifierTests.cs              # T9, T9a, T9b, RF1 whitespace normalization
    GroundednessAndComposerTests.cs       # T9c, T9d, RF1 number word-boundaries, fail-closed
  AuraMarket.IntegrationTests/
    AuraMarket.IntegrationTests.csproj
    PostgresFixture.cs                    # Testcontainers pgvector/pgvector:pg16 + WebApplicationFactory
    GovernanceApiTests.cs                 # AC1-AC7, T7a/T7b, RF2 auth/role headers
    IngestionWorkerTests.cs               # AURA-4 AC1-AC5, RF4 crash/duplicate idempotency
    IsolationIntegrationTests.cs          # T1-T6, RF3 cross-merchant isolation
    ReindexIntegrationTests.cs            # T8 concurrent re-index without leaks or partial chunks
    HybridSearchIntegrationTests.cs       # T11 exact RMA match + Draft non-leak, RF5 hostile FTS queries
docs/adr/
  ADR-001.md … ADR-007.md
```

---

### Task 1: Solution Skeleton, Contracts, DB Schema, Seed Data, Docker Compose & CI (AURA-2)

**Files:**
- Create: `AuraMarket.sln`, all 6 `src/AuraMarket.*/*.csproj`, all 3 `tests/AuraMarket.*.Tests/*.csproj`
- Create: `src/AuraMarket.Contracts/Enums.cs`, `GovernanceDtos.cs`, `QueryDtos.cs`, `ProblemDetailsConstants.cs`
- Create: `src/AuraMarket.Infrastructure/Persistence/AuraMarketDbContext.cs`, initial EF Core migration, `SeedData.cs`, `Time/SystemClock.cs`, `DependencyInjection.cs`
- Create: `src/AuraMarket.Api/Program.cs`, `src/AuraMarket.Api/Dockerfile`
- Create: `web/` minimal Vite + React + TypeScript scaffold + `web/Dockerfile`
- Create: `docker-compose.yml`, `.github/workflows/ci.yml`
- Test: `tests/AuraMarket.IntegrationTests/PostgresFixture.cs`, `tests/AuraMarket.IntegrationTests/SmokeTests.cs`

**Interfaces:**
- Produces:
  - `PolicyType { Return, Warranty, Fulfillment }`
  - `PolicyState { Draft, InReview, ApprovedIndexing, Active, Rejected, Superseded, Revoked, Withdrawn, IndexingFailed }` (DB string values: `'Draft'`, `'InReview'`, `'Approved'`, `'Active'`, `'Rejected'`, `'Superseded'`, `'Revoked'`, `'Withdrawn'`, `'Failed'`)
  - `ActorRole { Merchant, ComplianceOfficer, SupportAgent }`
  - `ProblemDetailsConstants.NoApprovedPolicyAnswer = "No approved policy found"`
  - `PolicyQueryRequest(string Question, string? MerchantId)`
  - `PolicyQueryResponse(string Answer, IReadOnlyList<CitationDto> Citations, DateTimeOffset RetrievalSnapshotAt)`
  - `CitationDto(int Ref, Guid DocumentId, string MerchantId, PolicyType PolicyType, Guid VersionId, int VersionNumber, DateTimeOffset ApprovedAt, string ApprovedBy, string Excerpt)`
  - Postgres schema: `policies`, `policy_versions` (with `xmin` concurrency token, `approved_at`, `activated_at`, unique partial indexes `ux_policy_versions_one_active` on `(merchant_id, policy_type) WHERE state = 'Active'` and `ux_policy_versions_one_in_progress` on `(policy_id) WHERE state IN ('Draft','InReview','Approved')`), `policy_audit_events`, `policy_chunks` (`UNIQUE(version_id, chunk_no)`, `vector(384)` column matching `Embedding:Dimensions = 384`), `outbox_messages` (with `locked_until` lease column), and SQL view `active_policy_versions`.
  - `PostgresFixture : IAsyncLifetime` exposing `HttpClient` + `IServiceScopeFactory` backed by `pgvector/pgvector:pg16`, configured with `Worker:Enabled = false` so tests control `IndexingWorker` deterministically.

- [ ] **Step 1: Scaffold the .NET 9 solution, projects, and `AuraMarket.Contracts`**
  Create `AuraMarket.sln` and all 9 `.csproj` files targeting `net9.0`. Enforce project references so `AuraMarket.Retrieval` references ONLY `AuraMarket.Contracts` (never `AuraMarket.Governance`). Add `Enums.cs`, `GovernanceDtos.cs`, `QueryDtos.cs`, and `ProblemDetailsConstants.cs`.

- [ ] **Step 2: Write the failing smoke integration test**
  In `tests/AuraMarket.IntegrationTests/SmokeTests.cs` (scoped to the 3 seeded merchants so parallel test classes creating extra merchants cannot break counts):
  ```csharp
  private static readonly string[] SeededMerchants = ["m_techzone", "m_homestyle", "m_urbanwear"];

  [Fact]
  public async Task HealthEndpoint_Returns200_AndDatabaseHasSeededPoliciesAndIndexes()
  {
      var res = await _client.GetAsync("/health");
      Assert.Equal(HttpStatusCode.OK, res.StatusCode);

      var policies = await _fixture.CountPoliciesForMerchantsAsync(SeededMerchants);
      Assert.Equal(9, policies); // 3 seeded merchants x 3 policy types

      var activeCount = await _fixture.CountVersionsByStateForMerchantsAsync(SeededMerchants, "Active");
      var draftCount = await _fixture.CountVersionsByStateForMerchantsAsync(SeededMerchants, "Draft");
      var supersededCount = await _fixture.CountVersionsByStateForMerchantsAsync(SeededMerchants, "Superseded");
      Assert.Equal(9, activeCount);
      Assert.True(draftCount >= 3);
      Assert.True(supersededCount >= 3);
  }
  ```

- [ ] **Step 3: Run smoke test to verify it fails**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter HealthEndpoint_Returns200`
  Expected: FAIL (missing `AuraMarketDbContext`, `Program.cs`, and `/health`).

- [ ] **Step 4: Implement `AuraMarketDbContext`, EF migration, `SeedData`, `Program.cs`, `docker-compose.yml`, minimal `web/`, and `.github/workflows/ci.yml`**
  - Enable `CREATE EXTENSION IF NOT EXISTS vector;` in migration.
  - Create both partial unique indexes (`ux_policy_versions_one_active`, `ux_policy_versions_one_in_progress`) and `CREATE OR REPLACE VIEW active_policy_versions AS SELECT p.id AS policy_id, p.merchant_id, p.policy_type, v.id AS version_id, v.version_number, v.approved_at, v.approved_by FROM policy_versions v JOIN policies p ON p.id = v.policy_id WHERE v.state = 'Active';`.
  - Seed 3 merchants (`m_techzone`, `m_homestyle`, `m_urbanwear`) × 3 policy types (`Return`, `Warranty`, `Fulfillment`), each with an `Active` version (with indexed chunks), at least 3 `Draft` versions containing distinct draft-only phrases (e.g. `"60-day VIP promotional return"`), and at least 3 `Superseded` versions.
  - Expose `GET /health` checking Postgres connectivity, `docker-compose.yml` (`postgres`, `api`, `web`), and CI workflow running `dotnet test` + `npm run build`.

- [ ] **Step 5: Run smoke test and Docker Compose verification**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter HealthEndpoint_Returns200`
  Expected: PASS (1 passed).
  Run: `docker compose config`
  Expected: Exit 0 with valid `postgres`, `api`, `web` service definitions.

- [ ] **Step 6: Commit**
  ```bash
  git add AuraMarket.sln src/ tests/ web/ docker-compose.yml .github/
  git commit -m "feat(AURA-2): scaffold solution, pgvector schema, seed data, Docker Compose and CI"
  ```

---

### Task 2: Governance Domain, State Machine, Architecture Boundary & Unit Tests (AURA-3)

**Files:**
- Create: `src/AuraMarket.Governance/Entities/Policy.cs`, `PolicyVersion.cs`, `PolicyAuditEvent.cs`
- Create: `src/AuraMarket.Governance/StateMachine/VersionStateMachine.cs`
- Create: `src/AuraMarket.Governance/Abstractions/IGovernanceRepository.cs`, `IClock.cs`
- Create: `src/AuraMarket.Governance/Exceptions/GovernanceExceptions.cs` (`ValidationException`, `ConflictException`, `ForbiddenException`, `NotFoundException`)
- Create: `src/AuraMarket.Governance/Services/PolicyGovernanceService.cs`, `PolicyDiffService.cs`
- Test: `tests/AuraMarket.Governance.Tests/ArchitectureTests.cs`, `VersionStateMachineTests.cs`, `PolicyGovernanceServiceTests.cs`

**Interfaces:**
- Consumes: `PolicyType`, `PolicyState`, `ActorRole` from `AuraMarket.Contracts`.
- Produces:
  - `VersionStateMachine.CanTransition(PolicyState from, PolicyState to) -> bool`
  - `VersionStateMachine.EnsureTransition(PolicyState from, PolicyState to)` (throws `ConflictException` with explicit transition explanation)
  - `PolicyGovernanceService`:
    - `CreatePolicyAsync(string merchantId, PolicyType type, string content, string actor, CancellationToken ct) -> Task<PolicyVersion>`
    - `CreateDraftVersionAsync(Guid policyId, string content, string actor, CancellationToken ct) -> Task<PolicyVersion>`
    - `UpdateDraftContentAsync(Guid versionId, string content, string actor, CancellationToken ct) -> Task<PolicyVersion>`
    - `WithdrawAsync(Guid versionId, string actor, string? reason, CancellationToken ct) -> Task<PolicyVersion>` (`Draft` or `InReview` -> `Withdrawn`, frees `ux_policy_versions_one_in_progress`)
    - `SubmitForReviewAsync(Guid versionId, string actor, string? reason, CancellationToken ct) -> Task<PolicyVersion>`
    - `ApproveAsync(Guid versionId, string actor, string? reason, CancellationToken ct) -> Task<PolicyVersion>`
    - `RejectAsync(Guid versionId, string actor, string? reason, CancellationToken ct) -> Task<PolicyVersion>`
    - `RevokeAsync(Guid versionId, string actor, string? reason, CancellationToken ct) -> Task<PolicyVersion>`
  - `PolicyDiffService.ComputeUnifiedDiff(string? activeContent, string candidateContent) -> IReadOnlyList<DiffLineDto>`

- [ ] **Step 1: Write failing unit & architecture tests**
  - `ArchitectureTests.Retrieval_MustNotDependOn_Governance`: asserts `Types.InAssembly(typeof(RetrievalMarker).Assembly).ShouldNot().HaveDependencyOn("AuraMarket.Governance").GetResult().IsSuccessful == true`.
  - `VersionStateMachineTests`: `[Theory]` covering all legal transitions (`Draft->InReview`, `Draft->Withdrawn`, `InReview->Withdrawn`, `InReview->ApprovedIndexing`, `InReview->Rejected`, `ApprovedIndexing->Active`, `ApprovedIndexing->IndexingFailed`, `Active->Superseded`, `Active->Revoked`) and illegal transitions (`Draft->Active`, `Rejected->ApprovedIndexing`, `Withdrawn->InReview`, `IndexingFailed->Active`, `Superseded->Active`, `Revoked->Active`, `Draft->Revoked`, etc.) asserting `ConflictException`.
  - `PolicyGovernanceServiceTests`:
    - `UpdateDraftContent_WhenNotDraft_ThrowsConflict` (AC2)
    - `Approve_WhenApproverEqualsAuthor_ThrowsForbidden_AndWritesAuditRow` (AC4, T10)
    - `CreateDraft_WhenContentEmptyOrOver50000Chars_ThrowsValidation` (AC7: `""`, `"   "`, `new string('a', 50_001)`)
    - `EveryTransition_AppendsAuditEvent_WithActorFromToAndReason` (AC6)

- [ ] **Step 2: Run governance unit tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.Governance.Tests`
  Expected: FAIL (compile error — types not yet implemented).

- [ ] **Step 3: Implement `VersionStateMachine`, domain entities, `PolicyGovernanceService`, and `PolicyDiffService`**
  - `ApproveAsync` enforces `if (string.Equals(version.Author, actor, StringComparison.OrdinalIgnoreCase))`: records a denied audit event (`from: InReview, to: InReview, reason: "Four-eyes violation: author cannot approve own version"`) and throws `ForbiddenException` (T10).
  - On valid approval: sets state = `ApprovedIndexing`, records `ApprovedBy = actor`, appends audit row, and atomically enqueues outbox event `VersionApproved` via `IGovernanceRepository`.
  - Input validation enforces `content` non-whitespace, `content.Length <= 50_000`, valid `PolicyType`, non-empty `merchantId`.

- [ ] **Step 4: Run governance unit tests to verify they pass**
  Run: `dotnet test tests/AuraMarket.Governance.Tests`
  Expected: PASS (all unit + architecture tests green).

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Governance/ tests/AuraMarket.Governance.Tests/
  git commit -m "feat(AURA-3): add governance state machine, four-eyes service and NetArchTest boundary"
  ```

---

### Task 3: Governance Persistence, Concurrency Enforcement & API Endpoints (AURA-3 + RF2)

**Files:**
- Create: `src/AuraMarket.Infrastructure/Persistence/GovernanceRepository.cs`
- Create: `src/AuraMarket.Api/Middleware/ActorContextMiddleware.cs`, `ExceptionMappingMiddleware.cs`
- Create: `src/AuraMarket.Api/Endpoints/GovernanceEndpoints.cs`
- Modify: `src/AuraMarket.Api/Program.cs`
- Test: `tests/AuraMarket.IntegrationTests/GovernanceApiTests.cs`

**Interfaces:**
- Consumes: `PolicyGovernanceService`, `PolicyDiffService`, `IGovernanceRepository` from Task 2.
- Produces HTTP API:
  - `GET /api/policies` (list policies + version summaries)
  - `GET /api/policies/{policyId}` (policy + full version timeline + audit trail)
  - `GET /api/policies/{policyId}/versions/{versionId}/diff` (diff vs current Active version)
  - `POST /api/policies` (`Merchant`)
  - `POST /api/policies/{policyId}/versions` (`Merchant`)
  - `PUT /api/versions/{versionId}` (`Merchant`)
  - `POST /api/versions/{versionId}/submit` (`Merchant`)
  - `POST /api/versions/{versionId}/withdraw` (`Merchant` — `Draft` or `InReview` → `Withdrawn`)
  - `POST /api/versions/{versionId}/approve` (`ComplianceOfficer`)
  - `POST /api/versions/{versionId}/reject` (`ComplianceOfficer`)
  - `POST /api/versions/{versionId}/revoke` (`ComplianceOfficer`)
- Produces HTTP error mapping: `ValidationException -> 400`, `NotFoundException -> 404`, `ForbiddenException -> 403`, `ConflictException` / Postgres `23505` unique violation / `DbUpdateConcurrencyException` -> `409 Conflict`, all serialized as RFC 7807 `ProblemDetails`.

- [ ] **Step 1: Write failing Governance API integration tests (AC1–AC7, T7a, T7b, T10, RF2)**
  In `tests/AuraMarket.IntegrationTests/GovernanceApiTests.cs` (each test creates its own unique `$"m_{Guid.NewGuid():N}"` merchant):
  - `CreateDraft_WhenDraftAlreadyExists_Returns409ProblemDetails` (AC1)
  - `WithdrawDraftOrInReview_FreesSlot_AllowingNewDraft` (verifies `Draft`/`InReview` -> `Withdrawn` unblocks `ux_policy_versions_one_in_progress`)
  - `EditNonDraftVersion_Returns409ProblemDetails` (AC2)
  - `IllegalTransition_Returns409WithProblemDetailsExplanation` (AC3)
  - `ApproveOwnVersion_Returns403_AndLogsDeniedAudit` (AC4, T10)
  - `T7a_ConcurrentOrSecondInProgressVersion_Returns409FromUniqueIndex` (AC1, AC5: creating or submitting v3 while v2 is `InReview`/`Approved` returns `409 Conflict` enforced by `ux_policy_versions_one_in_progress`)
  - `T7b_ConcurrentApprovals_OnSameVersion_ExactlyOne200_AndOne409FromXmin` (AC5: two compliance officers approve the same `InReview` v2 concurrently → exactly 1×`200`, 1×`409` from `xmin`, and DB holds 1 `Approved`/`Active` row)
  - `InvalidInput_Returns400WithFieldErrors` (AC7: empty content, 50,001 chars, unknown policyType)
  - `MissingOrWrongRoleHeaders_Returns401Or403ProblemDetails` (**RF2**: no `X-Aura-Role` → 401; `Merchant` calling `/approve` or `/revoke` → 403; `SupportAgent` calling `POST /api/policies` → 403)

- [ ] **Step 2: Run governance API integration tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter GovernanceApiTests`
  Expected: FAIL (404 endpoints not mapped).

- [ ] **Step 3: Implement `GovernanceRepository`, `ActorContextMiddleware`, `ExceptionMappingMiddleware`, and `GovernanceEndpoints`**
  - Translate Npgsql `PostgresException` with `SqlState == "23505"` (both `ux_policy_versions_one_in_progress` and `ux_policy_versions_one_active`) and `DbUpdateConcurrencyException` (`xmin` conflict) into `ConflictException` with human-readable ProblemDetails `detail`.
  - Set `approved_at = now()` **only** at approval (here in Governance) and audit `created_at = now()` using DB `now()`. (`activated_at` is set later in Task 4.)

- [ ] **Step 4: Run governance API integration tests to verify they pass**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter GovernanceApiTests`
  Expected: PASS (all Governance API tests green).

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Infrastructure/Persistence/GovernanceRepository.cs src/AuraMarket.Api/ tests/AuraMarket.IntegrationTests/GovernanceApiTests.cs
  git commit -m "feat(AURA-3): add governance repository, role enforcement, ProblemDetails and API endpoints"
  ```

---

### Task 4: Ingestion Chunker, Embedder, Outbox & Idempotent `IndexingWorker` (AURA-4 + RF4)

**Files:**
- Create: `src/AuraMarket.Ingestion/Entities/PolicyChunk.cs`, `OutboxMessage.cs`
- Create: `src/AuraMarket.Ingestion/Abstractions/IPolicyChunker.cs`, `IEmbeddingProvider.cs`, `IIngestionRepository.cs`
- Create: `src/AuraMarket.Ingestion/Chunking/MarkdownPolicyChunker.cs`
- Create: `src/AuraMarket.Ingestion/Embedding/DeterministicHashEmbeddingProvider.cs`, `OllamaEmbeddingProvider.cs`
- Create: `src/AuraMarket.Ingestion/Workers/IndexingWorker.cs`
- Create: `src/AuraMarket.Infrastructure/Persistence/IngestionRepository.cs`
- Modify: `src/AuraMarket.Infrastructure/DependencyInjection.cs`
- Test: `tests/AuraMarket.IntegrationTests/IngestionWorkerTests.cs`

**Interfaces:**
- Consumes: `outbox_messages` rows (`EventType = "VersionApproved"`) enqueued by `GovernanceRepository` in Task 3.
- Produces:
  - `IPolicyChunker.Chunk(string markdownContent) -> IReadOnlyList<ChunkSlice>` where `ChunkSlice(int ChunkNo, string Content)` (max ~600 chars per chunk, deterministic paragraph split).
  - `IEmbeddingProvider.EmbedAsync(string text, CancellationToken ct) -> Task<float[]>` (384-dim L2-normalized deterministic bag-of-word-hashes by default; Ollama `all-minilm` 384-dim optional via config `Providers:Embedding = "Ollama"`). Validates returned vector length equals `Embedding:Dimensions` (`384`).
  - `IIngestionRepository`:
    - `ClaimNextOutboxBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct)` — short transaction using `FOR UPDATE SKIP LOCKED` to set `locked_until = now() + @lease`, then releases DB lock before external embedding calls.
    - `ReplaceChunksAndActivateTransactionAsync(Guid versionId, Guid outboxId, IReadOnlyList<PolicyChunk> chunks, CancellationToken ct)` — **single** atomic DB transaction (validated via `IVersionActivationPort` / `VersionStateMachine`):
      1. If version is already `Active`, just mark outbox `processed_at = now()` (idempotent).
      2. Verify `approved_at IS NOT NULL`, then `DELETE` any stale chunks for `versionId` and `INSERT` all pre-embedded chunks.
      3. Run `UPDATE policy_versions SET state = 'Superseded' WHERE policy_id = @policyId AND state = 'Active'` **before** `UPDATE policy_versions SET state = 'Active', activated_at = now() WHERE id = @versionId AND state = 'Approved'` (non-deferrable partial unique index requires `Superseded` first), append Governance audit rows, and mark outbox `processed_at = now()`.
    - `MarkOutboxFailedOrDeadLetterAsync(Guid outboxId, Guid versionId, string error, TimeSpan backoff, int maxAttempts, CancellationToken ct)` (clears `locked_until`, increments `attempts`; if `attempts >= maxAttempts`, transitions `ApprovedIndexing -> IndexingFailed` via `VersionStateMachine`, appends audit row, marks outbox processed, and frees the in-progress slot with 0 chunks).
  - `IndexingWorker.ProcessOneCycleAsync(CancellationToken ct) -> Task<int>` (callable directly in tests; `ExecuteAsync` respects `Worker:Enabled`).

- [ ] **Step 1: Write failing Ingestion integration tests (AURA-4 AC1–AC5, RF4)**
  In `tests/AuraMarket.IntegrationTests/IngestionWorkerTests.cs` (each test uses a unique per-test `merchantId` and drives `ProcessOneCycleAsync` with `Worker:Enabled = false`):
  - `ApprovedVersion_IsNotActive_UntilWorkerCompletesIndexing` (AC1, AC2: before `ProcessOneCycleAsync` runs, previous version stays Active and `policy_chunks` has 0 rows for new version)
  - `Activation_SupersedesPreviousActive_InSameTransaction_SetsActivatedAt_AndPreservesApprovedAt` (AC4: verifies `approved_at < activated_at` or `approved_at` equals approval timestamp, never overwritten at activation)
  - `DraftInReviewAndRejected_HaveZeroRowsInPolicyChunks` (AC5)
  - `WorkerCrashMidIndexing_AndDuplicateOutboxDelivery_CompletesIdempotentlyWithoutPartialOrDuplicateChunks` (AC3, **RF4**: inject a failing embedder on chunk #2, run cycle → version remains `ApprovedIndexing`, `policy_chunks` has **0** rows for v2, previous stays `Active`; swap to healthy embedder, run cycle → all chunks inserted + activated atomically in one Tx; re-insert duplicate `VersionApproved` outbox row for the now-`Active` version → no error, version stays `Active`, never self-superseded)
  - `ExceedingMaxRetries_TransitionsToIndexingFailed_AndFreesPolicySlot` (exhaust `MaxAttempts = 5` → `v2` becomes `IndexingFailed` with 0 chunks, `v1` stays `Active`, and merchant can immediately create `v3` Draft)

- [ ] **Step 2: Run ingestion tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter IngestionWorkerTests`
  Expected: FAIL (types not implemented).

- [ ] **Step 3: Implement `MarkdownPolicyChunker`, `DeterministicHashEmbeddingProvider`, `OllamaEmbeddingProvider`, `IngestionRepository`, `IVersionActivationPort`, and `IndexingWorker`**
  - Compute all chunks and embeddings in memory BEFORE opening the single DB transaction `ReplaceChunksAndActivateTransactionAsync` (chunks + `Superseded` first + `Active` + audit + outbox done).
  - Exponential backoff on failure (`2^attempts` seconds, capped at 60s), dead-lettering to `IndexingFailed` after `MaxAttempts = 5`.
  - Never process versions whose current DB state is not `ApprovedIndexing` (if `Active`, mark outbox processed; if `Rejected`/`Revoked`/`Withdrawn`/`IndexingFailed`/`Superseded`, mark outbox processed as no-op).

- [ ] **Step 4: Run ingestion tests to verify they pass**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter IngestionWorkerTests`
  Expected: PASS (all ingestion + crash-recovery tests green).

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Ingestion/ src/AuraMarket.Infrastructure/ tests/AuraMarket.IntegrationTests/IngestionWorkerTests.cs
  git commit -m "feat(AURA-4): add chunker, deterministic embedder, outbox ingestion worker and idempotent activation"
  ```

---

### Task 5: Retrieval Defense-in-Depth Core — Guard, Deterministic Citations & LLM Groundedness (AURA-5 + RF1)

**Files:**
- Create: `src/AuraMarket.Retrieval/Models/ActivePolicyVersionView.cs`, `RetrievedChunk.cs`, `ChatDraft.cs`
- Create: `src/AuraMarket.Retrieval/Abstractions/IRetrievalRepository.cs`, `IChatProvider.cs`, `IGroundednessJudge.cs`
- Create: `src/AuraMarket.Retrieval/Guards/ActiveVersionGuard.cs`
- Create: `src/AuraMarket.Retrieval/Verification/CitationVerifier.cs`, `NumberDurationVerifier.cs`
- Create: `src/AuraMarket.Retrieval/Providers/ExtractiveMockChatProvider.cs`, `OpenAiCompatibleChatProvider.cs`, `LlmGroundednessJudge.cs`
- Create: `src/AuraMarket.Retrieval/Services/AnswerComposer.cs`
- Test: `tests/AuraMarket.Retrieval.Tests/ActiveVersionGuardTests.cs`, `CitationVerifierTests.cs`, `GroundednessAndComposerTests.cs`

**Interfaces:**
- Consumes: `PolicyQueryResponse`, `CitationDto`, `ProblemDetailsConstants.NoApprovedPolicyAnswer` from `AuraMarket.Contracts`.
- Produces:
  - `ActiveVersionGuard.FilterActiveAsync(IReadOnlyList<RetrievedChunk> candidates, CancellationToken ct) -> Task<IReadOnlyList<RetrievedChunk>>` (queries `IRetrievalRepository.GetActiveVersionIdsAsync` from `active_policy_versions` and drops any chunk whose `VersionId` is not active).
  - `CitationVerifier.VerifyAndFilter(ChatDraft draft, IReadOnlyList<RetrievedChunk> guardedChunks) -> VerifiedDraft`:
    1. **Citation check (deterministic, no LLM):** keeps only citations where `ref` maps to a guarded chunk AND normalized `excerpt` (collapsed whitespace, trimmed) appears verbatim (case-insensitive) in normalized chunk text (AC4, AC4a).
    2. **Citation coverage:** splits answer into sentences; drops any sentence without ≥ 1 surviving `[n]` citation marker (AC4b).
  - `NumberDurationVerifier.AllNumbersAppearInChunks(string sentence, IReadOnlyList<string> citedChunkTexts) -> bool`: extracts numbers/currency/durations (`\b\d+(?:\.\d+)?\b`, `$50`, `30 days`, `14-day`) and checks each token matches with word boundaries (so `30` matches `"30 days"` and `"30-day"`, never `"300 days"` or `"130"`).
  - `IGroundednessJudge.IsEntailedAsync(string sentence, IReadOnlyList<string> citedChunkTexts, CancellationToken ct) -> Task<bool>`:
    - `LlmGroundednessJudge` (`Providers:Groundedness = "Llm"`): runs `NumberDurationVerifier` first (fast deterministic fail), then calls LLM judge endpoint (Ollama/OpenAI-compatible) asking strictly for entailed `YES`/`NO`.
    - `DeterministicPassThroughFakeJudge` (`Providers:Groundedness = "Fake"`, default offline mode and tests): runs `NumberDurationVerifier` strictly and treats entailment as pass-through (or scripted outcomes in tests) so offline runs never require a live LLM.
  - `AnswerComposer.ComposeAsync(string question, IReadOnlyList<RetrievedChunk> guardedChunks, DateTimeOffset snapshotAt, CancellationToken ct) -> Task<PolicyQueryResponse>`: runs Citation check → Coverage → Groundedness, then prunes any citation in `citations[]` no longer referenced by a surviving sentence (so dropped sentences never leave orphaned citations); if 0 sentences remain, returns `new PolicyQueryResponse("No approved policy found", [], snapshotAt)`.

- [ ] **Step 1: Write failing Retrieval unit tests (T9, T9a, T9b, T9c, T9d, RF1)**
  - `ActiveVersionGuardTests`: drops non-active chunks before LLM is ever invoked; empty guarded set returns `"No approved policy found"` without calling `IChatProvider`.
  - `CitationVerifierTests`:
    - `T9_UnknownCitationRef7_IsStripped_AndFailsClosedWhenNoneRemain`
    - `T9a_HallucinatedExcerptNotInChunk_IsStripped_AndFailsClosed`
    - `T9b_TwoSentencesOneCitedOneUncited_ReturnsOnlyCitedSentence`
    - `RF1_ExcerptWithExtraNewlinesAndSpaces_MatchesNormalizedChunk`
  - `GroundednessAndComposerTests`:
    - `T9c_ChunkSays30Days_LlmAnswers60Days_DroppedAndFailsClosed_60DaysNeverAppears`
    - `T9d_ScriptedJudgeMarksSentence2NotEntailed_ReturnsOnlySentence1`
    - `RF1_ChunkSays300Days_SentenceSays30Days_FailsWordBoundaryNumberCheck`

- [ ] **Step 2: Run retrieval unit tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.Retrieval.Tests`
  Expected: FAIL (types not implemented).

- [ ] **Step 3: Implement `ActiveVersionGuard`, `CitationVerifier`, `NumberDurationVerifier`, `ExtractiveMockChatProvider`, `OpenAiCompatibleChatProvider`, `LlmGroundednessJudge`, and `AnswerComposer`**
  - Verify `AuraMarket.Retrieval.csproj` has ZERO reference to `AuraMarket.Governance`.

- [ ] **Step 4: Run retrieval + architecture unit tests to verify they pass**
  Run: `dotnet test tests/AuraMarket.Retrieval.Tests tests/AuraMarket.Governance.Tests`
  Expected: PASS (all unit and NetArchTest tests green).

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Retrieval/ tests/AuraMarket.Retrieval.Tests/
  git commit -m "feat(AURA-5): add ActiveVersionGuard, deterministic citation verifier and LLM groundedness composer"
  ```

---

### Task 6: Vector Retrieval SQL, `PolicyQueryService`, Query API & Isolation Tests (AURA-5 + T1–T6 + RF3)

**Files:**
- Create: `src/AuraMarket.Retrieval/Services/PolicyQueryService.cs`
- Create: `src/AuraMarket.Infrastructure/Persistence/RetrievalRepository.cs`
- Create: `src/AuraMarket.Api/Endpoints/QueryEndpoints.cs`
- Modify: `src/AuraMarket.Infrastructure/DependencyInjection.cs`, `src/AuraMarket.Api/Program.cs`
- Test: `tests/AuraMarket.IntegrationTests/IsolationIntegrationTests.cs`

**Interfaces:**
- Consumes: `IEmbeddingProvider`, `IRetrievalRepository`, `ActiveVersionGuard`, `AnswerComposer`, `IClock`.
- Produces:
  - `IRetrievalRepository.SearchActiveChunksAsync(float[] queryVector, string? rawQuery, string? merchantId, int topK, CancellationToken ct) -> Task<IReadOnlyList<RetrievedChunk>>` (Task 6 implements pure pgvector SQL joining `policy_chunks` to `active_policy_versions`; Task 8 upgrades the same method to Hybrid FTS + RRF).
  - `PolicyQueryService.QueryAsync(PolicyQueryRequest request, CancellationToken ct) -> Task<PolicyQueryResponse>` (validates question non-empty & `<= 1_000` chars → `400`).
  - `POST /api/query` (`SupportAgent` and `ComplianceOfficer` roles permitted).

- [ ] **Step 1: Write failing Isolation integration tests (T1–T6, AURA-5 AC1–AC6, RF3)**
  In `tests/AuraMarket.IntegrationTests/IsolationIntegrationTests.cs` (each test creates its own unique `merchantId` and runs `IndexingWorker.ProcessOneCycleAsync` explicitly):
  - `T1_ActiveV1_30Days_AndDraftV2_60Days_ReturnsOnlyV1_NeverMentions60Days`
  - `T2_V2ApprovedIndexing_StillReturnsV1` (approve v2 while worker has NOT run `ProcessOneCycleAsync` yet → queries still return v1)
  - `T3_V2IndexingCompletes_ReturnsV2WithApprovedAt_AndV1Superseded` (run `ProcessOneCycleAsync` → queries cite v2 with `approvedAt` matching approval timestamp)
  - `T4_RevokeActiveWithNoReplacement_ReturnsNoApprovedPolicyFound_EmptyCitations`
  - `T5_RejectedV3_ReturnsNoResult_AndZeroChunksInDb` (uses `Retrieval:MinCosineSimilarity = 0.2` so unrelated Active chunks are filtered out → returns `"No approved policy found"`)
  - `T6_200ParallelQueriesDuringActivation_NeverMixVersionsOrReturnDraft` (bounds concurrency with `SemaphoreSlim(32)` across 200 queries so Npgsql default pool of 100 is not exhausted; asserts every response cites `{v1}`, cites `{v2}`, or fails closed with `"No approved policy found"` — never a draft or mixed versions)
  - `AC6_EmptyOrOver1000CharQuery_Returns400ProblemDetails`
  - `RF3_MerchantWithOnlyDraft_FilteredQueryReturnsNoApprovedPolicyFound_NeverOtherMerchant`

- [ ] **Step 2: Run isolation integration tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter IsolationIntegrationTests`
  Expected: FAIL (`/api/query` not mapped).

- [ ] **Step 3: Implement `RetrievalRepository` (vector SQL against `active_policy_versions`), `PolicyQueryService`, and `QueryEndpoints`**
  - SQL joins `policy_chunks c JOIN active_policy_versions v ON v.version_id = c.version_id WHERE (@merchantId IS NULL OR v.merchant_id = @merchantId) AND (1 - (c.embedding <=> @queryVector)) >= @minCosineSimilarity ORDER BY c.embedding <=> @queryVector LIMIT @k` (`@minCosineSimilarity` defaults to `0.2` from `Retrieval:MinCosineSimilarity`).
  - Capture `retrievalSnapshotAt` from DB `now()` / `IClock` and pass through to `AnswerComposer`.

- [ ] **Step 4: Run ALL integration & unit tests to prove isolation passes BEFORE hybrid search**
  Run: `dotnet test`
  Expected: PASS (T1–T7, T9–T10, RF1–RF4 all green).

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Retrieval/Services/PolicyQueryService.cs src/AuraMarket.Infrastructure/ src/AuraMarket.Api/ tests/AuraMarket.IntegrationTests/IsolationIntegrationTests.cs
  git commit -m "feat(AURA-5): add pgvector retrieval, /api/query endpoint and T1-T6 isolation tests"
  ```

---

### Task 7: Transactional Per-Version Re-Indexing Without Leaks (AURA-6 + T8)

**Files:**
- Create: `src/AuraMarket.Ingestion/Services/ReindexService.cs`
- Create: `src/AuraMarket.Api/Endpoints/AdminEndpoints.cs` (`POST /api/admin/reindex`, `ComplianceOfficer` only)
- Modify: `src/AuraMarket.Infrastructure/Persistence/IngestionRepository.cs`, `src/AuraMarket.Api/Program.cs`
- Test: `tests/AuraMarket.IntegrationTests/ReindexIntegrationTests.cs`

**Interfaces:**
- Consumes: `IPolicyChunker`, `IEmbeddingProvider`, `IIngestionRepository`.
- Produces:
  - `IIngestionRepository.GetAllActiveVersionsForReindexAsync(CancellationToken ct)` (reads ONLY `state = 'Active'`).
  - `IIngestionRepository.ReplaceChunksInTransactionAsync(Guid versionId, IReadOnlyList<PolicyChunk> newChunks, CancellationToken ct)` — single transaction: `SELECT state FROM policy_versions WHERE id = @versionId FOR SHARE`; if `state != 'Active'`, return without modifying chunks (avoids racing with a concurrent supersede/revoke); otherwise `DELETE FROM policy_chunks WHERE version_id = @versionId` + insert all new chunks; rollback on failure leaves previous chunks intact.
  - `ReindexService.ReindexActiveVersionsAsync(CancellationToken ct) -> Task<ReindexSummaryDto>`.

- [ ] **Step 1: Write failing Re-index integration tests (AURA-6 AC1–AC2, T8)**
  In `tests/AuraMarket.IntegrationTests/ReindexIntegrationTests.cs` (unique per-test `merchantId`):
  - `T8_ConcurrentQueriesDuring50PercentReindex_SeeOnlyActiveCompleteChunkSets_NeverDraft`
  - `AC2_OnlyActiveVersionsAreReindexed_AndFailureLeavesPreviousChunksIntact` (inject failure on one Active version; assert its old chunks remain untouched and Draft/Rejected/Superseded versions still have 0 chunks)
  - `ConcurrentSupersedeDuringReindex_SkipsSupersededVersionAndLeavesNewActiveIntact`

- [ ] **Step 2: Run re-index tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter ReindexIntegrationTests`
  Expected: FAIL (`ReindexService` / endpoint not implemented).

- [ ] **Step 3: Implement `ReindexService`, `ReplaceChunksInTransactionAsync`, and `POST /api/admin/reindex`**
  - Compute all chunks & embeddings for a version in memory BEFORE opening the short DB transaction (`SELECT ... FOR SHARE` + delete + insert) so lock hold time is minimal and any embedding error never deletes old chunks.

- [ ] **Step 4: Run re-index tests to verify they pass**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter ReindexIntegrationTests`
  Expected: PASS.

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Ingestion/Services/ReindexService.cs src/AuraMarket.Infrastructure/Persistence/IngestionRepository.cs src/AuraMarket.Api/ tests/AuraMarket.IntegrationTests/ReindexIntegrationTests.cs
  git commit -m "feat(AURA-6): add atomic per-version re-indexing for Active policies and T8 test"
  ```

---

### Task 8: Hybrid Search with Postgres FTS (`tsvector` + `ts_rank`) + RRF (AURA-5 AC7 + T11 + RF5)

**Files:**
- Create: EF Core migration adding stored generated `search_vector tsvector GENERATED ALWAYS AS (to_tsvector('english', content)) STORED` and GIN index `ix_policy_chunks_search_vector` on `policy_chunks`
- Modify: `src/AuraMarket.Infrastructure/Persistence/RetrievalRepository.cs`
- Test: `tests/AuraMarket.IntegrationTests/HybridSearchIntegrationTests.cs`

**Interfaces:**
- Consumes: Task 6 `IRetrievalRepository.SearchActiveChunksAsync(float[] queryVector, string? rawQuery, string? merchantId, int topK, CancellationToken ct)` (signature unchanged).
- Produces: Single SQL CTE query with:
  1. `vec` CTE: top `2 * k` from `policy_chunks JOIN active_policy_versions` where `(1 - (c.embedding <=> @queryVector)) >= @minCosineSimilarity` ordered by `c.embedding <=> @queryVector`.
  2. `fts` CTE: top `2 * k` from `policy_chunks JOIN active_policy_versions` where `c.search_vector @@ websearch_to_tsquery('english', @rawQuery)` ordered by `ts_rank(c.search_vector, websearch_to_tsquery('english', @rawQuery)) DESC`.
  3. Full outer join on `chunk_id`, ranked by RRF score `COALESCE(1.0 / (60 + vec.rk), 0) + COALESCE(1.0 / (60 + fts.rk), 0)` `DESC LIMIT @k`. (Note: apply `@minCosineSimilarity` inside `vec`, NOT to the RRF score, because RRF scores `1/(60+rk)` peak around `0.033`; unrelated text fails `vec`'s cosine floor and fails `fts`'s `@@` match, returning 0 rows.)

- [ ] **Step 1: Write failing Hybrid Search integration tests (T11, RF5)**
  In `tests/AuraMarket.IntegrationTests/HybridSearchIntegrationTests.cs` (unique per-test `merchantId`):
  - `T11_ExactRmaCodeInActive_RetrievedViaFtsRrf_DraftRmaCodeNeverLeaked` (Active policy contains `"RMA-402"`, Draft contains `"RMA-999"`; even with an orthogonal/constant zero-similarity fake embedder, querying `"RMA-402"` cites Active version via `fts` and `"RMA-999"` returns `"No approved policy found"` because neither `vec` nor `fts` matches)
  - `RF5_PunctuationQuotesAndSpecialCharsInQuery_DoNotThrowTsQueryError_AndRemainIsolated` (queries `"RMA-402?! (30 days)"`, `"''' && || !"`, `"return: \"unopened\""` all return HTTP 200 with valid Active-only or fail-closed response)

- [ ] **Step 2: Run hybrid search tests to verify they fail**
  Run: `dotnet test tests/AuraMarket.IntegrationTests --filter HybridSearchIntegrationTests`
  Expected: FAIL (`T11` fails when vector similarity alone cannot distinguish `"RMA-402"` under constant embedder).

- [ ] **Step 3: Add `search_vector` migration + GIN index and upgrade `RetrievalRepository.SearchActiveChunksAsync` to CTE RRF**
  - Use `websearch_to_tsquery('english', @rawQuery)` (never throws syntax errors on user punctuation/quotes).
  - Keep `JOIN active_policy_versions` inside BOTH `vec` and `fts` CTEs so no non-active chunk ever enters either ranking branch.

- [ ] **Step 4: Run full test suite (`dotnet test`) to verify T1–T11 + RF1–RF5 all pass**
  Run: `dotnet test`
  Expected: PASS (0 failures across all 3 test projects).

- [ ] **Step 5: Commit**
  ```bash
  git add src/AuraMarket.Infrastructure/ tests/AuraMarket.IntegrationTests/HybridSearchIntegrationTests.cs
  git commit -m "feat(AURA-5): add Postgres FTS + pgvector RRF hybrid search and T11 test"
  ```

---

### Task 9: Frontend Web UI — Compliance Console, Support Query & Leak-Check Demo (AURA-7)

**Files:**
- Create: `web/src/api/types.ts`, `web/src/api/client.ts`
- Create: `web/src/components/RoleSwitcher.tsx`, `ErrorBanner.tsx`, `ComplianceConsole.tsx`, `SupportQuery.tsx`, `LeakCheckDemo.tsx`
- Modify: `web/src/App.tsx`, `web/src/main.tsx`, `web/package.json`
- Test: `web/src/components/__tests__/Workflow.test.tsx` (Vitest + React Testing Library)

**Interfaces:**
- Consumes: All `/api/policies`, `/api/versions`, `/api/query`, `/api/admin/reindex` endpoints from Tasks 3, 6, 7.
- Produces:
  - `RoleSwitcher`: lets user switch `(role, actor)` — e.g. `Merchant / merchant.alice`, `ComplianceOfficer / officer.ivanova`, `SupportAgent / agent.bob` — sent on every request via `X-Aura-Role` and `X-Aura-Actor`.
  - `ComplianceConsole`: policy list, version timeline with state badges (`Draft`, `InReview`, `Approved (Indexing…)`, `Active`, `Superseded`, `Rejected`, `Revoked`), diff view against Active, Create/Edit Draft, Submit, Approve/Reject/Revoke buttons, audit trail table, and automatic 1s polling while any version is in `ApprovedIndexing` so the badge flips `Indexing → Active` without page reload (AC1).
  - `SupportQuery`: question input, optional merchant dropdown, answer card + clickable citation cards showing `documentId`, `merchantId`, `versionNumber`, `approvedAt`, `approvedBy`, and `excerpt` (AC2).
  - `LeakCheckDemo`: picks a seeded/created draft-only phrase, queries before approval (shows `"No approved policy found"`), allows approving via Compliance role, waits for `Active`, re-runs query and shows the new version cited (AC3).
  - `ErrorBanner`: displays `ProblemDetails.title`, `detail`, and field `errors` cleanly (AC4).

- [ ] **Step 1: Write failing Vitest component tests (AURA-7 AC1–AC4)**
  In `web/src/components/__tests__/Workflow.test.tsx`:
  - `ComplianceConsole_PollsIndexingVersion_AndUpdatesBadgeToActiveWithoutReload` (AC1)
  - `SupportQuery_RendersAnswerAndCitationCardsWithMetadata` (AC2)
  - `LeakCheckDemo_ShowsNoResultBeforeApproval_AndNewVersionAfter` (AC3)
  - `ErrorBanner_DisplaysProblemDetailsTitleDetailAndFieldErrors` (AC4)

- [ ] **Step 2: Run frontend tests to verify they fail**
  Run: `npm --prefix web test -- --run`
  Expected: FAIL (components not implemented).

- [ ] **Step 3: Implement typed API client and all 5 UI components**
  - Configure Vite proxy `/api -> http://localhost:5000` for dev and Nginx proxy in `web/Dockerfile` for Docker Compose.

- [ ] **Step 4: Run frontend tests and production build**
  Run: `npm --prefix web test -- --run`
  Expected: PASS (4 passed).
  Run: `npm --prefix web run build`
  Expected: Exit 0 (`dist/` bundle generated cleanly).

- [ ] **Step 5: Commit**
  ```bash
  git add web/
  git commit -m "feat(AURA-7): add React Compliance Console, Support Query, Leak-Check demo and ProblemDetails UI"
  ```

---

### Task 10: Architecture Decision Records & Final README Documentation (AURA-8)

**Files:**
- Create: `docs/adr/ADR-001.md` (Modular monolith vs microservices)
- Create: `docs/adr/ADR-002.md` (Postgres + pgvector vs separate vector store + sync)
- Create: `docs/adr/ADR-003.md` (Transactional outbox + activate only after indexing)
- Create: `docs/adr/ADR-004.md` (Atomic per-version Active-only re-indexing + future embedding model switch)
- Create: `docs/adr/ADR-005.md` (Defense-in-depth retrieval guard, deterministic citations/coverage, LLM groundedness judge)
- Create: `docs/adr/ADR-006.md` (Deterministic mocks by default + optional real providers)
- Create: `docs/adr/ADR-007.md` (Hybrid search with Postgres FTS + RRF vs ParadeDB BM25 and reranker)
- Modify: `README.md` (add local run steps via Docker Compose & CLI, test instructions, Mermaid architecture diagram, `web/` module entry, ADR index linking `docs/adr/ADR-001.md`..`ADR-007.md`, Known Failure Modes from Section 9, and explicit AI Usage section).

**Interfaces:**
- Consumes: All implemented projects, Docker Compose commands, and verified test commands from Tasks 1–9.
- Produces: Complete submission-ready documentation satisfying C7 and AURA-8.

- [ ] **Step 1: Write `docs/adr/ADR-001.md` through `docs/adr/ADR-007.md`**
  Use consistent structure in each ADR: `Status`, `Context`, `Decision`, `Consequences`, `Alternatives Considered`. Ensure `ADR-001` documents the Governance/Ingestion boundary (`IVersionActivationPort` + shared-DB atomic activation transaction) and `ADR-001` or `ADR-002` notes Q2 future extension (effective-from date), and `ADR-004` documents the future embedding-model switch (`embedding_model` column + atomic flip).

- [ ] **Step 2: Update `README.md` with all AURA-8 required sections**
  Include: Run Steps (`docker compose up --build` and local CLI), Test Steps (`dotnet test` and `npm --prefix web test -- --run`), Mermaid architecture diagram, `web/` under Architecture, ADR Index table, provider modes note (offline default uses deterministic number/duration verification + pass-through entailment fake; `Providers:Groundedness = "Llm"` enables the LLM judge), Known Limitations / Failure Modes (worker down, LLM paraphrase, hashing embedder recall, DB `now()` clock skew, spoofable `X-Aura-Role`/`X-Aura-Actor` headers limiting four-eyes enforcement to trusted callers), and AI Usage section.

- [ ] **Step 3: Run full end-to-end verification**
  Run: `dotnet test`
  Expected: PASS (all unit, architecture, and Testcontainers integration tests green).
  Run: `npm --prefix web test -- --run` and `npm --prefix web run build`
  Expected: PASS and clean build.
  Run: `docker compose up -d --build` then verify `GET http://localhost:5000/health` returns `200` and UI responds on `http://localhost:5173` (then `docker compose down`).

- [ ] **Step 4: Commit**
  ```bash
  git add docs/adr/ README.md
  git commit -m "docs(AURA-8): add ADR-001..007 and complete submission README"
  ```
