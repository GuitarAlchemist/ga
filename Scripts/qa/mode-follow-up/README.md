# Mode follow-up: bounded feedback pilot

This is an isolated, opt-in experiment for the quality register's GA #925
hypothesis record. It does not reopen #925, enable LLM rewrites, alter the
historical grader, or deploy the chatbot.

1. Characterize the unchanged skill and expose the weak check: a candidate
   that transposes both operations still passes the two tonic-only assertions.
2. Keep the acceptance fixture fixed; require the mode and exact ordered,
   spelled notes. Reject the tonic-only candidate, then run the corrected
   candidate and surrounding scale and mode controls.

The candidate adds a narrow explicit English follow-up grammar to the
existing deterministic skill. It uses only the latest user turn when that
turn is an unambiguous major-scale request, and refuses an absent/stale
context or a tonic outside the collection for rotation. It does not infer
the intended meaning of unrestricted paraphrases or supply a shared
persistent musical state.

The workflow is read-only, limited to this branch, capped at 15 minutes and
produces a receipt per stage. No provider or embeddings are used. The checked
fixture is independent of the product diff in the trial; its SHA-256 is
checked between iterations. Test file and runner still live in the same
draft branch: a future agent-run workflow must pin them in a separately
protected revision and not let the candidate change that control.

Local evidence only unless an actual Actions run reports its status:
skill tests are not a real embedder, public API, production deployment, or
a full rerun of the 51-case #925 A/B.

The historical deterministic case's weakness was checked separately in the
actual Go evaluator: it accepted “This is not Dorian; it is D major: D E F#
G A B C#” because its fixture checked the word Dorian and length. A plain D
major answer without Dorian was rejected. This is a characterization of one
existing deterministic check, not of the historical model-based judge.
