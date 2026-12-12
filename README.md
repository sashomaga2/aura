# AuraMarket — Governed Policy Management & RAG Query

Policy RAG where retrieval only uses the single currently approved, active version of each merchant policy.

## Steps

1. **Human review** of the brief.
2. **Jira epic:** Claude Opus + human create the epic through a voice discussion (`docs/AuraMarket-Policy-RAG.md`).
3. **Plan:** Gemini 4 Neon builds an implementation plan from the epic using the Superpowers `writing-plans` skill (`docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`).
4. **Plan review:** Claude Opus + human review the implementation plan against the epic and README.
5. **Plan fixes:** Gemini 4 Neon evaluates and applies the review fixes using the Superpowers `receiving-code-review` skill.
6. **Plan approval:** Claude Opus + human review and approve the updated plan.
7. **Flow diagrams:** Gemini 4 Neon creates detailed architecture and flow diagrams (`docs/diagrams.md`).
8. **Diagram review:** Claude Opus + human review the diagrams against the plan and epic.
9. **Diagram fixes:** Gemini 4 Neon evaluates and applies the review fixes across diagrams, plan, epic, and README using the Superpowers `receiving-code-review` skill.
10. **Diagram approval:** Claude Opus + human review and approve the updated diagrams.

## Architecture

Modular monolith with separate projects:

- **Api**: ASP.NET Core host, endpoints, validation, ProblemDetails.
- **Governance**: policies, versions, state machine, approvals, audit log.
- **Ingestion**: chunking, embedding, indexing worker (outbox consumer).
- **Retrieval**: query service, active-version guard, answer composer, citations.
- **Infrastructure**: EF Core, Postgres + pgvector, outbox, providers.
- **Contracts**: DTOs shared by API and UI.

Retrieval never references Governance internals. It reads only `policy_chunks` joined to the active-versions view (never `policy_versions`), and an architecture test enforces this.

See [docs/diagrams.md](docs/diagrams.md) for Mermaid diagrams covering architecture boundaries, the version state machine, outbox ingestion, hybrid retrieval + 4-layer guard, and atomic re-indexing.

## Isolation guard (defense in depth)

1. **SQL filter:** the retrieval query only joins chunks of the Active version.
2. **ActiveVersionGuard:** re-checks every candidate chunk against the active-versions view before it reaches the LLM, and drops anything not Active.
3. **Citation check (deterministic, no LLM):** every citation in the answer must map to a retrieved, guarded chunk with a verbatim excerpt match; unknown citations and uncited sentences are stripped.
4. **Groundedness check:** `IGroundednessJudge` enforces exact number/duration matching by default offline (pass-through fake judge) and runs the LLM entailment judge when `Providers:Groundedness = "Llm"` is configured; unsupported sentences are dropped. If none remain → "No approved policy found".

## Trade-offs

- **Modular monolith over microservices.** Clear module boundaries and one deployment, with no network calls or distributed transactions between governance and retrieval. Modules can be split out later if needed.
- **Postgres + pgvector over SQLite + in-memory index.** Chunks and approval state live in one database, so a single query joins vectors to the currently active version inside one transaction. It can never return a draft or superseded version. A separate vector store would have to be kept in sync, and while the two were out of sync a stale or draft version could slip through. The cost: you need Docker to run it, and Postgres full-text search isn't as accurate as BM25.
- **Activate only after indexing (outbox).** New approvals aren't live immediately. If the worker is down, data is stale but never wrong.
- **One in-progress version per policy, enforced in the DB - unique index.** This closes the concurrent-approval hole, where two officers approving different versions could both succeed. It also enforces the one-draft rule.
- **Fail closed.** The system may sometimes say "No approved policy found" during transitions, in exchange for never giving a wrong answer.
- **Precise guarantee.** A version is "Active as of retrieval". A revoke landing after retrieval shows up on the next query. Locking across generation isn't worth the cost.
- **Mock embedder/LLM by default.** Tests are deterministic and offline, but semantic search quality is weaker. Real providers can be switched on in config.
- **No cross-encoder reranker.** It doesn't help isolation, version transitions or citations. Left as a future improvement.
- **Keyword search inside Postgres, not true BM25.** Hybrid search uses Postgres built-in full-text search (`tsvector` + `ts_rank`), merged with vector results via reciprocal rank fusion. It catches exact terms like "30 days" or RMA codes that vectors miss. `ts_rank` isn't exactly BM25, but it's close enough. True BM25 (ParadeDB `pg_search` extension) was skipped as unnecessary for this scope. Hybrid search is added only after the isolation tests pass.
- **Deterministic citation check.** Every citation must map to a retrieved, guarded chunk with a verbatim excerpt match; uncited sentences are dropped.
- **Groundedness check (configurable LLM judge).** Each cited sentence must be backed by its cited chunk and numbers/durations must match exactly (behind `IGroundednessJudge`). Offline default enforces exact number/duration matching with a deterministic fake judge; real LLM entailment runs when `Providers:Groundedness = "Llm"` is enabled in config.
