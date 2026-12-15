# O0260 — Escape analysis

| | |
|---|---|
| **Status** | ✅ Implemented — shared conservative IR reference-capture analysis |
| **Stage** | Analysis infrastructure |
| **Source** | `Ir/Analysis/IrEscapeAnalysis.cs`, `IrPointerEscapeAnalysis.cs`, `IrModuleAnalyses.Escape`; verified by `EscapeAnalysisTests` |

| **Related** | [O0059](O0059-scalar-replacement.md), [O0161](O0161-function-summaries.md), [O0286](O0286-allocation-elimination.md), [O0171](O0171-alias-analysis.md) |
| **Split from** | [O0161](O0161-function-summaries.md) |

## The idea

Prove that a value — an array, a string, a `TYPE` instance — **never escapes**
the procedure that creates it: its address is never taken, it is never passed
BYREF to an unproven callee, never stored into a global or a file, never named
in inline asm.

Almost every strong transformation downstream is really an escape question:
scalar replacement, allocation elimination, stack promotion, copy elision,
reference-count elision and literal packing each begin by asking it, and today
each answers it separately.

## Applies to

```basic
SUB Work
  LOCAL t AS Point           ' never escapes: eligible for everything
  LOCAL s$                   ' escapes only if passed out
  t.x = 1 : t.y = 2
  PRINT t.x + t.y
END SUB
```

## What it needs

- A shared IR use-list walk and per-formal capture summaries, complementing
  [O0161](O0161-function-summaries.md). Direct forwarding edges propagate
  capture backwards to a fixed point, including recursion.
- PB's escape surface is **small and explicit** — `VARPTR`/`VARSEG`/`STRPTR`,
  BYREF, `DIM … AT`, `FIELD`, file `GET`/`PUT`, inline asm, external calls —
  which is what makes the analysis tractable here.

## Shared analysis contract

**Must:** provide a read-only, cached module analysis, `IrModuleAnalyses.Escape`,
with `ParameterDoesNotEscape(function, index)` and `DoesNotEscape(value)`.
The latter answers whether a procedure-local alloca or pointer-returning call result's explicit uses (or a formal parameter's uses)
can expose its reference beyond the procedure; it does not establish unique
ownership, freshness, absence of aliases, or absence of reads/writes. This
covers frame storage (including fixed arrays and TYPE fields) and pointer SSA
handles (including strings and dynamic arrays).

- Given only loads/stores through a pointer and derived GEPs or pointer-preserving
  bitcasts, when queried, then its reference is non-escaping.
- Given a pointer passed to a known direct internal callee, when every matching
  formal is proven non-capturing, then the call does not itself cause escape.
  Parameter summaries propagate capture through recursive call chains to a fixed
  point. A callee may still read or write through its parameter.
- Given an unknown, external or indirect callee, pointer-as-value store (even
  into a local cell), return, address-to-integer conversion, opaque use, or
  inline assembly/error handler, then the proof fails closed. Global, loaded, arbitrary derived, detached,
  and foreign roots are not procedure-local values.
- Given a checked declaration of the runtime's borrowed string length query,
  then its handle is not captured; no general purity-to-no-capture inference
  is permitted.

**Should:** reuse the existing `IrPointerEscapeAnalysis` walk rather than
duplicate it. Its original strict, function-local query must still reject
calls: O0065 and byte-store packing require local visibility of memory accesses,
not just non-capture.

**Could:** teach additional consumers and runtime contracts when their separate
ownership and mod/ref obligations are established.

**Won't:** rewrite IR, change generated output, infer arbitrary memory-stored
aliases, infer freshness of returned handles, or treat a pointer comparison,
phi/select, unmodeled intrinsic or external signature as proof of non-capture.
No new dependencies. The analysis is deliberately read-only; existing strict
memory-observer clients retain their original contract. The dialect regression
checks unchanged IR and exact emulator output in both optimizer modes.

Reference concepts: [LLVM pointer capture](https://llvm.org/docs/LangRef.html#pointer-capture)
and [Choi et al., Escape Analysis for Java](https://research.ibm.com/publications/escape-analysis-for-java)
(method summaries). This is an original implementation of the PB IR contract,
not a port of external implementation code.
