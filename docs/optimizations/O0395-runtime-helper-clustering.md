# O0395 — Runtime helper clustering

| | |
|---|---|
| **Status** | ✅ Implemented (procedure-section granularity) |
| **Stage** | Layout, after runtime trimming |
| **Source** | `CodeGen/RuntimeTrimmer.cs`, `CodeGen/CodeGenerator.cs`, `Runtime/DosRuntime.Core.cs` |
| **Tests** | `CodeGen/RuntimeHelperClusteringTests.cs` |
| **Gate** | `--optimize` |
| **Related** | [P0001](P0001-runtime-trimming.md), [O0361](O0361-weighted-call-graph-clustering.md), [O0372](O0372-shutdown-code-isolation.md) |

## The idea

Runtime routines that are **used together** should sit together: string
allocation, concatenation and release; the number formatter and its digit
helpers; the array engine and its bounds reporter. A string-heavy program calls
`StrMem`, `StrCat` and `StrFree` in the same breath, and today they are placed by
section order rather than by affinity.

[P0001](P0001-runtime-trimming.md) already selects the minimal section set; this
orders what survives.

## What it needs

- Call affinity between runtime labels, which the trimmer's reachability graph
  **already computes** — it maps every section to the labels it references, which
  is exactly the affinity graph.
- Placement of intact runtime procedure sections before final assembly. Unlike
  [O0360](O0360-basic-block-fragments.md), this does not need to recover or move
  already-assembled basic blocks.

## Placement contract

- **Must:** After P0001 reachability, order only surviving DOS runtime procedure
  sections when optimization is enabled. Keep the closure, entry stub, data,
  constants, BSS and unoptimized emission unchanged.
- **Must:** Treat each existing procedure section as an indivisible emission
  fragment; internal labels, fall-through and local short branches stay together.
  Pre-bind the runtime symbol surface as in P0001 so forward references remain
  symbolic until the assembler resolves them.
- **Must:** Build a symmetric static affinity from the trimmer's distinct
  cross-section label references, counting one per referenced label in each
  direction. Ignore data providers and discarded sections.
- **Should:** Prefer the strongest available adjacent affinity, using the original
  section order for ties. Keep the original order unless the sum of neighboring
  affinities strictly increases. The result is a deterministic permutation,
  not a new reachability pass.
- **Could:** Add measured call frequencies and finer routine-level boundaries
  when independently placeable runtime fragments are available.
- **Won't:** Guess basic-block boundaries from machine bytes or reorder opaque
  foreign runtime code.

## Implementation

`RuntimeTrimmer.Analysis.OrderProcedures` builds the affinity matrix, merges
chain endpoints in descending edge-weight order, and accepts only a strictly
better neighboring-affinity score. `DosRuntime.EmitOrderedProcedures` emits
these fragments using the ordinary symbolic assembler. No new runtime or
third-party dependency is needed.

## Acceptance

Given separated related procedure sections, when the optimizer places them,
then their adjacency score improves without adding or dropping sections.
Given equal scores or no affinity, then original order is retained.
Given runtime-dependent strings, numeric printing and arrays in any dialect,
when compiled in both optimizer modes, then the executed output and exit
status match exactly.

Reference: Pettis and Hansen, *Profile Guided Code Positioning* (PLDI 1990),
https://doi.org/10.1145/989393.989433 — procedure proximity as a layout objective;
this static heuristic is independently implemented using the existing trimmer
graph rather than importing external implementation code.
