# O0381 — Branch distance minimization

| | |
|---|---|
| **Status** | ✅ Implemented — weighted distance tie-break in profile-guided post-link placement |
| **Stage** | Layout |
| **Source** | `Emit/PostLinkLayout.cs` (`PostLinkLayoutPlanner`) |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/BranchDistanceTests.cs` |
| **Related** | [O0035](O0035-jump-relaxation.md), [O0382](O0382-post-layout-branch-relaxation.md), [O0365](O0365-maximum-weighted-fallthrough.md) |

## The idea

Minimize the **execution-weighted distance** between branches and their targets.
Short distances mean short encodings ([O0035](O0035-jump-relaxation.md)), fewer
bytes fetched, and on a paged target a branch that stays inside the current
page.

It is the secondary objective that rides along with fall-through maximization:
where two orders give the same fall-through weight, the one with shorter jumps
wins.

## What it needs

- Edge weights and a placement search
  ([O0365](O0365-maximum-weighted-fallthrough.md)) with distance as a second
  term in the cost function.
- Re-relaxation afterwards, since the whole point is that some near branches
  become short ones ([O0382](O0382-post-layout-branch-relaxation.md)).
- The metric itself — **weighted branch distance** — is one of the statistics
  the layout battery should report
  ([O0406](O0406-layout-assertion-battery.md)).

## Placement contract

- **Must:** preserve entry block #0, block identities, CFG and the primary
  weighted fall-through objective. For equal fall-through weight prefer the
  smaller weighted byte distance; keep the existing order on an exact tie.
- **Must:** use positive, validated profile edge counts. Empty profiles leave
  the layout unchanged; stale edges retain the existing rejection behavior.
- **Should:** consider both the original and greedy chained order, then
  try a deterministic adjacent-block sweep (excluding entry) for functions
  of at most 128 blocks. Accept only strict lexicographic improvements.
- **Could:** expose the same metric over final linked fragments to O0406
  (available as `PostLinkLayoutPlanner.MeasureWeightedBranchDistance`).
- **Won't:** solve the global combinatorial optimum, move blocks across
  functions, or introduce a new branch encoder or profile format.

For placement, pack the existing fragment lengths in each proposed order.
The distance of an edge is the absolute byte difference between the end of
its source fragment and the start of its target. A forward fall-through
has zero distance; a backward edge includes the bytes traversed back to the
target. Sum distance times execution count using wide unsigned arithmetic.
This is a fragment-end estimate, not the displacement of an individual
machine instruction; terminal sizes may change during O0382 relaxation.
The same metric on final linked offsets measures the resulting layout.

## Observable behavior

- Given a hot fall-through and a colder branch separated by an unrelated
  large fragment, when an equal-fall-through order moves the target nearer,
  then the linker chooses that order and re-relaxes the long branch.
- Given a shorter order that sacrifices weighted fall-through, the primary
  objective wins.
- Given equal scores or no positive profile, the original order remains.
- Given maximal edge counts, scoring must not wrap or confuse distinct
  fall-through weights.

Reference: Newell and Pupyrev, *Improved Basic Block Reordering*
([LLVM ExtTSP design discussion](https://reviews.llvm.org/D113424)).
The general locality objective informs this independently implemented,
lexicographic extension of the existing planner; no external code is reused.
