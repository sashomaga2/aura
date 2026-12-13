# AuraMarket — Consolidated Review Comments (Spec, Plan, Diagrams & Code)

This document archives every review finding, alignment check, and resulting fix across the AuraMarket design and implementation lifecycle (`main`), ordered chronologically.

---

## 1. Spec Review & Alignment Decisions (Steps 1–2)

*Context: Initial human review and Claude Mobile (Opus) voice spec vs `README.md` (`c1b57cb`, `4d21f9e`, `68b8a23`).*

1. **Move spec into `docs/`:** Move the initial spec/epic file from the repository root into `docs/AuraMarket-Policy-RAG.md`.
2. **Rename deliverable from Jira epic to Spec:** Rename the Step 2 reference from "Jira epic" to "Spec (voice)" to match the actual specification artifact (`68b8a23`).
3. **Deterministic citation check (no LLM):** Specify that citation verification (`ref` validity, active-chunk check, and normalized verbatim excerpt matching) is deterministic in code without an LLM call.
4. **LLM-backed groundedness check:** Add groundedness entailment checking backed by an LLM judge interface (`IGroundednessJudge`, with deterministic offline number/duration verification + pass-through fake).
5. **Add Hybrid Search to Spec:** Require PostgreSQL full-text search (`tsvector` + `ts_rank`) combined with `pgvector` cosine similarity via Reciprocal Rank Fusion (RRF), added after vector isolation tests pass.

**Resolution:** All 5 items incorporated into [docs/AuraMarket-Policy-RAG.md](AuraMarket-Policy-RAG.md) and [README.md](../README.md) (`c1b57cb`, `68b8a23`).

---

## 2. Implementation Plan Review (Steps 4–6)

*Reviewer: Claude Opus + human · Target: `docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`, `docs/AuraMarket-Policy-RAG.md`, `README.md` · Resolved in `f3f3379`.*

### Must Fix

1. **No relevance threshold (T5 and T11 cannot pass):**
   - Vector search always returns the `k` nearest `Active` chunks even when unrelated to the question. Queries for text only present in rejected `v3` or draft-only `"RMA-999"` pull unrelated `Active` chunks and answer from them instead of failing closed (`"No approved policy found"`).
   - *Fix:* Enforce a configurable minimum cosine similarity floor in the vector branch (`Retrieval:MinCosineSimilarity`, default `0.2`). *(An initial suggestion to also apply a score floor after RRF was retracted in the Round 1 diagram review below because RRF scores are rank-based.)*
2. **Activation transaction can violate its own partial unique index:**
   - EF Core does not guarantee `UPDATE` statement ordering inside a single `SaveChanges()`. Writing `new version = Active` before `old version = Superseded` triggers PostgreSQL `23505` because partial unique indexes are non-deferrable.
   - *Fix:* Use explicit SQL in a deterministic order (or two ordered steps inside one transaction) superseding existing `Active` before activating the new version.
3. **T7 concurrency test setup is impossible as originally written:**
   - With `ux_policy_versions_one_in_progress`, `v2` and `v3` cannot both exist in `InReview`, making concurrent approvals of `v2` and `v3` unconstructible.
   - *Fix:* Split T7 into two tests:
     - (a) Creating or submitting `v3` while `v2` is in progress returns `409 Conflict` (partial unique index).
     - (b) Two compliance officers approving the same `v2` simultaneously return one `200 OK` and one `409 Conflict` (`xmin` optimistic concurrency).
4. **Flaky integration tests (background worker, parallel DB state, vector dimensions):**
   - **Worker timing:** The hosted `IndexingWorker` inside `WebApplicationFactory` can index `v2` before `T2` checks that `ApprovedIndexing` still serves `v1`. *Fix:* Add `Worker:Enabled=false` for tests and invoke `IndexingWorker.ProcessOneCycleAsync` explicitly.
   - **Parallel xUnit DB interference:** Shared seeded counts (`Active = 9`) break across parallel test classes. *Fix:* Give each test a unique `merchantId` and use relative/scoped assertions.
   - **Vector dimension mismatch:** `vector(384)` mismatches `nomic-embed-text` (768 dims). *Fix:* Use a 384-dim Ollama model (`all-minilm`) and drive dimensions via config/migration.

### Should Fix

5. **`approved_at` set in two places:** Setting `COALESCE(approved_at, now())` during activation masks bugs where approval failed to record `approved_at`. *Fix:* Set `approved_at` only at approval and add a separate `activated_at` column set at activation.
6. **Offline groundedness transparency:** Offline mode runs a deterministic number/duration + pass-through judge unless configured otherwise. *Fix:* Clarify in README/docs that the offline default checks exact numbers/durations with pass-through entailment while `Providers:Groundedness = "Llm"` enables the LLM entailment judge.
7. **One-chunk-at-a-time indexing writes:** Partial chunk insertion on crash leaves incomplete chunks for a version. *Fix:* Compute all chunks in memory and delete + insert them atomically in one transaction.
8. **Re-indexing race with supersede:** Reading `Active` versions before replacing chunks risks modifying a version superseded concurrently. *Fix:* Re-check `state = 'Active'` inside the replacement transaction (`SELECT ... FOR SHARE`).
9. **T6 parallel load adjustments:** 200 concurrent queries exceed Npgsql's default pool of 100 (`SemaphoreSlim(32)` or pool config), and queries landing right after activation but before/during statement visibility may validly return `"No approved policy found"` alongside `{v1}` or `{v2}`.

### Nits

10. **Long transaction lock in outbox claiming:** Holding `FOR UPDATE SKIP LOCKED` across slow HTTP/Ollama embedding keeps locks open too long. *Fix:* Use a short lease (`locked_until`) instead of keeping the claim transaction open across embedding.
11. **Spoofable actor header limitation:** `X-Aura-Role` / `X-Aura-Actor` demo headers can be forged by callers, so server-side four-eyes enforcement holds only as far as headers are trusted; document under Known Limitations.

**Resolution:** Applied across plan, spec, and README in commit `f3f3379` (`docs: add reviewed implementation plan and update README/epic`).

---

## 3. Flow Diagrams Review — Round 1 (Steps 7–10)

*Reviewer: Claude Opus + human · Target: `docs/diagrams.md` · Resolved in `181698f`.*

### Real Problems

1. **Policies could get permanently stuck in `ux_policy_versions_one_in_progress`:**
   - An abandoned `Draft` or continually failing `ApprovedIndexing` version blocked every future version of that policy forever.
   - *Fix:* Add `Draft -> Withdrawn` (plus `InReview -> Withdrawn`) and `ApprovedIndexing -> IndexingFailed` after `MaxAttempts` to free the in-progress slot.
2. **Wrong dependency arrows in Diagram 1:**
   - Sharing a box between `Contracts` and `Infrastructure` implied `Governance` and `Retrieval` depended on `Infrastructure`.
   - *Fix:* Split the boxes so `Infrastructure` points to `Governance`, `Ingestion`, and `Retrieval`; all modules point to `Contracts`; and `Api` points to `Infrastructure` for DI.
3. **Inaccurate Retrieval SQL label:**
   - `active_policy_versions` was described as the sole table/object read, omitting `policy_chunks`.
   - *Fix:* Label accurately: *"Retrieval reads `policy_chunks JOIN active_policy_versions`, never `policy_versions`."*
4. **Activation bypassing `VersionStateMachine`:**
   - Diagram 3 updated `policy_versions` and audit rows directly from Ingestion without `Governance`.
   - *Fix:* Route activation and indexing-failure transitions through `Governance`'s `IVersionActivationPort` inside the shared transaction and document the modular-monolith trade-off in `ADR-001`.

### Simplify

5. **Merge Tx 2 and Tx 3 in Diagram 3:** Combine chunk delete/insert, superseding `v1`, and activating `v2` into a single atomic transaction (eliminating intermediate crash states and the separate chunk-count mismatch check).

### Smaller Fixes

6. **Label CTEs as Layer 1** in Diagram 4 (matching numbered Layers 2–4).
7. **Show merchant filter in both CTEs** (`vec` and `fts`) in Diagram 4.
8. **Prune orphan citations** when groundedness or coverage drops sentences, preventing citations whose text is absent from the returned answer.
9. **Retract RRF post-score floor:** Remove the post-RRF threshold recommendation (since rank-based `1/(60+rk)` scores peak around `0.033`); enforce cosine similarity floor in `vec` and `@@` match in `fts`.
10. **Fix Diagram 5 `par` block:** Include both parallel branches (`re-index` and `200 concurrent queries (test)`) and remove implementation-level `SemaphoreSlim(32)` label from the architecture diagram.
11. **Escape semicolon in Mermaid note:** Replace `;` with `,` inside Diagram 3 notes so Mermaid sequence parsers do not truncate notes.
12. **Remove literal quotes on Mermaid state transitions:** Strip quotes around transition labels in Diagram 2.

**Resolution:** All 12 items applied to `docs/diagrams.md`, plan, spec, and README in commit `181698f` (`docs: add reviewed Mermaid flow diagrams and sync plan/epic/README`).

---

## 4. Deep Diagram Review — Round 2 (Voice Discussion, Steps 11–13)

*Reviewers: Human + Claude Mobile (Opus) on Dec 12, 2026 (`AuraMarket_diagram_review_fixes.pdf`) · Resolved in `8115763`.*

1. **Move external AI clients into `AuraMarket.Infrastructure`:** Move `OllamaEmbeddingProvider`, `OpenAiCompatibleChatProvider`, and `LlmGroundednessJudge` out of `Ingestion` / `Retrieval` into `Infrastructure/Providers/`, leaving interfaces, business rules (`NumberDurationVerifier`, `CitationVerifier`, `ActiveVersionGuard`, `AnswerComposer`, `VersionStateMachine`), and deterministic test fakes in domain modules (matching Spec §5.1).
2. **Remove `ReindexService` (scope cut):** Remove out-of-brief bulk Active rebuild (`ReindexService`, `POST /api/admin/reindex`, Diagram 5, `AURA-6`, `T8`) and convert `ADR-004` into a proposed future-work design for zero-downtime blue-green re-indexing (`embedding_generation` + `active_embedding_generation` atomic flip).
3. **Add prompt-injection input & content guards (Layer 0):**
   - **Direct injection:** Add `IInputGuard` called by `PolicyQueryService` immediately after validation (`DeterministicPatternInputGuard` offline; Azure Prompt Shields in `Infrastructure` via `Providers:InputGuard = "PromptShields"`), failing closed + writing an audit row without invoking search or LLM.
   - **Indirect injection:** Add `IPolicyContentScanner` scanning chunks before Tx 2 (`IndexingFailed` on detection, leaving prior `Active` untouched).
4. **Fix Tx 2 activation race:** Acquire `SELECT ... FOR UPDATE` on `@v2` first inside Tx 2, handle idempotent `Active` / non-approved cases cleanly, run `IVersionActivationPort` state checks inside Tx 2, supersede `Active` with `AND id <> @v2`, activate with affected-row `== 1` check, and add a concurrent Tx 2 test.
5. **Fix `ux_policy_versions_one_active` partial unique index:** Because partial unique indexes cannot join `policies`, enforce `policies: UNIQUE (merchant_id, policy_type)` paired with `CREATE UNIQUE INDEX ux_policy_versions_one_active ON policy_versions (policy_id) WHERE state = 'Active'`.
6. **Unify state names between code, DB, diagrams, and UI:** Store exact enum strings (`ApprovedIndexing`, `IndexingFailed`, etc.) in PostgreSQL with a 9-state `CHECK` constraint (`ck_policy_versions_state`) and `ux_policy_versions_one_in_progress`.
7. **Show `IndexingFailed` with attempt count & `LastIndexingError` in UI:** Add `LastIndexingError` and `IndexingAttempts` to `VersionDto`, render a red `"Indexing failed"` badge in Compliance Console, record failure audit rows, and document future-work alerting + admin `"Retry indexing"`.

**Resolution:** Applied across `docs/diagrams.md`, `docs/superpowers/plans/2026-12-11-auramarket-policy-rag.md`, `docs/AuraMarket-Policy-RAG.md`, and `README.md` in commit `8115763`.

---

## 5. Internal SDD Task & Whole-Branch Reviews (Step 14)

*Executed automatically during `subagent-driven-development` on `feat/auramarket-mvp` across Tasks 1–9 (`10c7f5d`, `9e1717b`, `f3d065c`, `2969e52`).*

- **Task 1 Fix (`10c7f5d`):** `PostgresFixture` needed `builder.UseSetting(...)` instead of `ConfigureAppConfiguration` because `Program.cs` reads `ConnectionStrings:DefaultConnection` and `Worker:Enabled` during startup configuration before `Build()`.
- **Task 4 Fix (`9e1717b`):** Unified lock order (`policy_versions` -> `outbox_messages`) between `ReplaceChunksAndActivateTransactionAsync` and `MarkOutboxFailedOrDeadLetterAsync` to eliminate `40P01` deadlocks, and drained seeded/prior outbox rows in backoff integration tests.
- **Task 8 Fix (`f3d065c`):** Added monotonic request sequence + unmount guards in `ComplianceConsole.tsx` against out-of-order responses during fast policy switching, merchant filter changes, and 1s polling; prevented filtered Compliance policy lists from narrowing `SupportQuery` / `LeakCheckDemo` dropdowns in `App.tsx`.
- **Final SDD Whole-Branch Fix Wave (`2969e52`):** Added `npm --prefix web test -- --run` to `.github/workflows/ci.yml` (`npm ci`), updated `SeedData` to reuse `MarkdownPolicyChunker` instead of splitting headings into standalone chunks, and stripped inline `[n]` markers in `LlmGroundednessJudge.BuildUserPrompt` via shared `TextVerificationHelpers.StripCitationMarkers`.

---

## 6. Full Code Review (Steps 15–16)

*Reviewers: Claude Opus + human (`@Aleks Mar`) on Dec 13, 2026 against `feat/auramarket-mvp` at `2969e52` · All 7 diagram-review fixes confirmed landed · Resolved in `78f80b8`, `98761a2`, `6ad5b25`.*

### Must Fix (#1–#4)

1. **Support agents can read drafts (`GovernanceEndpoints.cs`, `web/src/App.tsx`):**
   - *Finding:* `SupportAgent` was permitted on `GET /api/policies`, `GET /api/policies/{id}`, and diff endpoints (returning full `Draft`/`InReview` content), and the Support UI called `listPolicies()` solely to populate the merchant dropdown.
   - *Fix (`78f80b8`):* Removed `SupportAgent` from all three governance read routes, added `GET /api/merchants` backed strictly by `active_policy_versions` (`RetrievalRepository.GetActiveMerchantsAsync`), switched the UI Support tab to `GET /api/merchants`, and added `403`/`200` integration + Vitest tests.
2. **Hybrid search effectively ran vector-only for natural-language questions (`RetrievalRepository.cs`):**
   - *Finding:* Passing whole questions to `websearch_to_tsquery` `AND`ed every content token (`rma & code & damag & box`), failing on real questions even when a key code like `RMA-777` matched.
   - *Fix (`6ad5b25`):* Added a `tsq` CTE splitting tokens via `regexp_split_to_table` + `plainto_tsquery('english', tok)`, keeping hyphenated terms atomic and `OR`-joining non-empty lexemes weighted by `ts_rank(...) DESC` inside the `active_policy_versions`-joined RRF query, with full-sentence regression tests.
3. **Seeded policies used deterministic hash vectors even when Ollama was enabled (`SeedData.cs`):**
   - *Finding:* `SeedData` called `ComputeDeterministicEmbedding` directly regardless of `Providers:Embedding`.
   - *Fix (`98761a2`):* Updated `SeedData.SeedAsync` to accept and embed through the registered `IEmbeddingProvider` (wired from `Program.cs` with `DeterministicHashEmbeddingProvider` fallback) and verified via an isolated database smoke test using a stub non-hash embedder.
4. **Prompt Shields scan failed on policies > 5 chunks or > 10,000 chars (`PromptShieldsPolicyScanner.cs`):**
   - *Finding:* Sending all chunks in one HTTP call violated Azure Prompt Shields API limits (`<= 5` documents and `<= 10,000` chars).
   - *Fix (`98761a2`):* Partitioned scans into batches of `<= 5` documents and `<= 10,000` total chars (slicing oversized chunks while keeping original 1-based chunk numbers), short-circuiting on the first flagged batch, and verified with stub-handler batching/12-chunk tests.

### Should Fix (#5–#7)

5. **Outbox lease lacked an owner token and covered a whole batch (`IngestionRepository.cs`, `IndexingWorker.cs`):**
   - *Finding:* Claiming 10 items under one un-owned lease allowed a slow item (e.g. Ollama) to expire and let a stale worker mutate/dead-letter an item newly claimed by another worker.
   - *Fix (`78f80b8`, `98761a2`):* Added `outbox_messages.lease_token uuid`, claimed one row at a time (`LIMIT 1 FOR UPDATE SKIP LOCKED`), enforced `WHERE lease_token = @leaseToken` across activation (`ActivationOutcome.LeaseLost`), failure/dead-letter, and processed updates, and added a stale-worker expiry test.
6. **Number/duration verification lived inside each judge rather than `AnswerComposer` (`AnswerComposer.cs`, `LlmGroundednessJudge.cs`, `DeterministicPassThroughFakeJudge.cs`):**
   - *Finding:* Any custom `IGroundednessJudge` omitting `NumberDurationVerifier` quietly dropped a fail-closed rule, violating modular rule placement.
   - *Fix (`6ad5b25`):* Moved `NumberDurationVerifier.AllNumbersAppearInChunks` into `AnswerComposer.ComposeAsync` ahead of `IsEntailedAsync`, removed duplication from both judges, and proved `0` judge calls via an always-true spy judge test.
7. **Four-eyes checked only `Author` (`PolicyGovernanceService.cs`, `PolicyVersion.cs`):**
   - *Finding:* `UpdateDraftContentAsync` and `SubmitForReviewAsync` did not track who edited or submitted a version, letting an editor or submitter approve their own rewrite/submission.
   - *Fix (`78f80b8`):* Added `last_edited_by` and `submitted_by` columns (`AddCodeReviewHardening` migration), recorded them in edit/submit, and denied `ApproveAsync` (`403` + `"ApprovalDenied"` audit row) if the approver matches `Author`, `LastEditedBy`, or `SubmittedBy`.

### Minor (#1–#7)

1. **Stronger SQL boundary check (`ArchitectureTests.cs`, `78f80b8`):** Added regex verification across `RetrievalRepository.cs` asserting queries use `active_policy_versions` and never standalone `policy_versions`.
2. **Append-only `policy_audit_events` enforcement (`AddCodeReviewHardening.cs`, `78f80b8`):** Changed FK delete behavior from `CASCADE` to `ON DELETE RESTRICT` and added a PostgreSQL `BEFORE UPDATE OR DELETE` trigger (`prevent_policy_audit_events_mutation`, `ERRCODE = 'restrict_violation'`), verified by integration test. *(Kept `policy_audit_events` shared with nullable `policy_id` for Layer 0 security audit events rather than splitting tables.)*
3. **Sanitized error categories in `last_error` (`IndexingWorker.cs`, `98761a2`):** Replaced raw `ex.Message` persistence (which could expose internal URLs/bodies to the UI) with sanitized error categories (`EmbeddingTimeout`, `EmbeddingProviderError`, `ScannerRejected`, etc.) while logging full exceptions server-side.
4. **Decoupled outbox event constant (`OutboxEventTypes.cs`, `78f80b8`):** Moved `VersionApproved` out of `PolicyGovernanceService` into `AuraMarket.Contracts.OutboxEventTypes`.
5. **Startup migration & seed gate (`Program.cs`, `78f80b8`):** Gated `MigrateAsync()` and `SeedData.SeedAsync(...)` behind `IsDevelopment() || Database:AutoMigrateAndSeed`.
6. **Fail-closed external provider outages (`ProviderOutageGuard.cs`, `PolicyQueryService.cs`, `AnswerComposer.cs`, `6ad5b25`):** Caught HTTP/timeout/unexpected provider exceptions and returned `"No approved policy found"` (`citations: []`) instead of HTTP `500`, while propagating validation errors and caller cancellation.
7. **Missing vector index documentation (`README.md`, `ADR-002.md`, `ADR-004.md`, `diagrams.md`, `6ad5b25`):** Documented pgvector HNSW/IVFFlat (`hnsw.ef_search` + iterative scan) as future work paired with `ADR-004` blue-green re-indexing, and synced docs with all fixes.
