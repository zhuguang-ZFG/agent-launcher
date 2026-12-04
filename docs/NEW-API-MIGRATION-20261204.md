# New API migration and gateway verification — 2026-12-04

The local replacement supports independent users, scoped downstream tokens, exact model and upstream authorization, persisted per-token and shared-user budgets, and a local `/admin/v1` management API. The management API is an Agent Launcher contract, not a claim of compatibility with New API's full administration API.

## Real migration

The source was opened read-only at `C:\Users\zhugu\.new-api-local\new-api.db`. `/api/status` reported executable version `v0.0.0` and `quota_per_unit=500000`. The DB setup marker was `v1.0.0-rc.21`; this marker does not identify the executable's exact source revision.

The isolated migration imported all **168 source channels as 179 per-key upstream routes**, **1 source user**, and **15 tokens**. The enabled count is captured in each import receipt because the source remains live. The initial successful snapshot had 25 enabled key routes covering all 24 then-enabled channels. A subsequent receipt observed 27 enabled source key projections; re-import preserves previously imported operator edits rather than silently synchronizing live source changes.

All 30 configuration tables were archived with AES-GCM and a random key wrapped by the current Windows user's DPAPI. The archive includes original settings, original quotas, roles, session records, unsupported dynamic expressions and disabled channel credentials. Bulk history tables `logs`, `quota_data`, `perf_metrics`, and `system_tasks` remain in the original DB. They are explicitly excluded from the configuration archive. An exact-value scan of 192 source credential values across eight target/archives found no plaintext source credentials.

The target is `artifacts/replacement-20261204/migrated-data`. The original service, database and client configuration were not replaced by these tests.

## Authorization and billing

- Imported keys retain their presented `sk-` identity as a SHA-256 hash. Their raw values are available only in the encrypted source archive. Source admin users become inference-only local users; their existing API keys do not gain `/admin/v1` privileges.
- Model aliases and source group membership constrain both discovery and routing. Identical aliases in different groups cannot authorize the other group's upstream. Disabled, expired and deleted tokens remain rejected.
- Imported users retain their original remaining balance as an upper bound for a new local shared USD budget. Migrated tokens initially block inference until the operator accepts this local budget and verifies pricing. The local price estimate does not recreate every New API cache, tool, audio, image-quality or billing multiplier.
- Per-token and shared-user consumption is persisted before/after the upstream request. A pending request or unknown consumption blocks additional spend. Token-only reconciliation leaves the shared aggregate unknown until it is separately verified.
- The legacy shared key is disabled on token migration. Deterministically matched CCS profiles obtain separate managed tokens scoped to exactly their provider route and alias; the saved client secret is DPAPI encrypted. Unidentified manual profiles cannot receive a broad token automatically.

### Manual ledger reconciliation

- Scope: after the local gateway stops, review either one token, one user's shared aggregate, or the gateway's daily total. No HTTP endpoint or persisted schema changes.
- Entry points: `ReadTokenReconciliationReview` → `ReconcileReviewed`, `ReadUserReconciliationReview` → `ReconcileUserReviewed`, and `ReadReconciliationReview` → `ReconcileReviewedToday` on the daily store.
- The review binds the accounting date, ledger publication, scope, and selected identity. The values pictured in the form come from that same read. The store compares the review and writes under its ledger mutex.
- A different date, subject, or publication requires closing and reopening the form. Unfinished migration blocks admin-ledger reconciliation. Refusal changes neither the primary file nor its backup.
- A fresh review may clear the reviewed token's pending requests, but not its owner's shared usage flags. The shared form requires all of that user's token reservations to be settled first. The daily form reconciles only the selected local day; it does not verify earlier days.
- Regression: replace one pending request while the form is open, without changing the count or totals. The replacement must remain pending after refusal, and a newly opened form must still be able to save. Cover date rollover and republishing identical bytes.
- Do not resolve “today” and clear whatever is pending only at save time. Save the specific ledger the operator verified, or require a fresh review.

## Routing and endpoint behavior

`GET /v1/models` lists all authorized aliases, de-duplicates aliases and includes `supported_protocols`. Native Anthropic and Gemini models require their native inference endpoints. Model discovery is not a claim of arbitrary protocol translation.

Supported synchronous/streaming inference paths are OpenAI Chat/Responses, native Anthropic Messages/count_tokens and native Gemini generateContent/streamGenerateContent. Synchronous `POST /v1/embeddings` forwards embedding payloads and records input-only usage. Synchronous `POST /v1/images/generations` forwards JSON results up to 16 MiB and records images independently of any reported token counts. Images require an explicit per-image USD price; requests with token-only limits are rejected because image units cannot be converted into a reliable token bound. Known requested image cost is checked before submission. Missing or malformed image results remain unknown consumption.

Static safe header overrides, bounded top-level parameter replacements and error status mappings are supported. Dynamic operation expressions, wildcard header forwarding and unimplemented channel request settings remain archived and affected routes are disabled. Multi-key credentials become separate routes. Source priority order is retained; source random/polling state, automatic retries, affinity and dynamic pricing are not reproduced. Submitted inference is never automatically replayed.

Sequential chooses the first healthy authorized route. LeastLatency prefers measured healthy low-latency routes. Weighted uses a smooth weighted round-robin scheduler with explicit per-upstream weight (1–1000), independent of latency. Source zero/out-of-range weights are clamped and reported; source multi-key channel weight is recorded on each resulting key route, so key-level distribution is explicitly different from source channel-level polling.

Source HTTP outside loopback is retained only through a per-upstream `AllowInsecureHttp` flag and visible UI marker. Account/site URLs and ordinary upstream defaults retain their HTTPS requirement.

## Recovery

The reviewed quota unit and configuration snapshot are bound to the preview. Apply reads and checks one configuration snapshot before writing any target files; source configuration drift requires a fresh preview. New history log rows are not part of this comparison. The separate “continue interrupted import” action replays the already-approved pending plan for the same source path without rereading the source database.

Each migration freezes the exact target projection plus the target's before/after primary and backup bytes in an authenticated encrypted plan. A pending marker blocks gateway startup and requests until all target files have been published. Recovery replays that frozen plan and does not reread a changing live source. Every file must still match its recorded before or after hash.

The migration window's restore action restores the prior Hub/Admin files only when the current state matches the completed migration. Later edits or usage that changed those files cause a compare-and-swap conflict, not an overwrite. A restore interrupted during publication can resume through the same pending plan. Original source archives and consumption ledger files remain retained.

## Actual validation evidence

The normal fixture suite runs without external calls. `newapi-admin-checks-v7.txt` records **12/12 passing** tests for real loopback authorization/revocation/management, quota/restart, pending/unknown/disk failures, Anthropic/Gemini keys, a killed gateway process, SQLite BLOB migration, group isolation, shared budgets, 1024-route bounds, embeddings and large image responses. New weighted/managed-credential/frozen-recovery regressions were added after this run and require the final build's recorded result.

`newapi-target-model-probe-v7.json` compares every source token against the migrated service: **15/15 authentication results and model sets match**, with zero added and zero missing aliases. The default group exposes 50 models, the agent group 2, the explicitly limited token 3, and the any group 0. All three rejected source keys remain 401.

Real inference tests used isolated per-scenario target directories, new restricted tokens and no automatic replay:

| Endpoint/model | Result | Durable usage | Local estimated USD |
|---|---|---|---:|
| OpenAI `glm-5.3-flash`, max output 256 | 200, final text present | 14 input + 34 output | 0.0000190983 |
| Embeddings `jina-embeddings-v3` | 200, one 1024-dimensional vector | 3 input + 0 output | 0.00000045 |
| Images `gpt-image-2.5-flare`, one low-quality standard image | 200, one image | 1 image; reported 3 input + 425 output | 1.00 |
| Anthropic `claude-opus-5` | Upstream 503 | Unknown; further spend blocked | Unknown |
| Gemini `gemini-4-neon` | Upstream timeout 504 | Unknown; further spend blocked | Unknown |

The image test's USD 1 budget was exhausted and the durable budget status became `budget_exceeded`. A prior OpenAI max-output-16 scenario returned 200 and accounted 14+16 tokens, but produced no final text; it was not reported as a complete conversation success. The subsequent 256-token scenario was a separate authorized test after that request had completed. No failed/timeout request was retried.

Canonical receipts are the C#-written UTF-8 files in `live-newapi-openai-final-20261204-01/report.json`, `live-newapi-data-20261204-01/report.json`, and `live-newapi-text-20261204-01/report.json`. They contain status/counts/ledger information, not source secrets, returned image URLs or user conversation content.

## Reference and remaining differences

Official New API schema/protocol behavior was checked against commit `080997bf237508908ceac2f95b4721daa5c06b4e` in [QuantumNous/new-api](https://github.com/QuantumNous/new-api/tree/080997bf237508908ceac2f95b4721daa5c06b4e). Relevant files are `constant/channel.go`, `model/channel.go`, `model/token.go`, `middleware/auth.go`, `service/group.go`, `relay/common/override.go`, and `service/text_quota.go`. Upstream is AGPL-3.0; it was read as a reference, and no upstream source code was copied into the implementation. The detailed source manifest is `artifacts/replacement-20261204/newapi-sources.md`.

OpenAI embedding and image contracts were checked using the official [openai/openai-openapi](https://github.com/openai/openai-openapi) reference through Context7. No SDK dependency was added.

This migration does not implement New API payment/subscription/OAuth login/session compatibility, every provider adapter, asynchronous media/task APIs, image edit/multipart upload, or streaming image generation. Its local billing policy is a bounded operator estimate, not a vendor invoice or an implementation of the full New API billing engine. The Anthropic and Gemini external availability failures remain unresolved; local protocol fixtures passed, which is narrower evidence than successful external inference.
