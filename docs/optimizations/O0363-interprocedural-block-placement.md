# O0363 — Interprocedural basic-block placement

| | |
|---|---|
| **Status** | ✅ Implemented for adjacent sampled PBU2 procedures within one unit |
| **Source** | `Emit/PostLinkLayout.cs`, `Emit/Linker.cs`, `CodeGen/CodeGenerator.Units.cs`, `Emit/Listing.cs` |
| **Tests** | `PowerBasic.Compiler.Tests/Emit/InterproceduralBlockPlacementTests.cs` |
| **Stage** | Linker layout |
| **Related** | [O0360](O0360-basic-block-fragments.md), [O0366](O0366-hot-cold-function-splitting.md), [O0386](O0386-caller-callee-colocation.md) |

## The idea

Stop treating a procedure as an indivisible unit. Once blocks are placeable
fragments ([O0360](O0360-basic-block-fragments.md)), the hot blocks of *several*
procedures can be laid out together — and the cold blocks of the same procedures
banished elsewhere.

The hot working set then contains the hot **code**, not the hot **functions**,
which is a substantially smaller thing.

## What it needs

- Block-level counts ([O0268](O0268-profile-collection.md)).
- A placement algorithm over blocks with the constraint that every fragment's
  fixups stay resolvable — no reachability may be lost by distance
  ([O0384](O0384-branch-island-minimization.md)).
- Debug/listing output must still be able to describe a procedure whose bytes
  are no longer contiguous ([O0406](O0406-layout-assertion-battery.md)).

## Placement contract

- **Must:** with block counts, cluster hot blocks of adjacent routed procedures
  within each PBU2 code region; leave cold blocks after the hot working set.
  A block is hot when its positive count is at least one tenth of its
  procedure's maximum count. Zero/missing counts are cold in a sampled
  procedure. Completely unsampled procedures, empty fragment bodies and opaque gaps are barriers.
- **Must:** keep stable procedure-qualified block identities, preserve the
  first physical block of each region, preserve each partition's existing
  (O0276) order, and regenerate all terminal branches using only successors
  of the same procedure. Calls remain calls, never cross-procedure fallthrough.
- **Must:** remap exports, internal relative transfers, absolute code targets,
  ordinary fixups and the final linked fragment map. The listing must display
  each physical block range with its unit, procedure and block ID. If a candidate cannot
  be encoded safely, retain the preceding intraprocedural layout.
- **Should:** produce the same order deterministically for equal counts and
  preserve the original layout without a usable profile.
- **Could:** refine the hotness heuristic with cross-procedure call weights
  (O0386).
- **Won't:** move blocks across PBU unit boundaries, opaque code, or entirely
  unsampled procedures; change calling conventions, profile acquisition or
  introduce a new object format. Cross-unit placement would require separate
  ownership of code and data relocation bases.

## Observable behavior

- Given two adjacent procedures with sampled hot and cold blocks, when linked
  with the profile, then their hot blocks precede both cold tails; exports and
  branches still address the correct procedure-qualified block.
- Given an opaque gap, an unsampled procedure or no profile, when linked,
  then the placement does not cross the barrier or change unsampled code order.
- Given a retained short transfer that cannot reach after placement, when
  linked, then the safe preceding layout is retained.
- Given a relocated fragment map, when sampled again, then its original block
  identities are recovered independently of physical procedure contiguity.
- Given a noncontiguous procedure, when the final linked image is described,
  then the listing reports each physical block range separately.
- Given either optimizer mode and any dialect, when a program is linked with
  and without a profile, then the executed output agrees with the unprofiled
  executable (the interpreter-only dialects without procedures exercise the
  linked-image path with their portable main).

Reference: Shen et al., *Propeller: A Profile Guided, Relinking Optimizer for
Warehouse-Scale Applications* (ASPLOS 2023), section 4.7; the hot/cold
partitioning concept is applied independently to the existing PBU2 model,
without importing external code.
