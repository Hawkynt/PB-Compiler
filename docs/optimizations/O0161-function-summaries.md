# O0161 — Function summaries (mod/ref, escape, termination)

| | |
|---|---|
| **Status** | ✅ Implemented — conservative summaries consumed by dead-call elimination and memory forwarding |
| **Stage** | Whole-program analysis infrastructure |
| **IR** | `Ir/Passes/FunctionSummaries.cs`, `Ir/Passes/RedundantMemory.cs`; regression coverage in `FunctionSummariesTests` |
| **Related** | [O0025](O0025-pure-function-folding.md), [O0016](O0016-value-fact-analysis.md), [O0159](O0159-return-value-propagation.md), [O0171](O0171-alias-analysis.md) |
| **Split into** | [O0260](O0260-escape-analysis.md), [O0261](O0261-termination-analysis.md) |

## The idea

Record, per procedure, a small summary that every other pass can consult:

| Fact | Used by |
|---|---|
| purity / side effects | [O0025](O0025-pure-function-folding.md), CSE, LICM |
| **mod/ref**: which memory it may read or write | [O0016](O0016-value-fact-analysis.md), [O0060](O0060-memory-ssa.md), [O0140](O0140-load-store-motion.md) |
| which arguments it dereferences or writes through | dead-store, aliasing |
| escape behavior of its parameters | [O0059](O0059-scalar-replacement.md) |
| return range / known bits / constant | [O0159](O0159-return-value-propagation.md) |
| termination | loop transforms, idiom replacement |

The single most valuable entry is **mod/ref**. The module-owned memory forwarding pass preserves ordinary loads and stores across a proven non-writing, discardable internal call. Other calls still invalidate the cache; per-location precision and broader value-lattice integration are separate refinements.

## Applies to

```basic
FUNCTION Twice%(BYVAL v%)          ' reads nothing, writes nothing
  Twice% = v% * 2
END FUNCTION

DIM x%, y%, a%(0 TO 9)
x% = a%(3)
y% = Twice%(x%)
PRINT a%(3)                        ' a proven non-writing call preserves the cached load
```

## Contract (O0161)

- **Must:** compute conservative transitive mod/ref facts for every procedure, including recursive call graphs. Unknown or opaque code remains a barrier.
- **Must:** distinguish purity from guaranteed normal return. A call may disappear only when its effects permit discarding and normal return is proven. Acyclic CFGs with return exits and proven returning callees are sufficient; cycles, indirect calls, traps and unknown declarations are not proofs.
- **Must:** preserve the NOINLINE contract, including calls made through wrappers.
- **Must:** reuse the cached module summary in memory forwarding across proven discardable, non-writing internal calls. Standalone function passes, opaque calls and device accesses remain conservative.
- **Should:** expose conservative per-pointer-parameter escape and mod/ref facts, and a constant integer return fact where all explicit returns agree.
- **Could:** refine per-location effects and infer nonconstant ranges.
- **Won't:** prove arbitrary loop bounds or recursive decreasing measures, or replace the shared escape analysis; those refinements belong to O0260/O0261 and O0159.

### Observable behavior

- Given a recursive or cyclic pure body, when summaries are computed, then purity alone never permits deleting its call.
- Given an acyclic pure returning callee, when its unused result is eliminated, then the call disappears.
- Given a call between two equivalent ordinary loads, when the callee is proven harmless, then the second load may reuse the first; unknown or writing calls retain the reload.
- Given a pointer used only for loads, when its parameter summary is queried, then it is read-only and non-escaping; returning or passing the pointer to unknown code is conservative.
- Given matching literal integer returns, when queried, then the constant is available; differing returns give no fact.

Reference: [LLVM language reference](https://llvm.org/docs/LangRef.html) (memory effects, captures, willreturn); semantic reference only, no external implementation reused.
