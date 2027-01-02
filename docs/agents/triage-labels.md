# Triage Labels

The skills speak in terms of five canonical triage roles, mapped here to the label strings used in `GuitarAlchemist/ga` GitHub Issues.

| Label in mattpocock/skills | Label in our tracker | Meaning                                  |
| -------------------------- | -------------------- | ---------------------------------------- |
| `needs-triage`             | `needs-triage`       | Maintainer needs to evaluate this issue  |
| `needs-info`               | `needs-info`         | Waiting on reporter for more information |
| `ready-for-agent`          | `ready-for-agent`    | Fully specified, ready for an AFK agent  |
| `ready-for-human`          | `ready-for-human`    | Requires human implementation            |
| `wontfix`                  | `wontfix`            | Will not be actioned                     |

Canonical defaults are used verbatim (no pre-existing ga triage vocabulary); The labels must exist before `gh issue edit --add-label` can apply them. The 2026-12-10 audit found `needs-info` missing; a maintainer should create it explicitly before using that role. Edit the right-hand column to match any labels you adopt.
