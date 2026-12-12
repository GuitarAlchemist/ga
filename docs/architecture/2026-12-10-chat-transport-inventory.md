# Chat transport inventory and two-session proof — 2026-12-10 (#999)

Status: advisory, evidence from static source reads and local in-process tests. No route removal, endpoint, or contract change is proposed or made. No production traffic, logs or live host were consulted, so **actual load/use is unknown**; "callers" below means callers found in this repository.

## Method

- Callers found with `grep` over `*.ts/tsx/js/html/cs/py/ps1` excluding `node_modules`, `bin`, `obj`.
- Every GaApi chat surface was checked for its seam into `IChatIntake` (ADR-0005).

## Surfaces

| Surface | Route | Adapter over `IChatIntake`? | In-repo callers | Verdict |
| --- | --- | --- | --- | --- |
| REST JSON | `POST /api/chatbot/chat` | Yes (`IntakeAsync`, `ChatbotController.cs:186`) | `ChatWidget.tsx:917`, `deploy-gaapi.ps1`, `replay-chatbot-goldens.ps1`, `record-golden-traces.ps1`, `test-chatbot*.ps1`, `run-dsl-eval-soak.ps1`, `theory-qa/run_eval.py` | Active. Protocol adapter. |
| REST SSE | `POST /api/chatbot/chat/stream` | Yes (`RunAsync`, `ChatbotController.cs:113`) | Public page `wwwroot/chatbot/index.html:981` | Active, and the public page's real transport. |
| AG-UI JSON | `POST /api/chatbot/agui/json` | Yes (`IntakeAsync`) | `GaMcpServer/Tools/ChatTool.cs:20` | Active (MCP bridge). |
| AG-UI SSE | `POST /api/chatbot/agui/stream` | Yes (`RunAsync`) | `ga-client` `agUiChatService.ts:116`, `GAChatPanel` via `main.tsx:373` | Active. |
| A2A | `GET /.well-known/agent-card.json`, `POST /a2a` | Yes (`IntakeAsync` + `RunAsync`) | `Scripts/test-chatbot-a2a.ps1` and tests only | No product caller found; smoke-script only. |
| SignalR hub | `/hubs/chatbot` | Yes (`RunAsync`, `ChatbotHub.cs:124`) | `wwwroot/chatbot-demo.html:236` (dev demo page) and the Playwright suite that drives it | Low-use: dev demo only. |

All five transports already funnel into `IChatIntake`; none re-implements orchestration. They differ in wire shape and session identity only, so they are protocol adapters, not duplicated implementations.

## Findings

1. **Doc drift:** `docs/architecture/chat-surfaces.md:109` calls the hub "de-facto canonical for the deployed public `/chatbot/` demo". The public page (`wwwroot/chatbot/index.html`) uses REST SSE; the hub's only in-repo browser caller is `chatbot-demo.html`. The same file lists `/api/a2a/*` as "Not present in GaApi", while `A2AController` maps `/a2a` and `/.well-known/agent-card.json`. (`Program.cs:1450` also lists `/api/a2a/*` as a public path; that string is not a mapped route.)
2. **Most redundant candidate:** the hub (single dev-page caller) and A2A (script-only caller). Neither has evidence of external traffic here; removing either needs production access logs first. Not proposed for deletion in this slice.
3. **Session identity differs per transport:** hub uses `Context.ConnectionId` and an in-memory static dictionary keyed by it; REST uses a session cookie plus caller-supplied history; AG-UI uses the posted thread. This is the real divergence risk, more than the DTO shapes.
4. **Rate limit lives only in the hub** (per-connection token bucket); REST/AG-UI rely on the HTTP limiter. Not changed.

## Two-session proof

`Tests/Apps/GaApi.Tests/Hubs/ChatbotHubTwoSessionTests.cs` hosts the real `Program` through `TestWebApplicationFactory` (in-memory TestServer), replaces only `IChatIntake` with a gate-driven deterministic double, and connects two `HubConnection`s with `HttpTransportType.WebSockets` only and no negotiate fallback, so a successful connect proves WebSockets over TestServer (not a real network socket). Waits are bounded awaits on `TaskCompletionSource`/`Channel` with a 20 s ceiling; there are no sleeps.

- `TwoOverlappingConversations_StayIndependent_AndEachKeepsOnlyItsOwnContext`: both runs parked before any chunk, releases interleaved B/A/B/A; each connection gets only its own ordered chunks and its own `MessageComplete`; the follow-up turn's `History` holds only that connection's first turn, with distinct `SessionId`s.
- `OneUserDisconnectingMidAnswer_CancelsOnlyTheirRun_AndTheOtherUserCompletes`: A disconnects mid-answer, A's run observes cancellation, B still completes with no error and B's run is never cancelled.

Red check: with the hub's history keyed by a shared constant instead of `ConnectionId` (temporary mutation, reverted), the overlap test fails (A's follow-up history held B's turn). With the real hub both tests pass, so the hub needed no change and this slice is tests-only.

## Limitations

- In-memory TestServer: no real sockets, proxy, Cloudflare tunnel or buffering behaviour.
- The deterministic double bypasses `ProductionOrchestrator`, so this proves transport/session isolation, not agent routing or `ConversationHistoryStore` behaviour.
- The hub's `_conversations` and `_rateLimits` are process-static; fixtures use fresh connection ids so they do not collide, but a future test asserting on global hub state would need isolation.
- Stall-timeout and rate-limit paths are covered elsewhere (`ChatbotHubStallTests`) and not repeated here.
