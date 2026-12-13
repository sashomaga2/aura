# AuraMarket — Governed Policy Management & RAG Query

Policy RAG where retrieval only uses the single currently approved, active version of each merchant policy.

## Steps

1. **Human review** of the brief.
2. **Spec (voice):** Claude Mobile (Opus) + human create the spec in a voice discussion (`docs/AuraMarket-Policy-RAG.md`).
3. **Plan:** Gemini 4 Neon builds an implementation plan from the spec using the Superpowers `writing-plans` skill (`docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`).
4. **Plan review:** Claude Opus + human review the implementation plan against the spec and README.
5. **Plan fixes:** Gemini 4 Neon evaluates and applies the review fixes using the Superpowers `receiving-code-review` skill.
6. **Plan approval:** Claude Opus + human review and approve the updated plan.
7. **Flow diagrams:** Gemini 4 Neon creates detailed architecture and flow diagrams (`docs/diagrams.md`).
8. **Diagram review:** Claude Opus + human review the diagrams against the plan and spec.
9. **Diagram fixes:** Gemini 4 Neon evaluates and applies the review fixes across diagrams, plan, spec, and README using the Superpowers `receiving-code-review` skill.
10. **Diagram approval:** Claude Opus + human review and approve the updated diagrams.
11. **Deep diagram review (voice):** Human reviews the diagrams in a voice discussion with Claude Mobile (Opus), identifying 7 architecture, concurrency, safety, and scope refinements.
12. **Second-round fixes:** Gemini 4 Neon evaluates and applies all 7 fixes across diagrams, plan, spec, and README using the Superpowers `receiving-code-review` skill.
13. **Final design approval:** Claude Opus + human review and approve the updated diagrams, plan, spec, and README.
14. **Implementation:** Gemini 4 Neon implements Tasks 1–9 (`.NET 9` modular monolith, PostgreSQL + `pgvector` schema, hybrid search, React/Vite UI, ADRs, and automated tests) using the Superpowers `subagent-driven-development` and `test-driven-development` skills.
15. **Code review:** Claude Opus + human review the committed codebase (`feat/auramarket-mvp`), identifying 4 must-fix, 3 should-fix, and 7 minor improvements.
16. **Code review fixes:** Gemini 4 Neon evaluates and applies all review fixes using the Superpowers `receiving-code-review` and `test-driven-development` skills, then re-verifies the full `.NET`, frontend, and Docker Compose test suites.
17. **Test run:** Claude Opus builds and tests `main` (`c5f96ae`): 257/257 .NET tests, 13/13 web tests, and an end-to-end run of the live API, worker and UI, with no defects found.

All consolidated review comments and resolutions across the spec, plan, diagrams, and code are archived in [docs/code-review-comments.md](docs/code-review-comments.md).

## Architecture

Modular monolith (.NET 9) paired with a React + Vite frontend (`web/`):

- **Api** (`src/AuraMarket.Api`): ASP.NET Core host, `/health`, governance & query endpoints, `X-Aura-Role` / `X-Aura-Actor` middleware, validation, and RFC 7807 `ProblemDetails` exception mapping.
- **Governance** (`src/AuraMarket.Governance`): policies, versions, unified 9-state `VersionStateMachine`, 3-actor four-eyes approvals (`Author`, `LastEditedBy`, `SubmittedBy`), line diffs, append-only audit log (backed by a PostgreSQL `BEFORE UPDATE OR DELETE` trigger + `ON DELETE RESTRICT`), and `IVersionActivationPort`.
- **Ingestion** (`src/AuraMarket.Ingestion`): Markdown chunker, transactional outbox `IndexingWorker` (1-item `FOR UPDATE SKIP LOCKED` claims with `lease_token` UUID fencing + sanitized `last_error` categories), indirect prompt-injection scanner (`IPolicyContentScanner`), and embedding/scanner ports + deterministic fakes.
- **Retrieval** (`src/AuraMarket.Retrieval`): query validation, Layer 0 `IInputGuard`, `ActiveVersionGuard`, deterministic `CitationVerifier`, `NumberDurationVerifier`, fail-closed `AnswerComposer` & `PolicyQueryService`, and chat/judge ports + deterministic fakes.
- **Infrastructure** (`src/AuraMarket.Infrastructure`): EF Core + PostgreSQL 16 + `pgvector` persistence, migrations, `SeedData` (embedding via the registered `IEmbeddingProvider`), outbox lease/activation SQL, hybrid OR-FTS + vector RRF search, and external AI provider HTTP clients (`Ollama`, `OpenAI-compatible`, Azure `PromptShields`).
- **Contracts** (`src/AuraMarket.Contracts`): DTOs, enums, and `ProblemDetailsConstants` shared across backend modules and API/UI contracts.
- **web/** (`web/`): `React + Vite + TypeScript` application with Role Switcher (`X-Aura-Role` / `X-Aura-Actor`), Compliance Console (timeline, diff, approve/reject/withdraw/revoke, audit trail, live `ApprovedIndexing -> Active` polling, red `Indexing failed` badge with attempt count and `lastIndexingError`), and Support Query (active merchant filter via `GET /api/merchants` + citation cards).

Retrieval never references Governance internals (`AuraMarket.Retrieval` references only `AuraMarket.Contracts`). It reads only `policy_chunks` joined to the read-only `active_policy_versions` view (never `policy_versions`), enforced by `NetArchTest` in `ArchitectureTests`.

```mermaid
flowchart TD
    subgraph CLIENT["Client"]
        UI["Web UI (web/)\nReact + Vite + TS"]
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

See [docs/diagrams.md](docs/diagrams.md) for all flow diagrams (state machine, outbox ingestion, and prompt-to-response defense in depth) and [docs/AuraMarket-Policy-RAG.md](docs/AuraMarket-Policy-RAG.md) for the full specification.

## Running Locally

On startup in `Development` (or when `Database:AutoMigrateAndSeed=true`), `AuraMarket.Api` applies EF Core migrations automatically and runs idempotent `SeedData.SeedAsync` (embedding seeded chunks via the registered `IEmbeddingProvider` for 3 merchants: `m_techzone`, `m_homestyle`, `m_urbanwear` × 3 policy types: `Return`, `Warranty`, `Fulfillment`, including `Active`, `Superseded`, and `Draft` versions for testing leak isolation immediately). Role enforcement isolates `SupportAgent` to `/api/query` and `GET /api/merchants` (distinct merchants from `active_policy_versions`), returning `403 Forbidden` on `/api/policies*` governance endpoints.

### Docker Compose (recommended full stack)

Requires Docker Desktop / Docker Engine:

```bash
docker compose up --build
```

Services exposed by [`docker-compose.yml`](docker-compose.yml):

- **Web UI (`web`):** http://localhost:5173 (Nginx proxies `/api/` and `/health` to the API container)
- **API (`api`):** http://localhost:5000
- **PostgreSQL 16 + pgvector (`postgres`):** `localhost:5432` (`database=auramarket`, `user=auramarket`, `password=auramarket`)

Verify API and database health:

```bash
curl http://localhost:5000/health
# {"status":"ok","database":"connected"}
```

### Local CLI (development)

Requires **.NET 9 SDK**, **Node.js 22+**, and **Docker** (for PostgreSQL + `pgvector`):

1. Start PostgreSQL 16 + `pgvector`:
   ```bash
   docker compose up -d postgres
   ```
2. Run the .NET API (listens on `http://localhost:5000`):
   ```bash
   dotnet run --project src/AuraMarket.Api
   ```
3. Install frontend dependencies and start the Vite dev server (proxies `/api` and `/health` to `http://localhost:5000`):
   ```bash
   npm --prefix web install
   npm --prefix web run dev
   ```
4. Open http://localhost:5173 in your browser.

## Running Tests

### Full .NET suite (Docker required for Testcontainers PostgreSQL)

Runs all unit tests, `NetArchTest` architecture boundary tests, and real PostgreSQL 16 + `pgvector` Testcontainers integration tests (`T1`–`T7`, `T10`–`T14`, hybrid search, outbox concurrency, and smoke tests):

```bash
dotnet test AuraMarket.sln --configuration Release
```

### Unit-only .NET suites (no Docker required)

```bash
dotnet test tests/AuraMarket.Governance.Tests --configuration Release
dotnet test tests/AuraMarket.Retrieval.Tests --configuration Release
```

- `AuraMarket.Governance.Tests` includes `ArchitectureTests` (`NetArchTest` enforcing `Retrieval` / `Governance` isolation), `VersionStateMachineTests`, and `PolicyGovernanceServiceTests`.
- `AuraMarket.Retrieval.Tests` covers `InputGuardTests`, `ActiveVersionGuardTests`, `CitationVerifierTests`, `GroundednessAndComposerTests`, and `PolicyQueryServiceTests`.

### Frontend Vitest & production build

```bash
npm --prefix web test -- --run
npm --prefix web run build
```

## Provider Modes & Configuration

Default configuration in [`src/AuraMarket.Api/appsettings.json`](src/AuraMarket.Api/appsettings.json) runs **100% deterministically offline** with no external API keys or local model servers. In offline default mode:

- Embeddings use `DeterministicHashEmbeddingProvider` (`384`-dim SHA-256 token hashing; `SeedData.SeedAsync` also uses the registered `IEmbeddingProvider`).
- Chat generation uses `ExtractiveMockChatProvider` (verbatim sentence extraction with `[n]` markers).
- Groundedness checking (`Providers:Groundedness = "Fake"`) enforces `NumberDurationVerifier` inside `AnswerComposer` (exact word/digit-boundary verification of numbers, currency amounts, percentages, and durations) plus `DeterministicPassThroughFakeJudge` (pass-through entailment fake unless `Providers:Groundedness = "Llm"` is enabled).
- Prompt-injection screening (`Providers:InputGuard = "Deterministic"`) runs `DeterministicPatternInputGuard` (queries) and `DeterministicPatternPolicyScanner` (chunk ingestion) using deterministic regex rules unless `Providers:InputGuard = "PromptShields"` is enabled (`PromptShieldsPolicyScanner` automatically batches requests to `<= 5` documents / `<= 10,000` characters).

| Config Key                         | Default                           | Supported Values / Notes                                                                                                                                                                                                                         |
| ---------------------------------- | --------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Database:AutoMigrateAndSeed`      | `false` (`true` in `Development`) | Gates automatic EF Core migrations and `SeedData.SeedAsync` on API startup outside `Development`                                                                                                                                                 |
| `Providers:Embedding`              | `"Deterministic"`                 | `"Deterministic"` or `"Ollama"` (`OllamaEmbeddingProvider`)                                                                                                                                                                                      |
| `Providers:Chat`                   | `"ExtractiveMock"`                | `"ExtractiveMock"` or `"OpenAiCompatible"` (`OpenAiCompatibleChatProvider`)                                                                                                                                                                      |
| `Providers:Groundedness`           | `"Fake"`                          | `"Fake"` (pass-through/scripted judge) or `"Llm"` (`LlmGroundednessJudge` YES/NO entailment); `AnswerComposer` always enforces `NumberDurationVerifier` upstream                                                                                 |
| `Providers:InputGuard`             | `"Deterministic"`                 | `"Deterministic"` (pattern-based `IInputGuard` + `IPolicyContentScanner`) or `"PromptShields"` (Azure AI Content Safety `PromptShieldsInputGuard` + `PromptShieldsPolicyScanner`)                                                                |
| `Embedding:Dimensions`             | `384`                             | Positive integer matching `policy_chunks.embedding` `vector(384)` and Ollama `all-minilm`                                                                                                                                                        |
| `Retrieval:MinCosineSimilarity`    | `0.2`                             | Range `[0.0, 1.0]`; floor in the `vec` CTE preventing unrelated active chunks from matching                                                                                                                                                      |
| `Retrieval:TopK`                   | `5`                               | Maximum chunks fused and returned to `ActiveVersionGuard` / `AnswerComposer`                                                                                                                                                                     |
| `Worker:Enabled`                   | `true`                            | Enables `IndexingWorker` background polling (`Worker:BatchSize` = `10`, `Worker:MaxAttempts` = `5`, `Worker:LeaseSeconds` = `120`, `Worker:PollIntervalMs` = `1000`, `Worker:MaxRetryBackoffSeconds` = `60`, `Worker:RetryBackoffScale` = `1.0`) |
| `Ollama:Endpoint`                  | `"http://localhost:11434"`        | Base URL for Ollama embedding (and fallback endpoint for `OpenAiCompatibleChat` / `LlmGroundednessJudge`)                                                                                                                                        |
| `Ollama:EmbeddingModel`            | `"all-minilm"`                    | Ollama embedding model (`384`-dim)                                                                                                                                                                                                               |
| `Ollama:ChatModel`                 | —                                 | Optional fallback model name if `OpenAiCompatibleChat:Model` / `LlmGroundednessJudge:Model` are omitted                                                                                                                                          |
| `OpenAiCompatibleChat:Endpoint`    | `"http://localhost:11434"`        | Chat completions base URI (falls back to `Ollama:Endpoint`)                                                                                                                                                                                      |
| `OpenAiCompatibleChat:ApiKey`      | —                                 | Optional Bearer token for OpenAI-compatible endpoints                                                                                                                                                                                            |
| `OpenAiCompatibleChat:Model`       | `"llama3.2"`                      | Chat model identifier (falls back to `Ollama:ChatModel`)                                                                                                                                                                                         |
| `OpenAiCompatibleChat:Temperature` | `0.0`                             | Sampling temperature passed to `/v1/chat/completions`                                                                                                                                                                                            |
| `LlmGroundednessJudge:Endpoint`    | `"http://localhost:11434"`        | Judge completions base URI (falls back to `OpenAiCompatibleChat:Endpoint` / `Ollama:Endpoint`)                                                                                                                                                   |
| `LlmGroundednessJudge:ApiKey`      | —                                 | Optional Bearer token (falls back to `OpenAiCompatibleChat:ApiKey`)                                                                                                                                                                              |
| `LlmGroundednessJudge:Model`       | `"llama3.2"`                      | Judge model identifier (falls back to `OpenAiCompatibleChat:Model` / `Ollama:ChatModel`)                                                                                                                                                         |
| `PromptShields:Endpoint`           | —                                 | Azure AI Content Safety base URI (required when `Providers:InputGuard = "PromptShields"`)                                                                                                                                                        |
| `PromptShields:ApiKey`             | —                                 | Azure `Ocp-Apim-Subscription-Key` header value (required when `Providers:InputGuard = "PromptShields"`)                                                                                                                                          |
| `PromptShields:ApiVersion`         | `"2024-09-01"`                    | Azure Content Safety API version query parameter                                                                                                                                                                                                 |

## Isolation Guard (Defense in Depth)

0. **Input & content guards (prompt injection):** `IInputGuard` screens incoming questions before search or LLM execution (`DeterministicPatternInputGuard` offline; Azure AI Content Safety Prompt Shields in `Infrastructure` via `Providers:InputGuard = "PromptShields"`) — flagged queries log a `QueryBlockedInputGuard` audit event and fail closed. `IPolicyContentScanner` also scans policy chunks at indexing time (`PromptShieldsPolicyScanner` batches up to `5` documents / `10,000` characters per call); flagged versions move to `IndexingFailed` (with sanitized `last_error` surfaced in the UI) and never become `Active`.
1. **SQL filter:** hybrid retrieval joins `policy_chunks` strictly against `active_policy_versions` (`WHERE v.state = 'Active'`) in both `vec` (cosine floor `MinCosineSimilarity = 0.2`) and `fts` (per-token `plainto_tsquery` OR-combined and weighted by `ts_rank`) branches fused via RRF.
2. **ActiveVersionGuard:** re-checks every candidate chunk against `active_policy_versions` before it reaches the LLM, dropping anything no longer `Active`.
3. **Citation check (deterministic, no LLM):** every citation in the answer must map to a retrieved, guarded chunk with a whitespace-normalized verbatim excerpt match; unknown citations and uncited sentences are stripped, and orphan citations are pruned.
4. **Groundedness & outage fail-closed check:** `AnswerComposer` enforces exact word-boundary number/currency/duration matching (`NumberDurationVerifier`) before delegating semantic entailment to `IGroundednessJudge` (`DeterministicPassThroughFakeJudge` offline, or `LlmGroundednessJudge` YES/NO entailment when `Providers:Groundedness = "Llm"` is configured); unsupported sentences are dropped and orphan citations pruned. External AI provider outages (`HttpRequestException`, timeouts, malformed payloads from `IInputGuard`, `IQueryEmbedder`, `IChatProvider`, or `IGroundednessJudge`) also log warnings and fail closed (`"No approved policy found"`, `citations: []`) instead of returning HTTP `500`.

## Architecture Decision Records (ADRs)

| ADR                            | Title                                                                                       | Decision Summary                                                                                                                                                                                                                                                                                                                                                     |
| ------------------------------ | ------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------- |
| [ADR-001](docs/adr/ADR-001.md) | Modular Monolith vs Microservices & Strict Project Boundaries                               | Single .NET 9 modular monolith with `NetArchTest`-enforced isolation (`Retrieval -> Contracts` only), `IVersionActivationPort` shared-DB exception for `Ingestion`, external AI clients in `Infrastructure`, and `web/` UI.                                                                                                                                          |
| [ADR-002](docs/adr/ADR-002.md) | Single PostgreSQL 16 + pgvector Store vs Separate Vector Database                           | Store governance state, outbox, append-only audit log (`tr_policy_audit_events_append_only` + `ON DELETE RESTRICT`), and `vector(384)` chunks in one ACID PostgreSQL 16 database so retrieval joins directly to `active_policy_versions` with zero dual-store sync window.                                                                                           |
| [ADR-003](docs/adr/ADR-003.md) | Transactional Outbox & Activate-Only-After-Indexing + Lease/Dead-Letter Lifecycle           | Atomically enqueue `VersionApproved` on approval (`Author`/`LastEditedBy`/`SubmittedBy` 4-eyes), process chunking/scanning/embedding outside DB locks via 1-item `FOR UPDATE SKIP LOCKED` + `locked_until` + `lease_token` fencing, activate in one Tx 2 (`Superseded` before `Active`), and dead-letter to `IndexingFailed` with sanitized `last_error` categories. |
| [ADR-004](docs/adr/ADR-004.md) | Zero-Downtime Blue-Green Re-Indexing & Vector Indexing (Future Work)                        | Exclude bulk `ReindexService` from MVP; document target zero-downtime `embedding_generation` + `active_embedding_generation` dual-indexing, atomic pointer-flip cutover/rollback, and future pgvector HNSW/IVFFlat (`ef_search` / iterative scan) tuning.                                                                                                            |
| [ADR-005](docs/adr/ADR-005.md) | Multi-Layer Defense-in-Depth Query & Ingestion Guard Pipeline                               | Fail-closed pipeline combining Layer 0 prompt-injection guards (`IInputGuard` / batched `IPolicyContentScanner`), Layer 1 `active_policy_versions` SQL join, Layer 2 `ActiveVersionGuard`, Layer 3a/3b deterministic `CitationVerifier`, Layer 3c `NumberDurationVerifier` in `AnswerComposer` + `IGroundednessJudge`, and fail-closed provider outage handling.     |
| [ADR-006](docs/adr/ADR-006.md) | Deterministic Offline Test Providers vs Configurable Production AI Clients                  | Keep pure domain abstractions and deterministic offline fakes in `Ingestion`/`Retrieval` while isolating `Ollama`, `OpenAiCompatible`, `LlmGroundednessJudge`, and Azure `PromptShields` clients in `Infrastructure/Providers/` and seeding via `IEmbeddingProvider`.                                                                                                |
| [ADR-007](docs/adr/ADR-007.md) | Hybrid Search via PostgreSQL FTS (`tsvector` + `ts_rank`) + RRF vs ParadeDB BM25 / Reranker | Combine pgvector cosine similarity and PostgreSQL `to_tsvector` + per-token `plainto_tsquery` OR (`                                                                                                                                                                                                                                                                  | `) + `ts_rank`via`FULL OUTER JOIN` Reciprocal Rank Fusion (`1 / (60 + rk)`), deferring ParadeDB BM25 and neural rerankers. |

## Trade-offs

- **Modular monolith over microservices.** Clear module boundaries and one deployment, with no network calls or distributed transactions between governance and retrieval. Modules can be split out later if needed ([ADR-001](docs/adr/ADR-001.md)).
- **Postgres + pgvector over SQLite + in-memory index.** Chunks and approval state live in one database, so a single query joins vectors to the currently active version inside one transaction ([ADR-002](docs/adr/ADR-002.md)). The cost: Docker/PostgreSQL is required locally and in CI, and Postgres FTS lacks BM25 length normalization.
- **Activate only after indexing (outbox).** New approvals aren't live immediately; if the worker is down, answers remain stale (`v1`) rather than empty or wrong ([ADR-003](docs/adr/ADR-003.md)).
- **One in-progress version per policy, enforced in the DB.** `ux_policy_versions_one_in_progress` closes the concurrent-approval hole where two officers approving different versions could race, while enforcing the one-draft rule.
- **No bulk re-indexing or cross-encoder reranker in MVP.** Active-only bulk rebuilds (`ReindexService`) were excluded to keep MVP scope focused; blue-green re-indexing is documented in [ADR-004](docs/adr/ADR-004.md).

## Known Limitations & Failure Modes

- **Background worker down or delayed indexing:** New approvals remain in `ApprovedIndexing`. Queries continue serving the previous `Active` version (never serving unindexed or half-indexed revisions), while the Compliance Console displays `"ApprovedIndexing"` (`"Indexing..."`) live until `IndexingWorker` completes.
- **Poisoned or permanently failing ingestion jobs (`IndexingFailed`):** After `MaxAttempts = 5` retries with exponential backoff—or immediately when `IPolicyContentScanner` detects indirect prompt injection or empty chunk output—the version transitions to terminal `IndexingFailed`, releasing the `ux_policy_versions_one_in_progress` slot while preserving any prior `Active` version. Recovery today requires the merchant to create a new `Draft`; automated failure alerting metrics and an admin `"Retry indexing"` endpoint (`IndexingFailed -> ApprovedIndexing`) are future work.
- **Fail-closed strictness on paraphrases:** `CitationVerifier` requires verbatim (whitespace-normalized) excerpt matches and `NumberDurationVerifier` requires exact number/currency/duration tokens. Valid LLM paraphrases (for example, rewording `"14 days"` as `"two weeks"`) may be dropped, trading recall for zero ungrounded assertions (`"No approved policy found"`).
- **Offline hashing embedder & FTS recall:** `DeterministicHashEmbeddingProvider` hashes exact `[a-z0-9\-]+` tokens into 384 dimensions and has weak synonym/semantic recall compared to dense neural embeddings (`Ollama` `all-minilm` or `OpenAI`). Hybrid search converts each whitespace token via `plainto_tsquery('english', tok)` and joins them with `|` (`OR`), so natural-language questions containing extra conversational words still match exact keywords/codes (ranked by `ts_rank` + RRF), though pure synonym queries without shared stems still benefit from dense neural embeddings.
- **Exact sequential pgvector scan at MVP scale:** `policy_chunks.embedding` currently executes an exact sequential cosine scan (`WHERE (1.0 - (c.embedding <=> @queryVector)) >= @minCosineSimilarity`), which gives exact recall and sub-millisecond speed at seed/MVP catalog scale; future growth to tens of thousands of chunks should add a pgvector HNSW (or IVFFlat) index tuned with `hnsw.ef_search` and iterative scan alongside [ADR-004](docs/adr/ADR-004.md) blue-green re-indexing.
- **External AI provider outages fail closed:** When configured external providers (`PromptShields`, `Ollama`, `OpenAiCompatible`, `LlmGroundednessJudge`) fail with network errors, timeouts, or malformed payloads, `/api/query` logs a warning and degrades cleanly to `"No approved policy found"` (`citations: []`, HTTP `200`) rather than exposing upstream failures or serving unverified chunks.
- **Database `now()` vs server/client clock skew:** Persistent governance and outbox timestamps (`approved_at`, `activated_at`, `created_at`) are generated by PostgreSQL `now()`, whereas `PolicyQueryService` stamps `retrievalSnapshotAt` from the API host clock (`IRetrievalClock` / `SystemClock`), not the browser client. Browser clock skew never affects governance or retrieval timestamps, though minor clock drift between the API container and PostgreSQL host is possible if running on separate hosts.
- **Simulated `X-Aura-Role` / `X-Aura-Actor` auth trust boundary:** Role enforcement and the four-eyes check (`approver != author` -> `403 Forbidden`) operate on `X-Aura-Role` and `X-Aura-Actor` request headers so evaluators can switch roles in the UI. Without external JWT/mTLS authentication in front of the API, callers can spoof those headers; server-side four-eyes guarantees hold only insofar as caller identity is authenticated upstream.
- **Concurrent `Activate` vs `Revoke` race behavior:** AuraMarket guarantees `"Active as of retrieval"` rather than locking rows across LLM generation. If an active version is superseded or revoked between Layer 1 search and Layer 2 (`ActiveVersionGuard`), the query safely drops those chunks and fails closed (`"No approved policy found"`), and subsequent queries reflect the new active or revoked state.

## AI Usage

AI assistants were used transparently across design, planning, implementation, verification, and review, with human oversight and verification gates at each milestone:

- **Design & Architecture Refinement (Claude Mobile / Opus + Human):** Interactive voice discussions produced the initial specification (`docs/AuraMarket-Policy-RAG.md`) and two rounds of design/diagram review (Steps 2, 4, 6, 8, 10, 11, 13), surfacing the 7 core concurrency, isolation, security, and scope refinements (partial unique index concurrency, `ApprovedIndexing`/`IndexingFailed` lifecycle, Layer 0 prompt-injection guards, `ActiveVersionGuard`, `NumberDurationVerifier`, `IVersionActivationPort` boundary documentation, and `ADR-004` blue-green re-indexing scope).
- **Planning & Flow Diagrams (Gemini 4 Neon + Superpowers Skills):** Translated the approved spec into a concrete task-by-task implementation plan (`docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`) and Mermaid flow diagrams (`docs/diagrams.md`) using `writing-plans` and `receiving-code-review`.
- **Implementation, TDD & Code Review (Subagent-Driven Development):** Individual vertical slices (`AURA-2` through `AURA-8`) were implemented incrementally with TDD (xUnit unit tests, `NetArchTest` architecture tests, Testcontainers PostgreSQL + pgvector integration tests, and React Testing Library / Vitest component tests) and reviewed by automated code-review subagents that caught real concurrency/UI race bugs (for example, `IndexingRepository` lock ordering to prevent `40P01` deadlocks and `ComplianceConsole` async filter race guards).
- **Human Verification Checkpoints:** Human review gates approved the specification, implementation plan, and architecture diagrams at each design milestone (Steps 1–13), alongside automated CI and local test verification (`dotnet test`, Vitest, and `docker compose`).
