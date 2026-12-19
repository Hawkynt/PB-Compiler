# O0394 — Literal pool placement

| | |
|---|---|
| **Status** | ✅ Implemented — hot-loop literal islands; measured per-literal counts remain a Could |
| **Stage** | Final IR literal layout and native image emission |
| **Source** | `Ir/Passes/LiteralPooling.cs`, `Ir/Analysis/LiteralPoolPlacement.cs`, native emitters |
| **Tests** | `LiteralPoolPlacementTests`, `LiteralPoolingTests`, `tests/diff/LITHOT.BAS` via `scripts/run-diff-tests.sh` (sidecar `LITHOT.diff`) |
| **Gate** | `--optimize`, except size objective |
| **Related** | [O0011](O0011-literal-overlap-pooling.md), [O0393](O0393-jump-table-near-dispatch.md), [O0285](O0285-constant-data-merging.md) |

## Requirements

Constants are placed near their hot consumers, while cold constants are pooled
and deduplicated elsewhere. The existing O0011 byte containment proof and packing
are the starting point; changing the order of the global declarations alone is
not physical placement.

- **Must:** Classify eligible literals referenced inside reachable natural loops
  as hot; all others stay cold. Reuse the existing loop analysis and bounded,
  read-only literal-use proof. Choose one region per literal (deepest loop first,
  with stable function/header name tie breaks); do not duplicate identical
  interned literals merely because they have several readers.
- **Must:** Pack only within one region, preserving cold/cold and same-region
  containment, offsets and explicit lengths. Preserve exact bytes, including
  NUL and non-ASCII bytes. Do not move literals with unproved uses.
- **Must:** In closed native images, emit hot literal bytes at a safe
  non-fallthrough block boundary near a reference in the owning function.
  Use symbolic addresses and existing relocation machinery, never a hard-coded
  displacement. Retain the ordinary tail data pool as fallback when no safe
  boundary or reference survives machine lowering.
- **Must:** Keep placement disabled for unoptimized and size-oriented builds,
  linked DOS units, and source modules with opaque assembly or raw-address
  observations. Hosted C/LLVM/BASIC writers retain their existing pooling;
  physical layout is owned by their downstream toolchain.
- **Should:** Prefer the closest safe boundary in emitted block order; avoid
  introducing a branch on a hot path merely to skip data. Measure the loss
  of containment in bytes rather than claiming an unmeasured speedup.
- **Could:** Use measured per-literal execution counts instead of static depth.
- **Won't:** Guarantee a specific cache-line/page distance, duplicate constants
  across functions, relocate arbitrary mutable globals, or add target-specific
  PC-relative range constraints that the current native targets do not require.
  O0285's general byte data and immediates are separate optimizations.

## Observable behavior

- Given a cold host containing a hot literal, when placement is enabled, then
  both survive; a contained literal in the same hot loop still shares its host.
- Given a cold-only pair, when optimized, then the ordinary containment saving
  remains. Given optimization disabled or size selected, then there is no hot
  region split.
- Given a hot reader in a native function, when the image is emitted, then its
  literal lives after a non-fallthrough block, not in the cold tail.
- Given multiple readers, an opaque use, or a missing safe boundary, when
  planning placement, then ownership is deterministic or falls back to the
  ordinary pool as appropriate.
- Given the same BASIC program under every dialect, when compiled in either
  optimizer mode, then its observable output is byte-identical. Verify actual
  execution and layout separately; compare against the vintage oracle whenever
  the differential toolchains are available.

## Reference

Arm's [LTORG directive](https://support.arm.com/documentation/101754/0615/armasm-Legacy-Assembler-Reference/armasm-Directives-Reference/LTORG?lang=en)
documents the general safety principle of placing literal data after an
unconditional transfer or return. This implementation uses the repository's own
IR, machine instructions and symbolic labels; no external implementation code
or dependencies are incorporated.
