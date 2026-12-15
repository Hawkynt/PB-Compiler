# O0158 — Interprocedural range propagation

| | |
|---|---|
| **Status** | ⬜ Planned (constant-only propagation exists — [O0018](O0018-interprocedural-constant-propagation.md)) |
| **Stage** | Whole-program analysis |
| **Related** | [O0018](O0018-interprocedural-constant-propagation.md), [O0016](O0016-value-fact-analysis.md), [O0160](O0160-call-site-cloning.md) |

## The idea

[O0018](O0018-interprocedural-constant-propagation.md) requires every call site
to pass the **same constant**. That is a narrow condition — but the *union of
the argument ranges* over all call sites is almost always useful even when no
single constant exists.

If a procedure is only ever called with a first argument in `0..99`, its body
can drop bounds checks, narrow arithmetic and fold comparisons exactly as if the
range had been proven locally.

## Applies to

```basic
$ERROR BOUNDS ON
SUB Plot(BYVAL x%, BYVAL y%)
  DIM screen%(0 TO 199, 0 TO 319)
  screen%(y%, x%) = 15        ' checked, because x% and y% are unknown
END SUB

CALL Plot(10, 20)
CALL Plot(100, 50)
CALL Plot(319, 199)
```

## Today

The checks stay: no single call site value dominates.

## Required behavior

`x% ∈ [10,319]`, `y% ∈ [20,199]` from the three call sites — both inside the
array bounds, so both checks are dropped.

## Acceptance contract

- **Must:** Given a fully visible procedure with same-typed integer arguments at
  every direct call, when those arguments have distinct but bounded ranges,
  then comparisons and checks proved by their convex hull fold in the callee.
- **Must:** Given a chain of forwarding calls, when the caller's entry facts
  tighten, then its outgoing argument ranges are reconsidered until stable.
- **Must:** Given an unknown, missing or differently typed argument, an
  escaped/exported callee, an entry point or an opaque error/assembly context,
  then no unsupported entry fact is used. A possibly failing check remains.
- **Must:** Preserve signatures, call effects, fixed-width arithmetic and
  observable output in both optimizer modes. Empty ranges are not entry facts.
- **Should:** Use the existing range transfer functions at each call's block;
  make the facts available to existing comparison and target-gated narrowing
  passes rather than duplicate their logic.
- **Could:** Retain precision through recursive calls when the existing range
  domain can prove it. Start from full type ranges and descend conservatively;
  bounded iteration may leave recursive or very deep chains imprecise.
- **Won't:** Infer pointer/BYREF contents, clone call contexts or propagate return
  ranges as part of this optimization.

## References

GCC's [IPA VRP documentation](https://gcc.gnu.org/onlinedocs/gcc-13.1.0/gcc/Optimize-Options.html)
and LLVM's [IPSCCP interface](https://llvm.org/docs/doxygen/IPO_2SCCP_8h_source.html)
describe the corresponding interprocedural optimization. The implementation is
independent, using PB's existing interval and call-visibility infrastructure;
no GCC (GPL) or LLVM (Apache-2.0 with LLVM exceptions) code is reused.

## What it needs

- The same **ownership** condition [O0018](O0018-interprocedural-constant-propagation.md)
  uses: every call site visible, no address taken. An unseen indirect call
  invalidates the whole range.
- The lattice already exists ([O0016](O0016-value-fact-analysis.md)); what is
  new is seeding a procedure's entry state from the join of its call sites, and
  iterating to a fixpoint over the call graph.
- Where the joined range is uselessly wide, the answer is
  [O0160](O0160-call-site-cloning.md) — clone rather than merge.
