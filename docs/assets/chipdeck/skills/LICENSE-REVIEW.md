# Bundled skill license review

- Decision: approved
- Date: 2026-12-14
- Scope: `chipdeck.project-inspect`, `chipdeck.build-diagnose`, `chipdeck.code-review`,
  `chipdeck.datasheet-check`, `chipdeck.device-diagnose`, `chipdeck.poteto-method`
- Existing five skills: original repository text, distributed under repository
  `LICENSE` (Apache-2.0) and `NOTICE`; the repository owner approved that scope on
  2026-12-14.
- New `chipdeck.poteto-method`: independently written Chinese adaptation, with no
  upstream prompt passage copied or translated. It is distributed under the repository
  `LICENSE` (Apache-2.0) and `NOTICE`. The adaptation is informed by Cursor's
  `pstack/skills/poteto-mode/SKILL.md` at commit
  `0a7e681e52d45436846fd182ca728e7d5b5f7435`; source SKILL SHA-256
  `7aa026dc1fad7db0ea1ff39171e6b768ee99d03a7f46d0b9cd38973511251d81`, README SHA-256
  `d748ce1975d7055b5eb10d8c50af9801cd7c5867c94b597b51ccee6650ef7fe688`. The source
  declares MIT, Copyright (c) 2026 Lauren Tan. Its full license text and attribution
  are retained in the repository `NOTICE`.
- Review basis: fixed source and license were inspected; the skill is original wording,
  is explicitly optional, and grants no tools, agents, authority, or execution rights.
  The review treats the user's request to consider embedding this method as a request
  for an optional, source-attributed adaptation; it does not claim endorsement by the
  upstream author or approval of other upstream files.
- Authority: repository licensing review recorded 2026-12-14. This is a source and
  license record, not a legal opinion.
- Effect: `scripts/verify-skill-bundle.mjs` may pass for this pinned asset set. Any
  additional upstream text, source version, skill body, or license change requires a
  new review.
