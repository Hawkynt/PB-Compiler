# O0135 — Loop-phi constants and backedge elimination

| | |
|---|---|
| **Status** | ✅ Implemented |
| **IR** | `Ir/Passes/Sccp.cs`, `Ir/Passes/RangeCheckElim.cs`, `Ir/Passes/SimplifyCfg.cs` (existing production pipeline) |
| **Tests** | `LoopPhiConstantsTests`, `SccpTests`, `tests/diff/**/O0135.BAS` (historical oracles; execution requires their toolchains) |
| **Stage** | SSA mid-end |
| **Related** | [O0017](O0017-sccp.md), [O0114](O0114-loop-unswitching.md), [O0002](O0002-dead-code-elimination.md) |

## Specification

A loop-carried SSA value with an entry seed and only identical executable
incoming values (including references to the phi itself) is invariant.
SCCP must substitute the proven constant and remove the constant phi; a
different executable input, an unknown seed, or an unseeded cycle must not
be mistaken for a constant.

A conditional latch can use a comparison computed before the loop. Its
value may be unknown at the definition but decidable under facts that
dominate the loop header. Fold only the latch's use, not other uses of the
comparison. A comparison defined in the header or latch can also be decided
at its own program point. Use the existing value-fact analysis and CFG
cleanup: an untaken backedge loses its phi inputs, even when the header
survives. Retain all executable work, exits and side effects. An always-taken
backedge stays a cycle; do not infer termination or delete an intentional
wait. A taken backedge alone does not establish that the loop is infinite
(e.g. other exits or traps may exist).

### Requirements (MoSCoW)

- **Must:** preserve changing or unknown recurrences and all observable
  behavior; remove proven constant phis and untaken backedges; retain taken
  backedges. Work under both optimization objectives.
- **Should:** use header/latch value facts for invariant comparisons and
  preserve all other uses of such comparisons.
- **Could:** report a statically nonterminating loop separately when an
  independent termination diagnostic exists.
- **Won't:** speculate about termination, duplicate the SCCP lattice or
  introduce a dialect-specific transformation.

### Observable behavior

- Given a loop phi seeded with 5 and fed by itself, when SCCP runs, then
  its uses see 5 and the phi is removed.
- Given a changing or unknown loop-carried value, when SCCP runs, then
  the recurrence remains.
- Given a pre-loop comparison whose result is forced by the entry guard,
  when range folding and CFG cleanup run, then the latch takes only the
  feasible edge; any other use of the original comparison is unchanged.
- Given an unknown latch condition, when the same passes run, then both
  edges remain. Given an always-taken backedge, the cycle remains.

## Applies to

```basic
DIM i%, base%, s%
base% = 5
FOR i% = 1 TO 100
  s% = s% + base%
NEXT
```

The current production SSA tier already solves self-referential phis in
[O0017](O0017-sccp.md); [O0052](O0052-ir-simplify-cfg.md) removes trivial
phis and repairs CFG edges. [O0016](O0016-value-fact-analysis.md) supplies
program-point facts. Extend these existing passes rather than the historical
AST-tier design.

## References

- Wegman and Zadeck, *Constant Propagation with Conditional Branches* (1991),
  [publication](https://research.ibm.com/publications/constant-propagation-with-conditional-branches).
- [LLVM Loop Terminology](https://llvm.org/docs/LoopTerminology.html), for
  natural loop and termination distinctions. No external implementation code
  is reused.
