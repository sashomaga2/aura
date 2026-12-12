# AuraMarket — Governed Policy Management & RAG Query

Policy RAG where retrieval only uses the single currently approved, active version of each merchant policy.

## Steps

1. **Human review** of the brief.
2. **Jira epic (voice):** Claude Mobile (Opus) + human create the epic in a voice discussion (`docs/AuraMarket-Policy-RAG.md`).
3. **Plan:** Gemini 4 Neon builds an implementation plan from the epic using the Superpowers `writing-plans` skill (`docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`).
4. **Plan review:** Claude Opus + human review the implementation plan against the epic and README.
5. **Plan fixes:** Gemini 4 Neon evaluates and applies the review fixes using the Superpowers `receiving-code-review` skill.
6. **Plan approval:** Claude Opus + human review and approve the updated plan.
7. **Flow diagrams:** Gemini 4 Neon creates detailed architecture and flow diagrams (`docs/diagrams.md`).
8. **Diagram review:** Claude Opus + human review the diagrams against the plan and epic.
9. **Diagram fixes:** Gemini 4 Neon evaluates and applies the review fixes across diagrams, plan, epic, and README using the Superpowers `receiving-code-review` skill.
10. **Diagram approval:** Claude Opus + human review and approve the updated diagrams.
11. **Deep diagram review (voice):** Human reviews the diagrams in a voice discussion with Claude Mobile (Opus), identifying 7 architecture, concurrency, safety, and scope refinements.
12. **Second-round fixes:** Gemini 4 Neon evaluates and applies all 7 fixes across diagrams, plan, epic, and README using the Superpowers `receiving-code-review` skill.
13. **Final design approval:** Claude Opus + human review and approve the updated diagrams, plan, epic, and README.

## Architecture

Modular monolith with separate projects:

- **Api**: ASP.NET Core host, endpoints, validation, ProblemDetails.
- **Governance**: policies, versions, state machine, approvals, audit log.
- **Ingestion**: chunking, outbox worker, indirect-injection scan, and embedding/scanner ports + deterministic fakes.
- **Retrieval**: query service, Layer 0 input guard, active-version guard, citation/number rules, answer composer, citations.
- **Infrastructure**: EF Core, Postgres + pgvector, outbox, DB repositories, and external AI provider clients (`Ollama`, `OpenAI-compatible`, Azure `PromptShields`).
- **Contracts**: DTOs shared by API and UI.

Retrieval never references Governance internals. It reads only `policy_chunks` joined to the active-versions view (never `policy_versions`), and an architecture test enforces this.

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

See [docs/diagrams.md](docs/diagrams.md) for all flow diagrams (state machine, outbox ingestion, and prompt-to-response defense in depth).

## Isolation guard (defense in depth)

0. **Input & content guards (prompt injection):** `IInputGuard` screens incoming questions before search or LLM execution (`DeterministicPatternInputGuard` offline; Azure AI Content Safety Prompt Shields in `Infrastructure` via config) — flagged queries log a security audit event and fail closed. `IPolicyContentScanner` also scans policy chunks at indexing time; flagged versions move to `IndexingFailed` (`last_error` surfaced in the UI) and never become `Active`.
1. **SQL filter:** the retrieval query only joins chunks of the `Active` version.
2. **ActiveVersionGuard:** re-checks every candidate chunk against the active-versions view before it reaches the LLM, and drops anything not `Active`.
3. **Citation check (deterministic, no LLM):** every citation in the answer must map to a retrieved, guarded chunk with a verbatim excerpt match; unknown citations and uncited sentences are stripped, and orphan citations are pruned.
4. **Groundedness check:** `IGroundednessJudge` enforces exact number/duration matching by default offline (pass-through fake judge) and runs the LLM entailment judge (`Infrastructure`) when `Providers:Groundedness = "Llm"` is configured; unsupported sentences are dropped and orphan citations pruned. If none remain → "No approved policy found".

## Trade-offs

- **Modular monolith over microservices.** Clear module boundaries and one deployment, with no network calls or distributed transactions between governance and retrieval. Modules can be split out later if needed.
- **Postgres + pgvector over SQLite + in-memory index.** Chunks and approval state live in one database, so a single query joins vectors to the currently active version inside one transaction. It can never return a draft or superseded version. A separate vector store would have to be kept in sync, and while the two were out of sync a stale or draft version could slip through. The cost: you need Docker to run it, and Postgres full-text search isn't as accurate as BM25.
- **Activate only after indexing (outbox).** New approvals aren't live immediately. If the worker is down, data is stale but never wrong.
- **One in-progress version per policy, enforced in the DB - unique index.** This closes the concurrent-approval hole, where two officers approving different versions could both succeed. It also enforces the one-draft rule.
- **Fail closed.** The system may sometimes say "No approved policy found" during transitions, in exchange for never giving a wrong answer.
- **Precise guarantee.** A version is "Active as of retrieval". A revoke landing after retrieval shows up on the next query. Locking across generation isn't worth the cost.
- **External AI clients isolated in Infrastructure.** Domain modules (`Governance`, `Ingestion`, `Retrieval`) keep only interfaces, rules, and deterministic test fakes; `Infrastructure` owns all external HTTP clients (`OllamaEmbeddingProvider`, `OpenAiCompatibleChatProvider`, `LlmGroundednessJudge`, Azure `PromptShields`).
- **Mock embedder/LLM/guards by default.** Tests are deterministic and offline, though semantic recall and pattern-based prompt guards are weaker than real models. Real providers (including Azure Prompt Shields) switch on in config.
- **No bulk re-indexing or cross-encoder reranker.** Active-only bulk rebuilds (`ReindexService`) were cut to stay strictly aligned with the brief; blue-green re-indexing for future embedding migrations is documented in `ADR-004`. `IndexingFailed` surfaces attempt counts and `last_error` in the UI with manual new-draft recovery (alerting and admin retry are noted as future work).
- **Keyword search inside Postgres, not true BM25.** Hybrid search uses Postgres built-in full-text search (`tsvector` + `ts_rank`), merged with vector results via reciprocal rank fusion. It catches exact terms like "30 days" or RMA codes that vectors miss. `ts_rank` isn't exactly BM25, but it's close enough. True BM25 (ParadeDB `pg_search` extension) was skipped as unnecessary for this scope. Hybrid search is added only after the isolation tests pass.
- **Deterministic citation check.** Every citation must map to a retrieved, guarded chunk with a verbatim excerpt match; uncited sentences are dropped.
- **Groundedness check (configurable LLM judge).** Each cited sentence must be backed by its cited chunk and numbers/durations must match exactly (behind `IGroundednessJudge`). Offline default enforces exact number/duration matching with a deterministic fake judge; real LLM entailment runs when `Providers:Groundedness = "Llm"` is enabled in config.
