# Demos

Small .NET programs that show parts of Guitar Alchemist. For the web demos, see
<https://demos.guitaralchemist.com/test>.

Run one from the repo root, in an interactive terminal:

```powershell
dotnet run --project "Demos/Advanced/BSPDemo"
```

Status comes from running each console demo on 2026-12-20. None of the
console demos that ran needed MongoDB, Ollama or an API key.

## Working

| Demo | What it shows |
|---|---|
| `Advanced/AdvancedMathematicsDemo` | Linear algebra and other math features applied to music |
| `Advanced/AIIntegrationDemo` | Semantic search, recommendations and style analysis. Results are **simulated**; no model is called |
| `Advanced/BSPDemo` | Triads, set relationships and the BSP tree idea. See its [README](Advanced/BSPDemo/README.md) |
| `Music Theory/AdvancedFretboardAnalysisDemo` | Difficulty, stretch, fingering and ergonomics of chord shapes |
| `Music Theory/MusicalAnalysisApp` | Menu-driven analysis; needs an interactive terminal |
| `Performance/HighPerformanceDemo` | SIMD, parallel and memory techniques. Some timings round to 0 ms, so do not quote the speedups |

## Needs work

| Demo | Problem |
|---|---|
| `Music Theory/FretboardChordTest` | Runs, but shows "Unknown" as the symbol of common chords such as C, G and D major |
| `Music Theory/PracticeRoutineDSLDemo` | 0 of 3 examples parse: the parser rejects the first line at column 8 (`Expecting: identifier or '"'`) |
| `Advanced/InternetContentDemo` | Same DSL error, 0 of 3 examples parse |
| `Performance/PerformanceOptimizationDemo` | Stops in the dataflow part: `ParseMusicalInput` reads the word `input` as a number |
| `Performance/GpuBenchmark` | Disabled: it only prints a message, the GPU services do not exist |
| `IntelligentAnalysis` | Does not compile: it uses a removed namespace. Not in `AllProjects.slnx` |
| `Music Theory/FretboardExplorer` | Blazor app that expects GaApi on port 7001. Package restore failed on the test machine, so it was not run. Not in `AllProjects.slnx` |

## Tools, not demos

These live here for historical reasons. CI, skills or checked-in data depend on
them, so do not delete them with the demos.

| Project | Role |
|---|---|
| `Music Theory/FretboardVoicingsCLI` | Lists voicings and writes the OPTIC-K index. Run it with `--help`, and follow `.claude/skills/optic-k-rebuild/SKILL.md` for a rebuild |
| `VoicingAnalysisAudit` | Read-only audit of the voicing corpus, run by `quality-snapshot.yml` |
| `ScaleCatalogGenerator` | **Overwrites** `Common/GA.Business.Config/ExtendedScales.yaml` |
| `AtonalModalFamiliesGenerator` | **Overwrites** `AtonalModalFamilies.yaml` |

The two generators compile, but were not run because they write to the repo.
