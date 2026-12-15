# O0397 — Indirect target clustering

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Layout |
| **Source** | [Indirect target clustering](../../PowerBasic.Compiler/CodeGen/CodeGenerator.IndirectTargetClustering.cs) |
| **Tests** | [IndirectTargetClusteringTests](../../PowerBasic.Compiler.Tests/CodeGen/IndirectTargetClusteringTests.cs) |
| **Related** | [O0271](O0271-indirect-call-promotion.md), [O0279](O0279-whole-program-devirtualization.md), [O0398](O0398-branch-target-alignment.md) |

## The idea

The set of procedures reachable through a procedure pointer — the targets of a
dispatch table, a callback array, a delegate — are executed in alternation, so
they belong **together**. Clustering them improves instruction locality and, on
targets with a branch-target buffer, its hit rate.

The compiler already knows the candidate set: every address-taken procedure is
recorded in `CallBindings` for reachability
([O0022](O0022-dead-procedure-elimination.md)).

## Applies to

```basic
DIM handlers(0 TO 15) AS FUNCTION(LONG) AS LONG      ' pb36 delegate array
```

## What it needs

- The address-taken census, refined per **pointer variable** so that the
  candidates of one table cluster together rather than all address-taken
  procedures forming one blob ([O0279](O0279-whole-program-devirtualization.md)
  needs the same refinement).
- Placement weights from the profile, since a 16-entry table usually has two hot
  entries.

## Placement contract

- **Must:** group explicit procedure-address assignments by their bound destination
  variable (all elements of a table share one identity). Include implicit CODEPTR32
  rewrites and lifted lambdas. The census is a locality hint, not a closed-world
  proof: it must never change reachability or the procedure identity denoted
  by a code pointer. Its numeric address can change with physical layout.
- **Must:** in optimized standalone DOS images, emit surviving members of each
  group together in the source-procedure order and cluster their far-entry
  thunks independently. Runtime and generated helper emission is unchanged.
  Merge overlapping groups
  transitively; preserve source order for unrelated procedures and use it to
  break ties. Never duplicate a procedure or resurrect a removed definition.
- **Should:** use existing post-link profile entry-block counts to put hotter
  members first within a group, without inventing heat for missing counts.
- **Must not:** change unoptimized, separately linked or unit emission order.
- **Could:** refine indirect candidates through interprocedural pointer copies
  and target-specific call-site profiles in a later extension. No devirtualization
  or new profiling format is part of this layout pass.

## Behaviour

Given interleaved definitions assigned to different callback variables, when
optimized standalone code is emitted, then each group's surviving bodies and
far thunks are contiguous and calls produce the same output as before.
Given missing or tied profile counts, then source order is stable within a
group; given unequal counts, then hotter targets precede colder ones.
Given disabled optimization, then original emission order is retained.

Background: LLVM BOLT's function-ordering documentation
(https://llvm.org/docs/CommandGuide/llvm-bolt.html) motivates profile-weighted
code locality. This is an independent placement policy over existing compiler
symbols, not a port of LLVM code.
