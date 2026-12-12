# AuraMarket — Architecture & Flow Diagrams

GitHub-renderable Mermaid diagrams for the AuraMarket governed policy RAG system, matching [`docs/AuraMarket-Policy-RAG.md`](AuraMarket-Policy-RAG.md) and [`docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`](superpowers/plans/2026-12-11-auramarket-policy-rag.md).

---

## 1. System Architecture & Module Boundaries

```mermaid
flowchart TD
    subgraph CLIENT["Client"]
        UI["Web UI\nReact + Vite + TS"]
    end

    subgraph MONOLITH["API & Modular Monolith (.NET 9)"]
        API["AuraMarket.Api\nASP.NET Core Host\nAuth + ProblemDetails"]
        GOV["AuraMarket.Governance\nState Machine + 4-Eyes\nAudit + Diff"]
        ING["AuraMarket.Ingestion\nOutbox Worker + Chunker\nPolicy Content Scan"]
        RET["AuraMarket.Retrieval\nInputGuard + VersionGuard\nCitations + Groundedness"]
        INFRA["AuraMarket.Infrastructure\nEF Core + Pgvector\nDB Repos + AI Providers"]
        CONTRACTS["AuraMarket.Contracts\nShared DTOs & Enums"]
    end

    subgraph PG["PostgreSQL 16 + pgvector"]
        DB_GOV["policies (UNIQUE merchant, type)\npolicy_versions (2 partial indexes)\npolicy_audit_events"]
        DB_OUTBOX["outbox_messages\nlocked_until lease + last_error"]
        DB_CHUNKS["policy_chunks\nvector 384 + tsvector GIN"]
        DB_VIEW["VIEW active_policy_versions\nRetrieval joins chunks here,\nnever policy_versions"]
    end

    UI -->|"X-Aura-Role / X-Aura-Actor"| API

    API --> GOV
    API --> ING
    API --> RET
    API -->|"DI"| INFRA

    ING -->|"IVersionActivationPort"| GOV
    RET -.->|"FORBIDDEN - NetArchTest"| GOV

    INFRA -->|"DB + AI provider ports"| GOV
    INFRA -->|"DB + AI provider ports"| ING
    INFRA -->|"DB + AI provider ports"| RET

    API & GOV & ING & RET & INFRA --> CONTRACTS

    INFRA --> DB_GOV
    INFRA --> DB_OUTBOX
    INFRA --> DB_CHUNKS
    INFRA --> DB_VIEW

    classDef client fill:#0f172a,stroke:#38bdf8,stroke-width:2px,color:#f8fafc
    classDef gov fill:#0f172a,stroke:#818cf8,stroke-width:2px,color:#f8fafc
    classDef ing fill:#0f172a,stroke:#f59e0b,stroke-width:2px,color:#f8fafc
    classDef ret fill:#0f172a,stroke:#10b981,stroke-width:2.5px,color:#f8fafc
    classDef shared fill:#1e293b,stroke:#94a3b8,stroke-width:1.5px,color:#f8fafc
    classDef db fill:#0f172a,stroke:#a78bfa,stroke-width:1.5px,color:#f8fafc

    class UI,API client
    class GOV gov
    class ING ing
    class RET,DB_VIEW ret
    class INFRA,CONTRACTS shared
    class DB_GOV,DB_OUTBOX,DB_CHUNKS db

    linkStyle 6 stroke:#ef4444,stroke-width:3px,stroke-dasharray:6 4,color:#ef4444
```

| Layer / Module | Role | Key Rule |
|---|---|---|
| `Api` | HTTP host, `X-Aura-Role`/`X-Aura-Actor`, RFC 7807 `ProblemDetails` | Wires modules via `Infrastructure` DI |
| `Governance` | Policy lifecycle, 4-eyes (`403`), `xmin` concurrency, audit log | Sets `approved_at = now()` on approval |
| `Ingestion` | Outbox lease worker, chunker, indirect-injection scan (`IPolicyContentScanner`), interfaces & deterministic fakes | Routes state transitions via `IVersionActivationPort` |
| `Retrieval` | `IInputGuard`, `ActiveVersionGuard`, deterministic citations, groundedness, fail-closed composer, interfaces & fakes | **Never references `Governance`** (`NetArchTest`); reads `policy_chunks JOIN active_policy_versions` |
| `Infrastructure` | EF Core, Npgsql, `pgvector`, DB repos, and external AI provider clients (`OllamaEmbeddingProvider`, `OpenAiCompatibleChatProvider`, `LlmGroundednessJudge`, Azure `PromptShields`) | Implements **both DB repository ports and AI provider ports** |
| `Contracts` | Shared DTOs, enums, error/fallback constants | Referenced by all projects |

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
    ApprovedIndexing --> IndexingFailed : max retries or prompt injection flagged (0 chunks, frees slot)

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
        policies: UNIQUE (merchant_id, policy_type)
        policy_versions: ux_policy_versions_one_active
        ON (policy_id) WHERE state = Active
    end note
```

---

## 3. Transactional Outbox & Atomic Activation (AURA-4, RF4)

```mermaid
sequenceDiagram
    participant Officer as Compliance API
    participant DB as PostgreSQL + pgvector
    participant Worker as IndexingWorker
    participant Scan as Embed + Prompt Scan (RAM)
    participant Gov as Governance (IVersionActivationPort)
    participant Query as Concurrent Support Query

    Officer->>DB: Tx 1: v2 state = ApprovedIndexing, approved_at = now(), insert outbox(VersionApproved)
    DB-->>Officer: 200 OK (v2 not retrievable yet)
    Query->>DB: Query policy
    DB-->>Query: Serves Active v1 (T2)

    Worker->>DB: Short lease Tx: SELECT FOR UPDATE SKIP LOCKED -> locked_until = now() + 2m
    DB-->>Worker: Claimed outbox row (DB lock released before HTTP calls)

    Worker->>Scan: Chunk Markdown, embed 384-dim, run indirect-injection scan (IPolicyContentScanner)
    Note over Worker,Scan: Crash here leaves 0 partial chunks in DB, lease expires for clean retry (RF4)
    Scan-->>Worker: Clean N chunks + embeddings (or Flagged reason)

    alt Indirect injection flagged or max retries exceeded
        Worker->>Gov: Validate ApprovedIndexing -> IndexingFailed inside Tx
        Worker->>DB: UPDATE v2 state = IndexingFailed, audit error text, outbox processed (0 chunks, v1 keeps serving)
    else Clean chunks ready
        Worker->>DB: Single Tx 2 (Atomic Chunks + Activation):
        Worker->>DB: 1) SELECT state, approved_at FROM policy_versions WHERE id = v2 FOR UPDATE
        Worker->>DB: 2) If Active -> mark outbox processed, commit, stop (idempotent)
        Worker->>DB: 3) If not ApprovedIndexing or approved_at IS NULL -> mark no-op, commit, stop
        Worker->>Gov: 4) Validate transitions inside Tx via VersionStateMachine
        Worker->>DB: 5) DELETE stale chunks for v2 + INSERT all N chunks
        Worker->>DB: 6) UPDATE state = Superseded WHERE policy_id = p AND state = Active AND id <> v2
        Worker->>DB: 7) UPDATE state = Active, activated_at = now() WHERE id = v2 AND state = ApprovedIndexing (rows == 1 else rollback)
        Worker->>DB: 8) Insert audit rows + mark outbox processed_at = now() + COMMIT
        DB-->>Worker: Commit (v2 now Active)

        Query->>DB: Query policy
        DB-->>Query: Serves Active v2 with approvedAt from Tx 1 (T3)
    end
```

---

## 4. Hybrid Search & Prompt-to-Response Defense in Depth (AURA-5)

```mermaid
flowchart TD
    REQ["POST /api/query (validate 1..1000 chars -> 400)"]
    L0["Layer 0 - IInputGuard (Deterministic patterns offline or Azure Prompt Shields via config)"]

    subgraph L1["Layer 1 - Hybrid SQL CTE (after 384-dim embed)"]
        VEC["vec CTE: JOIN active_policy_versions, optional merchantId filter, cosine >= 0.2 floor, top 2k"]
        FTS["fts CTE: JOIN active_policy_versions, optional merchantId filter, search_vector @@ websearch_to_tsquery, ts_rank, top 2k"]
        RRF["Full Outer Join -> RRF Score 1/(60+vec.rk) + 1/(60+fts.rk) LIMIT k"]
    end

    GUARD["Layer 2 - ActiveVersionGuard (re-check version_id against active_policy_versions before LLM)"]
    CHAT["IChatProvider (Extractive mock default or OpenAI-compatible via Infrastructure)"]
    CITE["Layer 3 - Deterministic CitationVerifier (no LLM: valid ref, verbatim excerpt, drop uncited sentences, prune orphan citations)"]
    GROUND["Layer 4 - IGroundednessJudge (word-boundary NumberDurationVerifier + LLM judge in Infrastructure when config=Llm, drop ungrounded + prune orphan citations)"]

    AUDIT["Write security audit event (skips search and LLM)"]
    FAIL["Fail Closed: answer = 'No approved policy found', citations = empty"]
    PASS["Verified Response: answer + surviving citations (documentId, versionNumber, approvedAt, approvedBy, excerpt)"]

    REQ --> L0
    L0 -->|"flagged injection"| AUDIT
    AUDIT --> FAIL
    L0 -->|"safe"| VEC
    L0 -->|"safe"| FTS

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

> **Note:** Bulk Active-version re-indexing (`ReindexService`) is out of scope per C8; **blue-green re-indexing** for future chunker or embedding-model migrations is documented in `ADR-004`.
