# O0401 — Layout-aware inlining

| | |
|---|---|
| **Status** | ✅ Implemented (IR footprint estimate) |
| **Stage** | Whole-program |
| **Source** | `Ir/Passes/Inliner.cs`, `Ir/Passes/IrInlineLayout.cs`, `Ir/Passes/IrInlineGrowthLedger.cs`, `Ir/Passes/IrMiddleEndPipeline.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/LayoutAwareInliningTests.cs`; differential fixtures `tests/diff/INLLAY.BAS`, `tests/diff/DIFF30.BAS` |
| **Related** | [O0269](O0269-profile-guided-inlining.md), [O0006](O0006-inlining.md), [O0375](O0375-working-set-minimization.md) |

## The idea

The inliner's cost model counts call overhead against callee size. That is the
right model for a machine with infinite fetch bandwidth. On a real one, inlining
a body into ten call sites **grows the hot working set tenfold** — and can cost
more in fetch and page traffic than the ten calls it removed.

Including instruction-cache and page cost in the inline decision is what turns
"inline everything small" into a defensible policy.

## Applies to

Every IR inline decision — and especially the trivial-method inlining
([O0200](O0200-trivial-method-inlining.md)) that `pb36`'s object model relies
on, where the multiplier is large.

## What it needs

- The layout's page/line accounting available to the inliner, which means
  inlining and layout stop being independent phases
  ([O0402](O0402-layout-aware-outlining.md) is the same coupling seen from the
  other end).
- Profile weights ([O0268](O0268-profile-collection.md)) to know which call
  sites are worth the growth.

## Specification

### Must

- Preserve all existing legality checks, optimizer gating and instruction-count hard caps.
- Price each otherwise eligible direct call using the estimated caller footprint before
  and after inlining, and the cumulative positive growth already accepted for the same
  callee in this middle-end run. Rejected calls spend nothing.
- Preserve the O0269 execution-count budget (including explicit zero and missing counts).
  A hot edge may earn more budget; it cannot bypass legality or the hard cap.
- Apply the same policy to ordinary, SIZE, SPEED and context-specialized IR inlining.
  The native and hosted middle-end entry points accept the same optional layout and
  call-edge lookup as the standard pipeline. No optimization means no inlining.

### Cost model

The default pre-selection estimate uses four bytes per IR instruction, 64-byte
cache lines and 4096-byte pages; these are heuristic units, not machine measurements.
A caller can supply a different positive geometry and a function-start offset lookup
from a candidate layout. Count the caller's current IR instructions (including previously
accepted clones). Assume an aligned function start when the lookup has no estimate
and estimate positive net growth as `max(0, callee instructions - 2 - argument count)`
instructions: CALL/RET and argument transfers are the existing O0269 savings proxy.
Do not credit removal of the original callee, which may have other callers.

For nonzero growth, compute the marginal number of occupied caller lines and pages
using ceiling division before and after the estimated insertion. Also account for the
total estimated duplicated bytes for this callee, including this candidate: count its
complete lines and complete pages. Charge the larger of the two line counts
and eight times the larger of the two page counts, in addition to the callee's IR
instruction count. Accept only if the total fits the existing inline budget.
A non-growing candidate pays no layout surcharge. Recompute the caller estimate
on each decision; the cumulative duplication ledger is shared across the middle-end's repeated sweeps.
A standalone inliner invocation owns a fresh ledger unless its pipeline supplies one.
The ledger is conservative: later cleanup does not refund estimated growth.
An incomplete duplicated unit costs nothing unless the caller crosses a unit boundary.
Use wide arithmetic so large estimates and extreme profile counts cannot wrap.
Capture eligible call counts before splitting a caller's blocks so its later calls
retain their original profile lookup. SIZE takes the smaller of its static hard
cap and any supplied profile budget.

### Should

- Given equal call weights and identical callees, when the caller crosses more
  line/page boundaries, then it must not be preferred over a cheaper placement.
- Given repeated calls to the same body, when accepted copies exhaust the budget,
  then later copies remain calls even across callers.
- Given the same expensive placement but a hotter edge, when the profile budget
  covers its cost, then it can inline.
- Given a NOINLINE body or an explicit zero count, when the profile is consulted,
  then layout cannot make the call legal or profitable.

### Could / won't

Exact machine bytes, final linked addresses, real cache misses, profile collection
and feedback from the post-link placement search are not available at this IR
boundary. This pass is an estimate, not a simulator; O0375 and O0402 own the
remaining layout feedback. The direct-emitter fallback is not the IR inliner.
No new CLI options, dependencies or changes to cloning are required.

Reference: [GCC optimization options](https://gcc.gnu.org/onlinedocs/gcc-13.1.0/gcc/Optimize-Options.html)
documents profile-sensitive inlining and unit growth constraints. The geometry
and cost formula above are local policy, not copied implementation code.
