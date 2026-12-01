# chatbot-eval

End-to-end evaluation of the GA chatbot: conversations against a running GaApi, an LLM judge over the
answers and the agentic traces, and a gate that compares a run with a baseline. CI runs it in
`.github/workflows/chatbot-eval.yml`.

| Command | What it does |
|---|---|
| `convo [-stream] <base_url> <cases.yaml> <out.json>` | Plays each case (one or more turns, with history) against `POST /api/chatbot/chat` and applies the deterministic checks (`any`, `all`, `min_len`, error markers). `-stream` uses `POST /api/chatbot/chat/stream` (SSE) instead, the path of the chat page, SignalR and AG-UI; the two paths can answer differently. Exit 1 when a case fails, 2 on bad input. |
| `judge -backend api -model claude-haiku-5-5 -out verdicts.jsonl <convo.json>...` | Grades every case (correctness, helpfulness, context, routing, trace issues). Reads `GA_ANTHROPIC_API_KEY`, and `GA_ANTHROPIC_WORKSPACE_ID` for a key not scoped to a workspace. About $0.03 for the 51 cases. |
| `evalgate -base-convo a.json,b.json -base-judge base.jsonl -convo ... -judge ... -tolerance N -summary out.md` | A case is good when its checks pass and the judge does not fail it. Lists regressions, improvements and cases still failing; exit 1 when regressions exceed the tolerance. |
| `evalscore -judge a.jsonl,b.jsonl [-convo a.json,b.json] [-base-judge ...] [-trend file.jsonl]` | The score and its noise. Exact rate (correctness 2) averaged over cases with a 95% interval, mean correctness, cases whose runs disagree, share of turns answered by a skill. With `-base-judge`, pairs the builds by case and gives the exact McNemar p-value: at n≈50, a gain under about 10 points is within the judge's noise. `-trend` appends the summary as a JSON line. |
| `traceana <convo.json>...` | Latency and step breakdown from the agentic traces. |
| `judgecmp <a.jsonl> <b.jsonl>` | Verdict agreement between two judge runs. |

Cases live in `cases/`. Build everything with `go build -o bin/ ./cmd/...`.
