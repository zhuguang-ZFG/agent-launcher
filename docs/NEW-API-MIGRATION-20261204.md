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
- An explicit upstream rejection such as HTTP 429 does not turn the global daily total unknown. Once a request is submitted, a timeout or disconnect without response headers does not prove it was unbilled. The global ledger preserves unknown usage and cost across restart for these cases and for interrupted or invalid responses without verifiable usage. Budgeted requests return HTTP 429 `budget_accounting_unknown` without reaching the upstream until the operator reconciles the daily totals. This does not clear separate per-token or shared-user accounting.
- The legacy shared key is disabled on token migration. Deterministically matched CCS profiles obtain separate managed tokens scoped to exactly their provider route and alias; the saved client secret is DPAPI encrypted. Unidentified manual profiles cannot receive a broad token automatically.

## Routing and endpoint behavior

`GET /v1/models` lists all authorized aliases, de-duplicates aliases and includes `supported_protocols`. Native Anthropic and Gemini models require their native inference endpoints. Model discovery is not a claim of arbitrary protocol translation.

Supported synchronous/streaming inference paths are OpenAI Chat/Responses, native Anthropic Messages/count_tokens and native Gemini generateContent/streamGenerateContent. Synchronous `POST /v1/embeddings` forwards embedding payloads and records input-only usage. Synchronous `POST /v1/images/generations` forwards JSON results up to 16 MiB and records images independently of any reported token counts. Images require an explicit per-image USD price; requests with token-only limits are rejected because image units cannot be converted into a reliable token bound. Known requested image cost is checked before submission. Missing or malformed image results remain unknown consumption.

Static safe header overrides, bounded top-level parameter replacements and error status mappings are supported. Dynamic operation expressions, wildcard header forwarding and unimplemented channel request settings remain archived and affected routes are disabled. Multi-key credentials become separate routes. Source priority order is retained; source random/polling state, automatic retries, affinity and dynamic pricing are not reproduced. Submitted inference is never automatically replayed.

Sequential chooses the first healthy authorized route. LeastLatency prefers measured healthy low-latency routes. Weighted uses a smooth weighted round-robin scheduler with explicit per-upstream weight (1–1000), independent of latency. These existing strategies retain their behavior. Newly imported routes also retain a separate source channel identity, signed priority, original weight (0–uint.MaxValue), key ordinal/count, allocation mode and initial polling index. The legacy per-route weight remains clamped and reported; the channel policies use the original channel weight.

ChannelWeighted first filters by token authorization and key health, selects the highest available priority tier, then schedules each channel once regardless of its key count. Positive channel weights exclude zero weights in that tier; an all-zero tier receives equal channel weights. ChannelWeightedDatabase instead adds 10 to every channel weight. Both use smooth weighted round-robin for channel allocation; this is deterministic and is not an exact reproduction of New API's random draw sequence. Within a selected channel, First uses its lowest enabled/authorized key ordinal, Polling skips unavailable keys starting at the imported cursor, and Random chooses from available authorized keys. Cursor state is shared by the channel during this gateway run and resets to the configured initial index on restart or health reset; it is not persisted after each request.

Migration does not choose a channel policy automatically, because source cache mode changes the zero-weight rule. The routing form exposes both policies. Channel fields in the upstream editor update every key in that channel together, while key material, model mappings and enabled state remain per key. Legacy routes without channel metadata are independent channels with priority zero under these new policies. Re-import preserves existing route edits and reports missing legacy metadata rather than silently replacing it. A fresh isolated import retains complete channel metadata; existing routes can use the explicit upgrade workflow below.

### Existing channel metadata upgrade — 2026-12-05

The migration window now exposes “升级旧版渠道路由”. Select the original import's `configuration.aes.json` in the current workspace. Preview reads that authenticated archive and its frozen import plan, without contacting the live source. It matches stable route IDs and key ordinals to the original projection. Changed endpoint, credentials, model mappings, per-route weight, protocol or overrides cause the entire source channel to be skipped; names and enabled states are preserved. Missing siblings and existing/partial channel metadata are reported and left intact. Only matching routes receive channel metadata; global routing strategy and authorization files stay unchanged.

Preview binds hashes of the archive, original plan and all four target primary/backup files. Apply rechecks them and writes a frozen recoverable upgrade; later edits invalidate the preview. “继续中断的升级” resumes the frozen transaction without the source DB. “撤销本次升级” restores the exact before bytes, or the existing migration restore picker can use the upgrade archive after reopening. Changed target files cause a conflict instead of overwrite. Archives missing the original frozen plan cannot be safely upgraded by this workflow.

Evidence `artifacts/newapi-upgrade-20261205/real-comparison.json` uses the genuine fifth-iteration isolated import, which had 178 routes without metadata: all 178 upgraded, matched the sixth-iteration fresh import exactly, preserved authorization bytes, and restored all four original files byte-for-byte. This was an isolated apply-and-restore exercise, not production takeover or external inference.

Source HTTP outside loopback is retained only through a per-upstream `AllowInsecureHttp` flag and visible UI marker. Account/site URLs and ordinary upstream defaults retain their HTTPS requirement.

### Routing reference follow-up — 2026-12-05

The same pinned upstream revision was checked again in `model/ability.go`, `model/channel_cache.go` and `model/channel.go`; local copies are in `artifacts/zcode-results-20261205/newapi-reference/`. The sixth iteration additionally read the Go build metadata in the running executable's path: revision `0ab02020603d22e5613bc4cf46bfab06f8567769`, `vcs.modified=false`. That revision's `model/channel_cache.go`, `model/ability.go` and `common/init.go` were downloaded read-only into `artifacts/newapi-routing-20261205/`. Startup has no explicit MEMORY_CACHE_ENABLED setting and the source default is false, but the running process's inherited flag was not verified; no automatic policy selection is claimed.

- Channel priority is selected before channel weight, including negative priorities; key selection follows channel selection. Splitting each key into an independently weighted route therefore changes channel probabilities.
- In the memory-cache path, zero weight is excluded when the selected priority tier also contains positive weights; if the entire tier has zero weights, its channels receive equal probability. The database path instead uses weight plus 10. The source runtime cache setting must be identified before claiming an exact migration of zero-weight behavior.
- Multi-key selection skips disabled entries, defaults missing status entries to enabled, and supports random or polling mode. Polling uses the saved index; unknown mode falls back to the first enabled key. No enabled keys produces an error.
- The replacement now offers the channel strategies described above alongside its existing per-route scheduler. It never replays a submitted inference after an uncertain result. A later independent request may use another healthy key or a lower available priority tier; this is not a retry of the failed request.

Migration validation now stages all keys belonging to a source channel before publishing any of them. A malformed later key or status archives the whole channel for review without leaking earlier valid keys into enabled routes. Regression fixtures cover both failure forms, unrelated valid channels, source-byte preservation and the existing interrupted-import/restore checks.

Sixth-iteration evidence: `artifacts/newapi-routing-20261205/real-verification.json` compares all 178 imported key routes from 167 source channels, including identity grouping, original priority/weight, key count/ordinal, mode, initial cursor and enabled state: zero mismatches. The 15 source tokens again match target authentication and model sets exactly. Verification uses an isolated target and read-only source metadata; no external inference, billing acceptance or production takeover was performed.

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
