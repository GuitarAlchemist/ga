---
id: 2026-12-28-language-lab-pitchclass
date: 2026-12-28
status: active
domain: cross
question: Can an independent Blood finite oracle detect a pitch-class canonicalization regression in GA's fixed 12-bit domain, and what remains for Rattle?
hypotheses:
  - claim: C# and Blood agree with individual pitch-member enumeration on the frozen finite domain.
    refuted_if: Any fixture differs or the deliberate Blood TnI regression survives.
tools: [dotnet, blood, independent-enumeration]
artifacts: state/research/language-lab-pitchclass/
validators: []
confidence: medium
supersedes: null
superseded_by: null
---

# Language lab: pitch-class canonicalization

**Date:** 2026-12-28  
**Type:** research, not a commitment to build.

## TL;DR

The existing C# implementation and an independent Blood VM model agree with a finite enumeration oracle for the tested 12-bit domain. The deliberate Blood canonicalization mutation was detected. Rattle remains an unexecuted scalar theorem draft, and native cross-language performance is not measured.

## 1. Question

Can we catch quotienting regressions before they propagate into GA's mathematical core, without introducing a new production language or conflating pitch-class-set identity with voicing identity?

## 2. Hypothesis

Any mismatch on the exact fixture bank or undetected deliberate mutation refutes the finite-oracle acceptance claim. This is an engineering regression study, not a novelty claim. Rattle proof and refinement, native timings and retrieval outcomes require independent evidence.

## 3. Method

See the [repeatable commands, exact source pin and scope](../../state/research/language-lab-pitchclass/README.md) and [fixture contract](../../state/research/language-lab-pitchclass/fixtures.json). The two tested implementations use individual pitch-member enumeration for expected values. The C# test invokes the existing GA assembly; Blood evaluates a separate implementation in its VM.

## 4. Evidence

[Machine-readable verdict](../../state/research/language-lab-pitchclass/verdict.json) and [negative/positive logs](../../state/research/language-lab-pitchclass/evidence/). 98,304 signed transpositions, 8,192 extreme transpositions, 4,096 inversions and 8,192 prime-form checks per implementation pass. 352 Tn classes and 224 TnI classes. Blood mutant exits 1; restored tests exit 0. Rattle NOT_RUN; native Blood unavailable in the test environment.

## 5. Verdict

Partial GO for an independent research regression coupon; HOLD for theorem/production adoption. Medium confidence in the bounded finite fixture evidence; no general musical or performance extrapolation. No schema, dependency, index, or production changes. Independent review of the proposed artifact remains separate from the recorded experiment.

## 6. Next

Reproduce on a matching GA assembly in a permitted cloud lane, run genuine Rattle proof and proof mutations, extend the theorem to packed-set refinement, and compare native implementations only in equivalent modes on one machine.
