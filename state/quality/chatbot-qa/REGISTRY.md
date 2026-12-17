# Guitar Alchemist chatbot QA register

**Seeded 2026-12-17 UTC.** This is a review index for the existing GA evidence, not another producer or a live status page. No new tests were run to seed it. The [snapshot registry](../.snapshot-registry.json) and dated JSON remain the machine inputs; this Markdown file is outside the dated JSON glob.

## How to record a result

Use a stable case ID and add a dated observation with the exact tested head, suite or fixture revision, environment (stub, actual router, or deployed surface), expected and observed behavior, verdict, and evidence link. The report time is not the observation time. Keep these outcomes distinct:

- **Pass / fail:** the named assertion ran and did or did not hold.
- **Skipped:** the runner explicitly omitted a check; give the reason.
- **Not measured:** no trustworthy observation was produced for that check and candidate. Do not turn this into zero or reuse a historical score as current.
- **Historical** is a freshness label, not a verdict or a new test.

Compare only the same named roster, oracle, and relevant environment; if they differ, mark them not comparable or show a matched subset explicitly. A router verdict is not a musical verdict; an HTTP smoke is not a conversation. Record pending acceptance against a specific target when one is known; leave its observation date and result unset until execution.

## Routing and conversational state

Routing receipts: [baseline run, 2026-12-11 03:25 UTC](https://github.com/GuitarAlchemist/ga/actions/runs/48705398960/job/149715279441) at `efa7e9488467fbdc25255b981c459ec32db628ff`; [candidate run, 2026-12-11 22:20 UTC](https://github.com/GuitarAlchemist/ga/actions/runs/48887441381/job/150345041715) at `287ea3d20626b98c89cce490444ba25293164518`. Both report the 16 follow-ups with bge-large and threshold 0.64. The follow-up count is **13/16 → 16/16** in this routing harness only.

| Case ID | Language | Assertion | Baseline | Candidate |
| --- | --- | --- | --- | --- |
| `fu-i993-en-replace` | EN | An explicit replacement routes to `skill.capo` | Fail: declined | Pass |
| `fu-i993-en-correct` | EN | A capo correction routes to `skill.capo` | Pass | Pass |
| `fu-i993-fr-replace` | FR | An explicit replacement routes to `skill.capo` | Fail: declined | Pass |
| `fu-i993-fr-correct` | FR | A capo correction routes to `skill.capo` | Fail: no accepted route | Pass |

State/answer evidence: [author's backend receipt, 2026-12-11 22:12 UTC](https://github.com/GuitarAlchemist/ga/pull/995#issuecomment-7636578734), same candidate, **keyword-stub routing**. These are not live observations.

| Case ID | Assertion | Verdict and scope |
| --- | --- | --- |
| `fr-si-whatif` | Answer the capo-5 hypothetical locally; keep actual capo 2 and original shapes for the later correction | Pass, author-reported backend (answer and actual state asserted) |
| `fr-spoken-negated` | Spoken “Remplace pas…” must not change the actual progression | Pass, author-reported **state only**; the middle reply itself was not asserted |
| `CommaQuestion_KeepsTheFactualClause_ForALaterCorrection` | Preserve the factual clause before a question in FR and EN | Pass, author-reported backend in both languages |

## Musical correctness: next acceptance cases

Reuse the [FR and mixed-language conversation fixtures](https://github.com/GuitarAlchemist/ga/blob/f7ec8091d68684d49a0e3f17513df0d431991801/Tools/chatbot-eval/cases/sessions-fr.yaml) for [the chord-versus-scale candidate](https://github.com/GuitarAlchemist/ga/pull/991). Status below is for the stated **strict** assertion, not the historical looser suite.

| Existing scenario / turn | Language | Assertion | Verdict |
| --- | --- | --- | --- |
| `session-mixed-language` / 1 | EN | A minor chord names exactly A, C, E, not the scale | Not measured on a current, strict receipt |
| `session-mixed-language` / 2 | FR | Ré mineur names exactly D, F, A (ré, fa, la) | Not measured on a current, strict receipt |
| `session-mixed-language` / 3 | EN after FR | A verified fingering plays Dm; a correctly labelled G diagram is not sufficient | Not measured; strengthen the current presence-only fixture |
| `session-fr-jazz-ii-v-i` / 2 | FR | The verified fingering plays the requested G7 | Not measured with chord-bound diagram validation |
| `session-fr-capo` / 2 | FR | The Em shape at capo 3 yields sounding Gm | Not measured on the deployed head for this register |

## Public demo and snapshot freshness

Public HTTP smoke: [2026-12-11 23:59:18 UTC receipt](https://github.com/GuitarAlchemist/ga/blob/bbd3d3163486467a005958cd554fbb98d755062c/state/quality/e2e/2026-12-11T23-59-18Z.json), intended head `76f3c66442c2cb8bb8239c4cb45f788635dab25f`. The checks did not identify the actual served build.

| Case ID | Expected | Observation | Verdict |
| --- | --- | --- | --- |
| `public-demo-shell-http` | `/test` serves the expected content | HTTP 530; expected marker absent | Fail |
| `public-chatbot-shell-http` | `/chatbot/` serves the expected content | HTTP 530; expected marker absent | Fail |
| `public-demo-manifest-http` | `/dev-data/manifest` serves the expected marker | HTTP 530; expected marker absent | Fail |
| `public-fr-capo-conversation` | The FR capo follow-up is correct at the verified deployed head | No conversation result in that smoke | Not measured |

- The [November 30 chatbot snapshot](https://github.com/GuitarAlchemist/ga/blob/bbd3d3163486467a005958cd554fbb98d755062c/state/quality/chatbot-qa/2026-11-30.json) is degraded, with a null score. The displayed 98.08% is explicitly carried forward from July 19, not a November measurement.
- The [W51 digest](../weekly-digest/2026-W51.md) shows `18/29` for E2E. The [underlying Playwright receipt](https://github.com/GuitarAlchemist/ga/blob/bbd3d3163486467a005958cd554fbb98d755062c/state/quality/e2e/dashboard-playwright/2026-09-24T03-46-16Z.json) is September 24, not a December chatbot score.
- Track production and publication gaps in [the existing snapshot freshness issue](https://github.com/GuitarAlchemist/ga/issues/979). Neither delayed publication nor a healthy workflow conclusion substitutes for a per-case receipt.

Do not copy private conversations, prompt transcripts, credentials, or duplicated raw logs into this register. Link to the smallest relevant evidence already available at the repository's audience.
