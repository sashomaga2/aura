# AuraMarket — Architecture & Flow Diagrams

GitHub-renderable Mermaid diagrams for the AuraMarket governed policy RAG system, matching [`docs/AuraMarket-Policy-RAG.md`](AuraMarket-Policy-RAG.md) and [`docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`](superpowers/plans/2026-12-11-auramarket-policy-rag.md).

---

## 1. System Architecture & Module Boundaries

```mermaid
flowchart TD
    UI["Web UI - web/ React + Vite + TS (RoleSwitcher, ComplianceConsole, SupportQuery, LeakCheckDemo)"]
    API["AuraMarket.Api (.NET 9 Host - ActorContextMiddleware 401/403, ExceptionMappingMiddleware RFC 7807)"]

    GOV["AuraMarket.Governance (Policy, PolicyVersion xmin, VersionStateMachine, IVersionActivationPort, Four-Eyes 403, Audit)"]
    ING["AuraMarket.Ingestion (IndexingWorker, MarkdownPolicyChunker, 384-dim Embedder, ReindexService)"]
    RET["AuraMarket.Retrieval (PolicyQueryService, ActiveVersionGuard, CitationVerifier, GroundednessJudge, AnswerComposer)"]

    CONTRACTS["AuraMarket.Contracts (Shared DTOs, Enums, ProblemDetailsConstants)"]
    INFRA["AuraMarket.Infrastructure (EF Core DbContext, Npgsql, Pgvector, Repository Impls, SeedData)"]

    DB_GOV["policies + policy_versions (ux_one_active, ux_one_in_progress) + policy_audit_events"]
    DB_OUTBOX["outbox_messages (locked_until lease)"]
    DB_CHUNKS["policy_chunks (vector 384 + tsvector GIN)"]
    DB_VIEW["VIEW active_policy_versions (Retrieval reads policy_chunks JOIN active_policy_versions, never policy_versions)"]

    UI -->|"HTTPS JSON + X-Aura-Role / X-Aura-Actor"| API
    API --> GOV
    API --> ING
    API --> RET
    API -->|"DI composition"| INFRA

    INFRA -->|"implements ports"| GOV
    INFRA -->|"implements ports"| ING
    INFRA -->|"implements ports"| RET

    API --> CONTRACTS
    GOV --> CONTRACTS
    ING --> CONTRACTS
    RET --> CONTRACTS
    INFRA --> CONTRACTS

    RET -.->|"FORBIDDEN - Enforced by NetArchTest"| GOV
    ING -->|"IVersionActivationPort"| GOV

    INFRA --> DB_GOV
    INFRA --> DB_OUTBOX
    INFRA --> DB_CHUNKS
    INFRA --> DB_VIEW
```

---

## 2. Policy Version State Machine

```mermaid
stateDiagram-v2
    [*] --> Draft : Create policy or new draft (0 chunks)

    Draft --> InReview : submit (content immutable after submit)
    Draft --> Withdrawn : withdraw abandoned draft (0 chunks, frees slot)
    InReview --> Withdrawn : withdraw before review (0 chunks, frees slot)

    InReview --> ApprovedIndexing : approve (approver != author, xmin, approved_at = now)
    InReview --> Rejected : reject (0 chunks, terminal)

    ApprovedIndexing --> Active : IndexingWorker done (Tx: Superseded first, then Active + activated_at)
    ApprovedIndexing --> IndexingFailed : max retries exceeded (dead-letter, 0 chunks, frees slot)

    Active --> Superseded : newer version activated (non-retrievable)
    Active --> Revoked : revoke without replacement (queries fail closed)

    Withdrawn --> [*]
    Rejected --> [*]
    IndexingFailed --> [*]
    Superseded --> [*]
    Revoked --> [*]

    note right of Draft
        ux_policy_versions_one_in_progress covers
        Draft, InReview, ApprovedIndexing -> 409 (T7a)
    end note

    note right of InReview
        Author self-approve -> 403 + denied audit (T10)
        Concurrent approvals on same v2 -> 1x 200, 1x 409 xmin (T7b)
    end note

    note right of Active
        ux_policy_versions_one_active enforces
        at most 1 Active per (merchant_id, policy_type)
    end note
```

---

## 3. Transactional Outbox & Atomic Activation (AURA-4, RF4)

```mermaid
sequenceDiagram
    participant Officer as Compliance API
    participant DB as PostgreSQL + pgvector
    participant Worker as IndexingWorker
    participant Gov as Governance (IVersionActivationPort)
    participant Embed as Chunker + Embedder (384-dim)
    participant Query as Concurrent Support Query

    Officer->>DB: Tx 1: v2 state = ApprovedIndexing, approved_at = now(), insert outbox(VersionApproved)
    DB-->>Officer: 200 OK (v2 not retrievable yet)
    Query->>DB: Query policy
    DB-->>Query: Serves Active v1 (T2)

    Worker->>DB: Short lease Tx: SELECT FOR UPDATE SKIP LOCKED -> locked_until = now() + 2m
    DB-->>Worker: Claimed outbox row (DB lock released before HTTP embedding)

    Worker->>Embed: Chunk Markdown + embed 384-dim vectors in memory
    Note over Worker,Embed: Crash here leaves 0 partial chunks in DB, lease expires for clean retry (RF4)
    Embed-->>Worker: N chunks + 384-dim embeddings

    Worker->>Gov: Validate state transitions via VersionStateMachine
    Note over Worker,Gov: If attempts exceed max retries, transition v2 ApprovedIndexing -> IndexingFailed (frees slot)

    Worker->>DB: Single Tx 2 (Atomic Chunks + Activation):
    Worker->>DB: 1) DELETE stale chunks for v2 + INSERT all N chunks
    Worker->>DB: 2) Verify approved_at IS NOT NULL, then UPDATE v1 SET state = Superseded (MUST precede Active)
    Worker->>DB: 3) UPDATE v2 SET state = Active, activated_at = now()
    Worker->>DB: 4) Insert Governance audit rows + mark outbox processed_at = now() + COMMIT
    DB-->>Worker: Commit (idempotent no-op if v2 already Active)

    Query->>DB: Query policy
    DB-->>Query: Serves Active v2 with approvedAt from Tx 1 (T3)
```

---

## 4. Hybrid Search & 4-Layer Defense-in-Depth Retrieval (AURA-5)

```mermaid
flowchart TD
    REQ["POST /api/query (validate 1..1000 chars -> 400, embed 384-dim)"]

    subgraph L1["Layer 1 - Hybrid SQL CTE"]
        VEC["vec CTE: JOIN active_policy_versions, optional merchantId filter, cosine >= 0.2 floor, top 2k"]
        FTS["fts CTE: JOIN active_policy_versions, optional merchantId filter, search_vector @@ websearch_to_tsquery, ts_rank, top 2k"]
        RRF["Full Outer Join -> RRF Score 1/(60+vec.rk) + 1/(60+fts.rk) LIMIT k"]
    end

    GUARD["Layer 2 - ActiveVersionGuard (re-check version_id against active_policy_versions before LLM)"]
    CHAT["IChatProvider (Extractive mock default or Ollama/OpenAI via config)"]
    CITE["Layer 3 - Deterministic CitationVerifier (no LLM: valid ref, verbatim excerpt, drop uncited sentences, prune orphan citations)"]
    GROUND["Layer 4 - IGroundednessJudge (word-boundary NumberDurationVerifier + LLM judge when config=Llm, drop ungrounded + prune orphan citations)"]

    FAIL["Fail Closed: answer = 'No approved policy found', citations = empty"]
    PASS["Verified Response: answer + surviving citations (documentId, versionNumber, approvedAt, approvedBy, excerpt)"]

    REQ --> VEC
    REQ --> FTS
    VEC --> RRF
    FTS --> RRF

    RRF -->|"0 rows (T5, T11, RF3)"| FAIL
    RRF -->|"candidates"| GUARD

    GUARD -->|"0 active (T6 switch)"| FAIL
    GUARD -->|"guarded chunks"| CHAT

    CHAT --> CITE
    CITE -->|"0 cited sentences (T9, T9a, T9b)"| FAIL
    CITE -->|"cited sentences"| GROUND

    GROUND -->|"0 grounded sentences (T9c, T9d, RF1)"| FAIL
    GROUND -->|"all checks passed"| PASS
```

---

## 5. Atomic Per-Version Re-Indexing & Concurrency Safety (AURA-6, T6, T8)

```mermaid
sequenceDiagram
    participant Officer as ComplianceOfficer
    participant Reindex as ReindexService
    participant Embed as Chunker + Embedder (RAM)
    participant DB as PostgreSQL (MVCC)
    participant Queries as 200 concurrent queries (test)

    Officer->>Reindex: POST /api/admin/reindex
    Reindex->>DB: SELECT Active versions only (Draft, InReview, Rejected, Superseded, Withdrawn, Failed skipped)
    DB-->>Reindex: Active versions list

    par Re-index Active versions
        loop For each Active version v
            Reindex->>Embed: Chunk and embed in memory
            Note over Reindex,Embed: Embedding failure before Tx leaves previous chunks intact (AC2)
            Embed-->>Reindex: New chunks

            Reindex->>DB: BEGIN Short Per-Version Tx
            Reindex->>DB: SELECT state FROM policy_versions WHERE id = v FOR SHARE
            alt state != Active (concurrently Superseded or Revoked)
                Reindex->>DB: ROLLBACK and skip cleanly
            else state == Active
                Reindex->>DB: DELETE old chunks for v + INSERT all new chunks + COMMIT
            end
        end
    and Concurrent queries during Activation (T6) and 50% Re-Index (T8)
        Queries->>DB: Concurrent /api/query requests
        DB-->>Queries: MVCC snapshot returns full v1, full v2, or Fail Closed (never partial, mixed, or Draft)
    end
```
