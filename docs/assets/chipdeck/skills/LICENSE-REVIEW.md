# Bundled skill license decision

- Decision: approved
- Date: 2026-12-14
- Scope: `chipdeck.project-inspect`, `chipdeck.build-diagnose`, `chipdeck.code-review`,
  `chipdeck.datasheet-check`, `chipdeck.device-diagnose`
- Basis: these five skill documents are original repository text, not copied upstream
  material. They are distributed under the repository `LICENSE` (Apache-2.0) and the
  repository `NOTICE`, whose copyright line is retained per skill in
  `docs/assets/chipdeck/skills/manifest.json`.
- Authority: repository owner decision recorded in the 2026-12-14 session, in response
  to the question whether these five skills may ship under Apache-2.0 with the
  repository LICENSE and NOTICE.
- Effect: `scripts/verify-skill-bundle.mjs` may pass for this bundle. Any new skill,
  copied text, changed license, or changed NOTICE still requires a new review.
