# O0368 — Unlikely `CASE` arm outlining

| | |
|---|---|
| **Status** | ⬜ Planned |
| **Stage** | Layout |
| **Related** | [O0029](O0029-select-jump-table.md), [O0366](O0366-hot-cold-function-splitting.md), [O0393](O0393-jump-table-near-dispatch.md) |

## The idea

A `SELECT CASE` with many arms spreads its rare arms through the middle of the
dispatch region. Moving them out compacts the frequently taken arms around the
dispatch — so the table, the range check and the hot arms share a page.

## Applies to

```basic
SELECT CASE key%
  CASE 27 : ...              ' Escape: rare
  CASE 13 : ...              ' Enter: common
  CASE 32 : ...              ' Space: very common
  ...
END SELECT
```

## What it needs

- Per-arm counts ([O0268](O0268-profile-collection.md)); arms that end in an
  error or an `END` are statically classifiable as cold without one.
- The jump table's entries are absolute or base-relative, so moving an arm is
  free — the table just points further away
  ([O0393](O0393-jump-table-near-dispatch.md) keeps the *table* near instead).

## Specification

- **Must:** keep dispatch keys, first-match semantics, default, CFG edges, phi
  inputs, instructions and block identities unchanged. Only physical placement
  changes; no calls, new stack frames or jump-table entry rewrites.
- **Must:** apply only to optimized SPEED selection, with at least four distinct
  explicit switch destinations and a mixture of cold and non-cold destinations.
  Preserve the selector's dominance-safe order within each partition.
- **Must:** without profile evidence, classify an exclusively owned arm ending
  in `ret` or `unreachable` as cold only relative to a nonterminal arm. Do not
  infer rarity from a CASE constant, source position or body size.
- **Should:** accept current-CFG per-destination edge counts from O0268.
  When all distinct outgoing edges (including default) have observations and
  the maximum is positive, classify counts at most one tenth of the maximum
  as cold; this supersedes the static heuristic. Incomplete or all-zero
  observations fall back to the static rule.
- **Must:** move only single-entry, exclusively owned arm regions, keeping
  shared joins, entry, address-taken blocks, indirect transfers and definitions
  with external non-phi uses in place. Decline opaque error/assembly functions.
- **Could:** target-specific cache/page profitability and cross-function cold
  sections are future refinements; **won't** extract callable helpers or change
  dispatch strategy in this pass.

### Observable behavior

Given a multi-arm integer switch with an early terminal arm and continuing
arms, when selecting for SPEED, then its cold region follows the hot body and
all original destinations remain reachable via the same keys. Given a complete
profile with a rare rejoining arm, the same placement applies without changing
the join's phi inputs. Given SIZE, disabled optimization, a shared arm, or no
coldness evidence, the original selection order remains unchanged.

The independent layout rule uses the public
[LLVM branch probability documentation](https://llvm.org/docs/doxygen/classllvm_1_1BranchProbabilityInfo.html)
as background for terminal/unreachable coldness, not implementation code.
LLVM is Apache-2.0 WITH LLVM-exception; no upstream code is imported.
