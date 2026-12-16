# Pi provenance and patch ledger

`pi-upstream.json` pins the official `earendil-works/pi` v1.7.0 tag, commit, Git tree, and source archive. `source.treeSha256` covers the imported source, including the vendored npm lock, and not locally hydrated catalog data or build output. Its input is one UTF-8 record per retained regular file, ordered by relative path: `path NUL byte-length NUL lowercase-sha256 LF`. Paths use `/`. The original Git blob IDs and the separate checkout hashes are retained in the import evidence.

The import retains upstream source notices and required native prebuilds. It excludes the upstream `.pi/` developer configuration and the optional `doom-overlay/` example; neither participates in the SDK build. `pi-test.bat` and `pi-test.ps1` retain the CRLF checkout bytes specified by upstream `.gitattributes`; this is not a source patch.

Imported source bytes are not edited. `scripts/prepare-pi-model-data.mjs` adapts `packages/ai/catalog/generate.ts` only in the generation process for a fresh staging copy: strict upstream parsers receive the original locked response bytes through a local-only GET adapter, `generatedAt` comes from the lock, model IDs sort without locale variance, and generator completion is awaited. Every generated aggregator, shard, provider JSON file, and catalog manifest must match its locked SHA-256 before the copy may build. The source pin and adapter hashes are independent inputs to `source-manifest.json`.

Raw third-party API responses require separate recorded rights. The default v2 input instead follows the pinned upstream offline packaging route: `nix/model-catalog.json` selects an immutable typed Pi catalog, `nix/package.nix` hashes that artifact, runs the original `packages/ai/scripts/hydrate-model-catalog.ts`, and declares the resulting package MIT. The local lock records those exact provenance and license inputs. This is an upstream-published catalog, not a claim to have collected or regenerated the seven upstream API responses. Hydration preserves the committed TypeScript wrappers, uses the upstream fixed timestamp, and verifies every output hash. A host-only probe still does not establish full SDK compatibility.

## Embit CLI prompt transport

`scripts/prepare-pi-runtime.mjs` applies the `raw-stdin-v1` adapter only to the fresh source copy returned by the existing pinned catalog staging path. The imported source, source pin and dependency lock remain unchanged. Each replacement must match once before either staged file is written; the build records adapter and input/output hashes in its provenance.

The derived CLI accepts `--stdin-raw`: nonempty piped UTF-8 text retains leading whitespace and the final newline. Without that flag, upstream trimming remains unchanged. Embit task workers opt in after validating the frozen prompt digest, avoiding Windows command-line size limits without normalizing the prompt. Checked-in generated CLI output carries the same adapter so isolated CLI tests exercise the shipped boundary; normal builds regenerate it from the staged sources.

## Kimi Code CLI TUI adaptation

The same staged-copy adapter (`raw-stdin-v1+kimi-tui-v1`) applies Embit's Kimi Code CLI visual adaptation after upstream verification: the Kimi dark/light palette from the MIT-licensed MoonshotAI/kimi-code TUI theme (`apps/kimi-code/src/tui/theme/colors.ts`), a rounded welcome box, editor side borders and `>` prompt, `❯`/`●` message markers, and a two-line model/cwd/context footer. It patches only the fresh staging copy and records each modified or added file's input/output SHA-256 in `pi-runtime-patches.json`; `vendor/pi` upstream bytes and `runtime/pi-upstream.json` remain unchanged.
