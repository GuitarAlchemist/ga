---
title: Work lanes inside the monolith (map + project-reference lint)
status: proposal
date: 2026-12-10
related:
  - docs/architecture/layers.md
  - docs/adr/0008-modular-monolith-no-package-registry.md
  - Scripts/check-project-references.ps1
---

# Work lanes inside the monolith

Goal (#994): more independent module work **without splitting the repo** (ADR-0008).
This is a map, not a reorganization: no project moved, no CI changed, solution
membership untouched. A lane is an ownership/PR-scoping unit, not a deployable.
Edges below are from the **static** graph (`Scripts/check-project-references.ps1`,
104 projects, 240 `ProjectReference` elements, no cycles at time of writing).

## Static graph vs MSBuild

| | Static lint | MSBuild |
|---|---|---|
| Source | XML of each `*.csproj`/`*.fsproj` | Evaluated project (props, targets, conditions) |
| Comments | ignored (XML parser) | ignored |
| `Condition`, `$(Prop)`, wildcard `Include` | reported as *unevaluated*, never failed | resolved |
| `Directory.Build.props/targets` imports, `Update`/`Remove` | **not seen** | seen |
| Malformed XML | fail | fail (at restore) |
| Unresolved target / cycle | fail (unconditional edges only) | fail (restore/build) |

A green lint does not prove the build graph is sound; it is a fast, build-free
pre-check. Today it reports 0 unevaluated references.

## Lanes → paths

| Lane | Production paths | Test projects | Layer |
|---|---|---|---|
| **Theory** | `Common/GA.Domain.Core/Theory`, `Common/GA.Domain.Services` (theory services), `Common/GA.Business.Config`, `Common/GA.Business.DSL`, `Common/GA.Business.ProbabilisticGrammar`, `Apps/GaMusicTheoryLsp`, `Apps/ga-server/GA.MusicTheory.Service` | `GA.Domain.Core.Tests`, `GA.Core.Tests`, `GA.Business.DSL.Tests`, `GA.Business.ProbabilisticGrammar.Tests`, `GA.MusicTheory.Service.Tests` | 1-3 |
| **Instrument / fretboard** | `Common/GA.Domain.Core/Instruments`, `Common/GA.Domain.Services/Fretboard`, `Common/GA.Business.Core/Analysis/Voicings`, `Common/GA.Business.Core.Analysis.Gpu`, `Apps/ga-server/GA.Fretboard.Service`, `Apps/ga-server/GaApi/CUDA` | `GA.Domain.Core.Tests`, `GA.Business.Core.Tests` | 1-3 |
| **OPTIC-K / search** | `Common/GA.Business.ML/Embeddings`, `Common/GA.Business.ML/Search` and related paths, `Common/GA.Business.Analytics`, `Apps/ga-server/GA.BSP.Service`, `Common/GA.BSP.Core` | `GA.Business.ML.Tests` (filter by namespace) | 4 |
| **Chatbot / intelligence** | `Common/GA.Business.ML/Agents` (the skills live under Agents), `Common/GA.Providers.Anthropic`, `Common/GA.Business.Core.Orchestration`, `Common/GA.Business.Intelligence`, `Common/GA.Business.AI`, `Apps/GaChatbotCli`, `Apps/GaQaMcp`, `Apps/GaMemoryCli`, GaApi `AgUi/Skills/Plugins` | `GA.Business.ML.Tests`, `GaMcpServer.Tests`, GaApi chat tests | 4-5 |
| **Audio / performance** | `Rust/guitar-web-wasm-demo/rust-engine` (Rust/WASM synthesis), `Rust/guitar-web-wasm-demo/tools/damping-fit`, `Apps/hand-pose-service` (Python), `Apps/sound-bank-service` (directory empty in this checkout), `Common/GA.Business.ML/Wavelets`, `Common/GA.Domain.Core/Instruments/Biomechanics`, `GA.Domain.Services/Fretboard/Biomechanics` | none dedicated | 2-4 |
| **UI / 3D** | `Apps/ga-client`, `Apps/ga-dashboard`, `ReactComponents/ga-react-components/src/components` (3D components), `Apps/FloorManager` | `npm run build && npm run lint`, Playwright suites | UI |

Boundary notes (observed, not prescriptive):

- `GA.Business.ML` is shared by two lanes (OPTIC-K/search and chatbot). Its
  internals are split by folder only; ownership is by directory convention, so
  cross-lane PRs there need both lane owners. The AFK policy already fences
  `Agents/Skills/**` and `Agents/Mcp/**` separately.
- Chatbot files under #995 are out of scope for this lane work until that PR lands.
- Audio has no dedicated .NET project or test project; a lane there starts with
  a tracer-bullet slice, not a move.
- `GA.Domain.Core -> GA.Business.Config` is the documented Core exception
  (see `layers.md`); the lint does not judge layer direction.
- `GaApi` is the integration point for every lane (ADR-0005); changes there are
  never lane-private.

## Test commands (per lane)

```powershell
pwsh -NoProfile -Command "Invoke-Pester Scripts/check-project-references.Tests.ps1"   # lint
pwsh Scripts/check-project-references.ps1                                              # static graph gate
dotnet test Tests/Common/GA.Domain.Core.Tests                                          # theory / instrument
dotnet test Tests/Common/GA.Business.DSL.Tests                                         # theory DSL
dotnet test Tests/Common/GA.Business.Core.Tests                                        # fretboard/voicing analysis
dotnet test Tests/Common/GA.Business.ML.Tests --filter "FullyQualifiedName~Search|FullyQualifiedName~Embeddings"   # OPTIC-K (verify filter names)
dotnet test Tests/Common/GA.Business.ML.Tests --filter "FullyQualifiedName~Agents"     # chatbot (verify)
cd ReactComponents/ga-react-components; npm run build; npm run lint                   # UI/3D
```

Filters are proposals; the namespace names were not run in this session.

## Proposed independent PR order

Each step is a thin vertical slice, mergeable alone, lowest blast radius first:

1. This PR: lint + tests + map (additive, no runtime change).
2. Wire the lint into an existing non-required job (separate PR; CI untouched here).
3. Theory lane: smallest `Domain.Core` extraction already named in `layers.md` (ModeCatalog loading).
4. Instrument/fretboard: add a focused test filter script; no moves.
5. UI/3D: independent of .NET lanes; gated by frontend build/lint only.
6. OPTIC-K/search, then chatbot (after #995), because both touch `GA.Business.ML`.
7. Audio: define the project/test seam before any code.

## Remaining unknowns

- Real MSBuild graph (`dotnet build -graph`) not compared with the static one.
- Whether per-lane test filters select non-empty sets.
- Owners per lane (no CODEOWNERS mapping checked).
- Case-sensitivity mismatches in `Include` paths (Windows-authored, Linux-checked).
