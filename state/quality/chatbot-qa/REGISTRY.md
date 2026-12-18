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

## Hypothesis pilot

Record a precise claim, how it could be disproved, the tested revision and evidence, and a condition for revisiting it. Keep the hypothesis verdict separate from any individual test result or current production score.

### `hyp-ga-925` · Rewrite follow-ups before routing

- **Claim:** Rewriting contextual follow-ups as standalone questions before routing improves follow-up answers without causing regressions elsewhere. One counterexample to guard against: after discussing C major, “Now start it from D. What mode is that?” requires D Dorian, not the original C-major spelling or a transposition to D major.
- **Falsifier:** No gain on conversation cases, or any regression elsewhere on the matched corpus.
- **Historical evidence (2026-11-19):** [#925](https://github.com/GuitarAlchemist/ga/issues/925) and its [experiment record](https://github.com/GuitarAlchemist/ga/blob/e8ab4e68629c3e3f89222dbee3032c5f1d9d2c6d/docs/solutions/architecture/2026-11-19-follow-up-rewrite-refuted.md) report the same GaApi binary (base `73593de4e4875577783d8049e911268cccf57c48` plus [prototype `71940f3ecf5c71d995c59bab1969157d76cedab5`](https://github.com/GuitarAlchemist/ga/commit/71940f3ecf5c71d995c59bab1969157d76cedab5)), same 51 `Tools/chatbot-eval` cases, flag off versus on. Overall good cases: **48/51 → 43/51** (six regressions, one improvement). Deterministic checks alone: **48/51 → 46/51**. The historical overall verdict included a model-based judge; this register does not rerun it or treat it as a live score.
- **Verdict: Refuted in this form.** The rewrite often carried forward the right entity but changed which skill answered. In the D example, the scale skill repeated C major rather than answering the mode question.
- **Reopen only with new evidence:** On the proposed head, first show model-free controls where the scale skill declines the mode follow-up but still accepts a genuine scale request; distinguish “start from D” (D Dorian) from “transpose to D” (D major). Then repeat the historical matched off/on comparison, or label it a new baseline if the roster or judge changes. Require a gain on follow-ups and no regressions elsewhere. The controls for a new candidate are not measured here.

#### Bounded feedback receipt (2026-12-18 UTC)

- [Feedback run 50199342145](https://github.com/GuitarAlchemist/ga/actions/runs/50199342145), candidate `c6c839c7304f9a5965fd82b4b1a8e0751fa8007e`: the original skill passed 70/77. An intentionally wrong implementation passed 2/2 tonic-only checks but failed both exact rotation checks. The corrected implementation passed 77/77 against the frozen fixture.
- [Mutation run 50199784027](https://github.com/GuitarAlchemist/ga/actions/runs/50199784027), head `89311c8d418ec6e44964f48641ddf235e7a2d385`: the original fixture caught the wrong mode, wrong note order and stale-context mutants, but all 9 checks passed when the visible answer was wrong and internal evidence stayed correct. Two rendered-answer controls closed that gap: the rotation answer failed under that mutation, and all 79 targeted tests passed after restoration. This is 4/4 selected mutants after strengthening the suite, not a repository-wide score.
- These are model-free skill tests for explicit English major-scale follow-ups. They do not measure deployed routing or reopen the historical 51-case A/B. The experimental code is on isolated branches, not on `main`.

#### Release validation (2026-12-18 UTC)

- [Original candidate routing run 50200726195](https://github.com/GuitarAlchemist/ga/actions/runs/50200726195): **1/4**, using the production BGE embedder and the production-like registry. Short transposition and rotation requests selected competing skills rather than the verified scale computation.
- [Corrected release gate 50201534444](https://github.com/GuitarAlchemist/ga/actions/runs/50201534444), exact tested commit `b228bbb2846d99e917944f5705a96316273f102b`: **79/79 targeted tests plus one explicitly executed 4/4 routing fixture**. D and G rotations spell Dorian, transpositions spell major, normal scale lookups retain the semantic route, and missing, stale, ambiguous or incompatible context does not receive explicit priority. The [clean release candidate `fe325435`](https://github.com/GuitarAlchemist/ga/commit/fe325435c692087ff7b5be59b7cc4cd9ed0276ba) matches all nine changed source/test blobs, without experimental workflow files. This is pre-release evidence, not a production result.

## Matched dual verdict: four mode follow-ups

For each case, record **routing** (whether the expected skill was selected) and **musical answer** (whether the user-visible reply contains the expected mode and exact ordered, spelled notes). Score the two axes independently. An error or no musical reply means **Not measured** on musical content, not a correct answer and not a measured wrong spelling. The complete case passes only if both axes pass. Always publish the musical coverage (`graded / attempted`) alongside its verdict.

This first receipt replays the logs, not the chatbot. All four case IDs use the same English prompts, parent scale, expected `skill.scaleinfo`, and pinned BGE ONNX routing scenario; no remote model. Earlier baseline: [run 50200726195](https://github.com/GuitarAlchemist/ga/actions/runs/50200726195/job/154821108619) at `ca1300337c4c7045a7086ef22d1eb469fe558f66`. Current release candidate: [run 50205698329](https://github.com/GuitarAlchemist/ga/actions/runs/50205698329/job/154837545665) at QA head `08e1c640483a972e53fcf899ca145695a6f48a01`, which adds only the isolated workflow on top of PR head `e90e1a1a9d415dbc35609e9515cf5b28110eb249`. The intermediate [50201534444](https://github.com/GuitarAlchemist/ga/actions/runs/50201534444/job/154823840924) has the same four clean dual verdicts.

| Case ID | Musical oracle (exact order) | Baseline: routing / music | Candidate: routing / music |
| --- | --- | --- | --- |
| `mode-c-rotate-d` | C major → D dorian: D, E, F, G, A, B, C | Pass (`skill.scaleinfo`) / Pass | Pass (`skill.scaleinfo`) / Pass |
| `mode-c-transpose-d` | C major → D major: D, E, F#, G, A, B, C# | Fail (`skill.transpose`) / Not measured | Pass (`skill.scaleinfo`) / Pass |
| `mode-f-rotate-g` | F major → G dorian: G, A, Bb, C, D, E, F | Fail (`skill.progressioncompletion`) / Not measured | Pass (`skill.scaleinfo`) / Pass |
| `mode-f-transpose-g` | F major → G major: G, A, B, C, D, E, F# | Fail (`skill.transpose`) / Not measured | Pass (`skill.scaleinfo`) / Pass |

- **Routing:** 1/4 → 4/4. **Musical content:** 1/1 measured → 4/4 measured; coverage 1/4 → 4/4. **Complete cases:** 1/4 → 4/4. These are four targeted conversations, not a chatbot-wide or production pass rate.
- Explicit transposition and rotation remain separate. The latest release gate records **81 targeted tests passed**; reinstating the previous code fails the separate G♯ rotation case while the refusal of unsupported G♯ major transposition still passes. That safeguard is outside the four-case comparison.
- Synthetic replay controls: D major does not satisfy D Dorian, a changed order with the same note set fails the musical verdict, the correct notes through the wrong tool fail routing only, and an absent answer is ungraded musically. Keep these controls out of the measured case counts.

## Matched dual verdict: chord versus scale (FR/EN)

**Observed 2026-12-18 UTC.** Same nine literal prompts, expected intent IDs, and exact ordered note lists on [main `e8ab4e6`](https://github.com/GuitarAlchemist/ga/actions/runs/50207008799/job/154841871432) and [PR #991 `f7ec809`](https://github.com/GuitarAlchemist/ga/actions/runs/50207008799/job/154841871903). The fixture runs the production-like intent registry and pinned local BGE ONNX embedder, then executes the primary selected skill. It separately executes the expected skill as a diagnostic. It does **not** exercise the whole orchestrator after a decline or the deployed chatbot. These are pinned snapshots, not a same-base code ablation. Green CI means the nine observations were captured, not that the requests passed.

| Case ID | Expected ordered notes | Main: primary route / musical answer | #991: primary route / musical answer | Expected skill invoked directly (diagnostic): main → #991 |
| --- | --- | --- | --- | --- |
| `en-a-minor-chord` | A, C, E | Fail / Fail | Fail / Not measured | Pass → Pass |
| `en-a-minor-scale` | A, B, C, D, E, F, G | Pass / Pass | Pass / Pass | Pass → Pass |
| `fr-a-minor-chord` | A, C, E | Fail / Not measured | Fail / Not measured | Not measured → Pass |
| `fr-a-minor-scale` | A, B, C, D, E, F, G | Fail / Not measured | Fail / Not measured | Not measured → Not measured |
| `en-a-minor-order` | A, C, E | Fail / Fail | Fail / Not measured | Pass → Pass |
| `fr-a-minor-order` | A, C, E | Fail / Not measured | Fail / Not measured | Not measured → Not measured |
| `en-scale-not-chord` | A, B, C, D, E, F, G | Pass / Pass | Pass / Not measured | Pass → Not measured |
| `en-chord-not-scale` | A, C, E | Fail / Fail | Fail / Not measured | Pass → Pass |
| `fr-chord-not-scale` | A, C, E | Fail / Not measured | Fail / Not measured | Not measured → Not measured |

- **Primary route:** 2/9 → 2/9, same selected intents. **Complete cases:** 2/9 → 1/9. Main returns 2 correct and 3 wrong musical answers (5/9 coverage); #991 returns 1 correct, 0 wrong (1/9 coverage). Refusals and absent replies are ungraded for musical content but cannot pass the complete case.
- **The useful separation:** after #991, the expected chord skill answers the plain French prompt with La–Do–Mi if called directly, but it is not selected. It still does not understand the French ordering variant or “pas de la gamme”. The expected scale skill now declines the English “scale, not the chord” prompt even though that exact case returned the correct seven notes on main.
- **Next candidate:** preserve the English negative contrast that worked on main, make the French plain chord reach its already-working computation, and grade the qualified French prompt independently. Resolve which object was *requested*, not merely whether the words “chord” and “scale” occur. Repeat the same nine cases before claiming improvement; any complete-path test after a decline is a separate receipt.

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
