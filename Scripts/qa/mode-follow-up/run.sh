#!/usr/bin/env bash
# Characterize the old behavior, then run the intentionally wrong and restored candidates.
# No external model, credentials, deploy, merge, or unbounded retry.
set -euo pipefail
base=e8ab4e68629c3e3f89222dbee3032c5f1d9d2c6d
prod=Common/GA.Business.ML/Agents/Skills/ScaleInfoSkill.cs
oracle=Tests/Common/GA.Business.ML.Tests/Unit/ModeFollowUpPilotTests.cs
project=Tests/Common/GA.Business.ML.Tests/GA.Business.ML.Tests.csproj
focused='FullyQualifiedName~ScaleInfoSkillTests|FullyQualifiedName~ModesSkillTests|FullyQualifiedName~ModeFollowUpPilotTests'
guard() { printf '%s  %s\n' '2d55e6369765759489865fdc9c3f2f61a44bee3172bca34a6fb4052c39dbe186' "$oracle" | sha256sum --check; }
results="$PWD/mode-feedback-results"
mkdir -p "$results"
git diff --exit-code -- "$prod"
trap 'git restore -- "$prod"' EXIT
run() {
  local stage="$1" filter="$2"
  guard || return 1
  dotnet test "$project" --no-restore -p:RunAnalyzers=false --filter "$filter" --results-directory "$results" --logger "trx;LogFileName=$stage.trx" >"$results/$stage.log" 2>&1
}
expect_red() {
  local stage="$1" expected_test="$2"
  if run "$stage" "$focused"; then echo "$stage unexpectedly passed"; return 1; fi
  test -s "$results/$stage.trx"
  grep -F "$expected_test" "$results/$stage.log" >/dev/null
}
dotnet restore "$project" -p:NuGetAudit=false >"$results/restore.log" 2>&1
git show "$base:$prod" > "$prod"
expect_red baseline 'Failed HistoricalRewriteMustNotBeAnsweredAsCmajor'
git restore -- "$prod"
# Iteration 1: deliberately use transposition for both operations.
git apply Scripts/qa/mode-follow-up/tonic-only.patch
run tonic-only 'FullyQualifiedName~ModeFollowUpPilotTests&TestCategory=PilotTonicOnly'
expect_red exact-negative 'Failed RootedOrderAndSpellingDistinguishTheOperations'
grep -Eq 'Failed:[[:space:]]+2,' "$results/exact-negative.log"
# Iteration 2: restore the candidate and run the same frozen controls.
git restore -- "$prod"
run exact-positive "$focused"
for stage in baseline tonic-only exact-negative exact-positive; do
  grep -E '^(Passed!|Failed!)' "$results/$stage.log"
done
