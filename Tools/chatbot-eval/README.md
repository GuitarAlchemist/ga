# chatbot-eval

End-to-end evaluation of the GA chatbot: conversations against a running GaApi, an LLM judge over the
answers and the agentic traces, and a gate that compares a run with a baseline. CI runs it in
`.github/workflows/chatbot-eval.yml`.

| Command | What it does |
|---|---|
| `convo [-stream] <base_url> <cases.yaml> <out.json>` | Probes `GET /api/chatbot/status` (refuses a host that does not answer or reports `isAvailable: false`), then plays each case (one or more turns, with history) against `POST /api/chatbot/chat` and applies the deterministic checks (`any`, `all`, `min_len`, error markers). `-stream` uses `POST /api/chatbot/chat/stream` (SSE) instead, the path of the chat page, SignalR and AG-UI; the two paths can answer differently. The case file is parsed strictly (unknown key, no case, a case without id or turn, a duplicate id are bad input). A turn without an answer (refused, timeout, non-200, cut stream, `error` frame) records `transportError` on the turn and the case. |
| `judge -backend api -model claude-haiku-5-5 -out verdicts.jsonl <convo.json>...` | Grades every case (correctness, helpfulness, context, routing, trace issues). A verdict is read case-insensitively and must be `pass` or `fail`; anything else, an API error or an unreadable reply is a judge error, counted in the log. Reads `GA_ANTHROPIC_API_KEY`, and `GA_ANTHROPIC_WORKSPACE_ID` for a key not scoped to a workspace. About $0.03 for the 51 cases. |
| `evalgate -base-convo a.json,b.json -base-judge base.jsonl -convo ... -judge ... [-tolerance N] [-max-judge-errors N] [-cases a.yaml,b.yaml] -summary out.md` | A case is good when its checks pass and the judge does not fail it. Lists regressions, improvements, cases still failing and the provenance of both runs. FAIL when regressions exceed the tolerance. INCONCLUSIVE when either run is unreadable or has no case, fewer cases than its case files declare, a transport failure, or more judge errors than `-max-judge-errors` (default 0); when the baseline holds fewer cases than this run with the same (or unrecorded) case files; or, with `-cases`, when this run lacks a case of those files. |
| `abrun -base <url> -candidate <url> -cases a.yaml,b.yaml [-runs N] [-out dir] [-no-judge]` | A/B between two running GaApi hosts: plays the case files against both (in parallel, `convo -stream`), judges each run, and writes a Markdown summary (stdout and `<out>/summary.md`): passed per case file, judge pass/fail/error, oracle diagrams checked/unverified, then the cases whose outcome or answering agent differs between the arms. Each run gets a new `<out>/<arm>-<run>/` directory. FAIL when a case fails in every candidate run and passes in every base run; INCONCLUSIVE when either arm could not be measured (status probe failed, any transport failure). Runs `convo` and `judge` from its own directory (`-bin`). Judge cost about $0.03 per 51 cases per arm per run. |
| `traceana <convo.json>...` | Latency and step breakdown from the agentic traces. |
| `judgecmp <a.jsonl> <b.jsonl>` | Verdict agreement between two judge runs. |

Cases live in `cases/`. Build everything with `go build -o bin/ ./cmd/...`.

## Outcomes and exit codes

Every tool ends with one of three outcomes (`internal/evalrun.Status`), and its exit code says which:

| Exit | Outcome | Meaning |
|---|---|---|
| 0 | PASS | Everything was measured and nothing failed or regressed. |
| 1 | FAIL | A real check or musical regression was measured (convo: a case failed its checks; evalgate: regressions beyond the tolerance; abrun: a consistent regression). judge never exits 1: a `fail` verdict is data. |
| 2 | INCONCLUSIVE | The tool could not measure: bad input (unreadable or malformed file, unknown key, no case, duplicate id), an unreachable or unavailable host, a turn without an answer, a judge error, an empty, thin or broken baseline. It is never a pass. |

INCONCLUSIVE wins over FAIL: a run with both a failed check and a transport failure exits 2.

## Provenance

convo writes `{"provenance": {...}, "outcome": "PASS|FAIL|INCONCLUSIVE", "reasons": [...], "cases": [...]}`.
The provenance holds the tested host URL and endpoint, the host's `/api/chatbot/status` answer and its
`/api/health/version` answer (verbatim), the case file and its SHA-256, the number of cases it declares,
convo's git revision (`vcs.revision` from the build, `unknown` under `go run`) and UTC start and end
times. Every judge record carries its UTC time, input file, the input's SHA-256 and judge's revision.
evalgate and abrun print the provenance of the runs they compare. Readers still accept the bare case
array that convo wrote before provenance. GaApi reports no build SHA and no chat model or embedder in
these endpoints, so a report cannot record them yet.

## Long sessions and the theory oracle

`cases/sessions.yaml` holds 8-turn sessions as a guitarist would hold them (a jazz ii–V–I and its
tritone substitutes, a 12-bar blues and the scales over it, a beginner's first open chords), each
with a user correction. A case with `steps` checks every turn, not only the last: each step takes
`any`, `all`, `none`, `min_len`, `agent` (the answer must come from one of these agent ids) and
`voicings: require` (the answer must hold a chord diagram the oracle can verify).

`internal/theory` is an independent music-theory oracle: it shares no code with GA's C# domain, so a
bug there cannot hide in it. `convo` runs it on every turn of every case: for each chord diagram an
answer gives (`**Cmaj7** \`x-3-2-0-0-0\``, `**C major** — \`x32010\``, "Open D major is shaped
\`x-x-0-2-3-2\`"), it computes the sounding notes in standard tuning and fails the case on a note
outside the chord, a missing chord tone, a wrong slash bass, a stretch over 4 frets or fewer than 3
strings. A chord quality it does not know is counted unverified (`voicingsUnverified`), never passed.
