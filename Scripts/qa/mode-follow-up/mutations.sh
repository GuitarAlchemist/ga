#!/usr/bin/env bash
set -euo pipefail
prod=Common/GA.Business.ML/Agents/Skills/ScaleInfoSkill.cs
oracle=Tests/Common/GA.Business.ML.Tests/Unit/ModeFollowUpPilotTests.cs
display=Tests/Common/GA.Business.ML.Tests/Unit/ModeDisplayMutationGuardTests.cs
project=Tests/Common/GA.Business.ML.Tests/GA.Business.ML.Tests.csproj
original='FullyQualifiedName~ModeFollowUpPilotTests'
strict="$original|FullyQualifiedName~ModeDisplayMutationGuardTests"
results="$PWD/mode-mutation-results"
mkdir -p "$results"
prod_hash=$(sha256sum "$prod")
test_hash=$(sha256sum "$oracle" "$display")
trap 'git restore -- "$prod"' EXIT

run() {
  local stage="$1" filter="$2"
  [[ "$(sha256sum "$oracle" "$display")" == "$test_hash" ]] || return 99
  dotnet test "$project" --no-restore -p:RunAnalyzers=false --filter "$filter" \
    --results-directory "$results" --logger "trx;LogFileName=$stage.trx" \
    >"$results/$stage.log" 2>&1
}
reject() {
  local stage="$1" filter="$2" test_name="$3" rc=0
  run "$stage" "$filter" || rc=$?
  [[ $rc -eq 1 ]] && test -s "$results/$stage.trx" && grep -F "Failed $test_name" "$results/$stage.log" >/dev/null || {
    echo "$stage: expected assertion $test_name did not fail"; tail -40 "$results/$stage.log"; return 1;
  }
  echo "$stage: mutant killed by $test_name"
}
mutate() {
  git restore -- "$prod"
  [[ "$(sha256sum "$prod")" == "$prod_hash" ]]
  node Scripts/qa/mode-follow-up/mutate.mjs "$prod" "$1"
  [[ "$(sha256sum "$prod")" != "$prod_hash" ]]
}

printf '%s\n' 'SHA-256 of unchanged test files:' "$test_hash"
printf '%s  %s\n' '2d55e6369765759489865fdc9c3f2f61a44bee3172bca34a6fb4052c39dbe186' "$oracle" | sha256sum --check
dotnet restore "$project" -p:NuGetAudit=false >"$results/restore.log" 2>&1
run clean "$strict"

mutate wrong-mode
reject wrong-mode "$original" RootedOrderAndSpellingDistinguishTheOperations
mutate wrong-order
reject wrong-order "$original" RootedOrderAndSpellingDistinguishTheOperations
mutate stale-context
reject stale-context "$original" DeclinesWithoutAValidCurrentParent
mutate wrong-visible-answer
run visible-mutation-survives-original "$original"
echo 'wrong-visible-answer: survived the original fixture'
reject wrong-visible-answer "$strict" RenderedAnswerAgreesWithTheMusicalResult
git restore -- "$prod"
[[ "$(sha256sum "$prod")" == "$prod_hash" ]]
run restored 'FullyQualifiedName~ScaleInfoSkillTests|FullyQualifiedName~ModesSkillTests|FullyQualifiedName~ModeFollowUpPilotTests|FullyQualifiedName~ModeDisplayMutationGuardTests'
for stage in clean wrong-mode wrong-order stale-context visible-mutation-survives-original wrong-visible-answer restored; do
  printf '%s: ' "$stage"
  grep -E '^(Passed!|Failed!)' "$results/$stage.log"
done
