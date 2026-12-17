# Guitar Alchemist glossary

See [CONTEXT.md](CONTEXT.md) for the existing repository glossary. The terms below describe the proposed chatbot session contract; they do not imply that it is already implemented.

## Musical session context

- **Shared musical context**: The instrument-independent intent for a passage: for example, the progression, requested sounding key, mode or melody. It is shared by the instrument projections, not reconstructed from the chat transcript on every turn.
- **Companion projection**: One realization of the shared context on a particular setup. Each projection has its own instrument, tuning, capo, voicings and fingerings. Standard guitar, Drop D guitar and ukulele can coexist. A projection is not the source of truth for another projection's fingerings.
- **Preservation constraint**: A property that must survive a projection, such as the chord sequence, sounding key or exact melody pitches and octaves. A **degree of freedom** is a property the arranger may change, such as inversion, voicing or fingering. A **preference** ranks otherwise valid solutions. If no solution satisfies all constraints, report the conflict and propose a specific relaxation without applying it automatically.
- **Requested key, shape key, sounding key**: The key the player wants, the key implied by the untransposed fingering shapes, and the key actually heard, respectively. Derive the sounding result from the notes produced by the current setup. Do not treat the requested key, shape key and sounding key as interchangeable.
- **Session transition**: A validated command applied to the shared context or to a named projection. Keep unknown values distinct from explicit values such as no capo. A what-if command computes a preview without editing the session. A committed change is recorded so replaying the validated commands reconstructs the same state without calling a model. A model may propose a command; it does not own session state.

**Round-trip example:** Start with a ii–V–I in C on guitar. Create a ukulele projection that preserves the progression and sounding key but can choose different inversions and fingerings. Switch back to guitar: the original guitar setup and fingerings must still be there. If a later request also locks an exact melody pitch that the ukulele cannot reach, report that constraint rather than silently changing its octave.
