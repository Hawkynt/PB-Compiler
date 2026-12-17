# O0332 — Lookup-table generation

| | |
|---|---|
| **Status** | 🟡 Partial — typed integer and exact FP LUTs, shared pure-call interpreter and target profitability implemented; general rounded FP evaluation remains |
| **Stage** | Mid-end |
| **Source** | `Ir/Passes/LookupTableGeneration.cs`, `Ir/Passes/IrCompileTimeEvaluator.cs`, `Ir/Passes/IrCompileTimeEvaluator.Float.cs`, `Ir/Passes/IrCompileTimeEvaluator.Mbf.cs`, `Ir/IrGlobalValue.cs`, `Ir/Passes/IIrCallCostModel.cs`, `CodeGen/TargetCost.cs` |
| **Gate** | `--optimize` + `$OPTIMIZE SPEED` |
| **Verified by** | `DataRepresentationOptimizationTests`, `LookupTableGenerationTests`, `PureCallEvaluationTests`, `BackendArrayElementTests`, `BackendDialectDifferentialTests` |
| **Related** | [O0025](O0025-pure-function-folding.md), [O0132](O0132-compile-time-loop-evaluation.md), [O0333](O0333-lookup-table-elimination.md) |

## The idea

A **pure** function over a **small domain** can be evaluated at compile time for
every input and emitted as a table. The call becomes an indexed load.

## Implemented integer path

`LookupTableGeneration` handles one integer parameter up to 16 bits and one
8-, 16-, 32- or 64-bit integer result. It uses `IrRangeAnalysis` at every dynamic call site and
forms one contiguous union domain; the table is emitted only when that proven
domain contains at most 256 values. An unconstrained 8-bit parameter retains the
complete 256-pattern fallback used by the original implementation.

The compile-time evaluator is control-flow aware. It interprets integer
arithmetic, division/remainder, bitwise operations, shifts, comparisons, integer
casts, selects, branches, switches and phis across multiple basic blocks. Phi
updates are simultaneous on an incoming edge, so bounded loops can be evaluated
as well as diamonds. Evaluation has a hard step budget and fails closed on an
unsupported instruction, invalid shift, division fault, non-termination beyond
the budget, or any side-effecting operation.

A table is generated only when at least **two dynamic calls** are replaced.
Constant calls do not count toward profitability and are left for ordinary
constant/pure-function folding. This fixes the old case where one dynamic call
plus one literal call could spend 256 bytes to remove only one runtime call.

For narrowed domains the generated index is normalized by subtracting the
proven lower bound. Signed and unsigned call-site ranges are only used when their
interpretation agrees with the formal parameter; otherwise an 8-bit parameter
falls back to a complete raw-pattern table and a wider parameter is declined.
This avoids treating one two's-complement bit-pattern set as the wrong
mathematical interval.

Generated tables keep the historical `.lut.<function>` name for a full byte
domain. Range-specialized tables include the parameter shape, raw starting
pattern and count in the symbol name. Existing same-named globals are reused
only when their storage, element count and initializer bit patterns match exactly.

## Example

```basic
FUNCTION Scramble&&(BYVAL x??)
  ' representative small-domain pure integer transform
END FUNCTION
```

Repeated runtime calls over a byte-valued input can become indexed loads from a
compiler-generated `.lut.*` object. The same applies to a WORD/INTEGER parameter
when caller-side range analysis proves, for example, that every dynamic call is
confined to `10..25`; only sixteen table entries are then materialized.

## Safety and semantics

Integer evaluation follows the IR's fixed-width two's-complement semantics:
`+`, `-` and `*` wrap at each result width, signed and unsigned comparisons read
the same bit pattern according to their predicate, and `trunc`/`zext`/`sext`
preserve the repository's existing conversion rules. Division by zero,
`INT_MIN / -1`, `INT_MIN MOD -1` and out-of-range shifts abandon generation so a
runtime fault is never compiled away.

The implementation is clean-room C# over PB-Compiler's own IR. LLVM's Language
Reference was consulted only to cross-check the fixed-width integer, shift and
conversion semantics; no LLVM implementation code was copied or translated.
LLVM is Apache-2.0 WITH LLVM-exception and PB-Compiler remains LGPL-3.0-or-later.

## Pure callee composition

**Must:** given a candidate with direct integer-only calls to other defined pure functions,
when the entire reachable call graph is supported and each input terminates within a shared
4096-instruction budget and a 64-frame depth limit, then evaluate the calls with independent
argument/SSA frames and replace the candidate's repeated dynamic calls with the same typed LUT.
Given an external, indirect, NOINLINE, error-handling, inline-assembly or unsupported callee,
or a fault or exhausted budget at any depth, leave the original calls and emit no table.
A source-empty loop header is not a compile-time evaluation candidate.

**Should:** reuse the same purity and integer semantics for every frame, including recursive
calls, simultaneous phis and switch edges. **Could:** extend the common interpreter with additional proven operations. **Won't:** approximate floating-point results or
serialize wide results using host byte order.

## Target profitability

**Must:** given a legal finite domain, when the target's call cost policy rejects the
body/call-site/table-byte tradeoff, then keep the original calls and emit no table.
The targetless policy preserves the historical six-operation and two-dynamic-call
minimums. The domain cap is a compiler resource bound, not a profitability estimate.
The native policy uses SPEED only, prices the estimated work saved against static
storage, and penalizes table bytes more heavily on prefetch-bound processors. These
are deliberately heuristic cost units, not measured cycle counts or runtime profiles.

## Typed integer tables

**Must:** given an eligible function returning a signed or unsigned 16-, 32- or 64-bit
integer, when all domain inputs can be evaluated, then preserve every result bit in
a typed integer constant array (one 64-bit pattern per element), index by elements,
and price the actual stored bytes. Keep the existing byte-table representation for
8-bit results. Reject name collisions with a different initializer or storage shape.

Typed integer initializers are mutually exclusive with byte and floating initializers,
have a positive matching element count, and are not zero-initialized storage.
IR unit format version 5 serializes them as fixed-width 64-bit patterns; versions 2
to 4 remain readable. Linking clones the initializer. LLVM and C emit typed arrays;
little-endian machine backends serialize each element at its actual storage width.
The BASIC verification writer must explicitly decline an initializer it cannot render,
rather than silently emitting zero-filled storage.

**BDD:** given each supported width and high-bit patterns, when generating, linking,
round-tripping and emitting a table, then element count, bit patterns, typed load
and index stride are preserved. Given malformed typed data, reject it at verification.

The DOS selector and image bridge recognize and materialize integer LUT data cells.

Reference: [LLVM Language Reference — array constants and GEP](https://llvm.org/docs/LangRef.html).
Only the public IR specification is used; no implementation code is imported.

## Shared compile-time interpreter

**Must:** given a constant-argument call (O0025) or one of the enumerated domain
members (O0332), when the same supported integer program executes, then use one
interpreter with identical fixed-width arithmetic, branch, switch, phi, cast and
callee semantics. O0025 keeps its existing 200000-step/256-frame budget; O0332
keeps its smaller per-domain-member budget. Both fail closed for a division fault
at the operand width, including narrow signed minimum divided by minus one.
O0025 produces the canonical signed spelling of the integer bit pattern.

## Exact floating-point tables

**Must:** given a pure user function with a finite integer domain (including a floating
argument computed by a proven finite integer-backed expression at every dynamic call),
when every reachable operation has an exact result at its declared precision and
the returned binary32/binary64 values fit typed storage, then emit the typed lookup
table and replace the calls. Intermediate binary80 values retain their full sign/exponent and significand; no
approximation is introduced by the interpreter's value representation.
The existing Extended80 arithmetic is used with both directed rounding modes to
prove arithmetic exactness. Reject rounded intermediate results, subnormals, negative
zero, ambiguous arithmetic zero, NaN/infinity, division by zero, unsupported operations,
MBF encodings, unknown floating domains, or unrepresentable result storage. Float
conversions must be exact and in range. No host transcendental library is used.

**BDD:** given exact arithmetic and a proven byte domain, all entries agree with the
mathematical oracle. Given an inexact division or unsupported domain, preserve the
calls. Given floating tables disabled for the target, preserve the calls.

O0343's explicitly approximate SPEED transcendental specialization remains independent.
General rounded x87/MBF semantics and arbitrary floating domains are not assumed by
this pass.

## Rounded IEEE arithmetic on LLVM

**Must:** given an LLVM target using its default floating-point environment and
the explicit rounded-IEEE policy, when an arithmetic operation's two directed
binary80 bounds round to the same finite normal binary32 or binary64 pattern
under round-to-nearest-even, then use that pattern at the operation's declared
width. This is a proof of correct rounding, including nonterminating binary
fractions, without assuming that rounding binary80 to a narrower format twice
is equivalent to rounding directly. If the bounds disagree, preserve the calls.
Other targets retain the exact-operation policy. Exceptional values keep their existing conservative restrictions.
Binary80 arithmetic on LLVM rounds directly using Extended80. Other targets require
identical directed bounds.

**BDD:** given a byte domain and a division by three followed by successive
additions, compare every generated element bit-for-bit with independent
declared-width IEEE arithmetic. Given the exact-only policy, reject the same
function. Given division by zero, reject it under either policy.

Reference: [LLVM Language Reference — floating-point environment](https://llvm.org/docs/LangRef.html#floating-point-environment).
No external implementation code is reused.

## Rounded IEEE conversions

**Must:** given the explicit LLVM rounding policy, integer-to-float conversions
and narrowing floating casts round once at the destination width, using the
exact binary80 representation of the input. Float-to-integer conversions
truncate toward zero for FPToSI/FPToUI and round to nearest, ties to even for
FPToSIRound/FPToUIRound. Reject the entire candidate if the rounded integer
does not fit the destination signedness and width. Without this target policy,
only exactly representable conversions qualify.

**BDD:** given a byte domain and positive/negative half-integers, compare
each integer result with an independently computed nearest-even or truncating
oracle. Given an out-of-range conversion, emit no table.

## Full-width extended values

**Must:** given an eligible LLVM function with a binary80 intermediate or result,
when evaluation succeeds, preserve its full architectural sign/exponent word and
64-bit significand without conversion through binary64. Store binary80 table
results in a typed array of IrFloat80, serialize in IR unit version 6 (versions
2–5 remain readable), clone on linking, and emit LLVM x86_fp80 hexadecimal
constants. Reject noncanonical, nonfinite, subnormal and negative-zero values
in this optimization. Backends without an exact binary80 array contract must
decline such storage rather than silently zero-fill or narrow it.

**BDD:** given an extended value one significand bit above 1 and a byte-domain
function that preserves that bit, check every table element, serialization,
linking and LLVM emission against the raw architectural pattern. Verify that
unsupported result storage cannot generate a table without a supported target policy.

## Finite floating input expressions

**Must:** given floating call arguments formed by supported casts, arithmetic and
negation over one integer source per call site and floating constants, derive a
finite domain from that source. Enumerate the actual expression with the same
precision policy used for the function. Every call site must produce the same
floating bit pattern for each enumerated member before sharing a table; differing
expressions may share a table only if exhaustive evaluation proves equality.
Refuse unknown values, multiple independent integer sources, unsupported operations,
or evaluation-budget exhaustion. Limit expression traversal to 64 distinct nodes
per call site and 64 distinct expression roots per candidate. The original source
remains the lookup index, not an inverse floating computation.

**BDD:** given an affine expression and an equivalent expression at a second
call site, generate the same table as evaluating the function for every source
value. Given differing expressions or two independent sources, preserve calls.

## Native x87 arithmetic and storage

**Must:** given a native x86 target with no inline assembly or unknown/indirect
call that can change the floating environment, use the x87 default extended
nearest-even arithmetic and round each result to its declared storage width.
Unlike LLVM, the native path deliberately rounds through binary80 before a
narrower store. Keep native integer-to-float casts exact-only because selection
can fuse them into integer-memory arithmetic. Other floating conversions use
the same explicit truncation/nearest-even rules. Preserve all ten binary80
bytes in little-endian native table storage; IEEE binary32/64 arrays likewise
use explicit little-endian target bytes. Do not enable O0343's approximate
transcendental policy merely by enabling this pass.

**BDD:** given a native typed floating lookup table, the x86-16 selector must
address the symbol at the correct stride; its data bytes must match the raw
IEEE patterns. Given unknown floating environment, leave floating calls in
place. The targetless policy remains conservative.

## MBF precision boundaries

**Must:** given the native x87 policy and a pure function whose MBF precision
boundaries use compiler-owned, nonescaping scalar MBF32/64 or extended scratch
cells, interpret those storage accesses exactly. A cell may be addressed directly
or by a constant in-bounds byte offset; all accessed bytes must have been written.
Reject source variables, pointers that escape, dynamic indexing, or uninitialized
reads. Independent frames own independent scratch bytes.

Convert finite IEEE values to the MBF exponent range (-128 through +126) and
24- or 56-bit significands using nearest-even, with MBF32 underflow checked before
rounding and MBF64 underflow checked after rounding. Reject overflow instead of
removing a runtime Error 6. Decode exponent-zero as positive zero. Recognize only
the existing declared F80-to-F80 runtime helper rt_mbf32_narrow for ties-away
precision conversion; other unknown runtime calls still invalidate purity.
The local extended guard cell can express the existing interpreter SINGLE
arithmetic guard-bit masking as raw bytes. Do not generate raw MBF return arrays
or assume unsupported backends can consume MBF storage.

**BDD:** given MBF32/64 conversion and reload of a halfway value, compare
all 256 table entries against independent significand rounding. Given an
uninitialized cell, escape, overflow or disabled native policy, keep the calls.

Reference: Microsoft KB Q69333 (24/56-bit precision); PB-Compiler's own
DosRuntime.Math and DosRuntime.MbfSingle define the actual target conversion
contract. No external implementation code is imported.

## Observable dialect behavior

**Must:** given a portable integer `DEF FN` with repeated calls over a bounded
runtime domain, when compiled in either optimizer mode for every advertised
BASIC dialect, then the executed stdout streams must agree byte for byte and
match independently calculated character values. The test covers the compiler's
own executable path; the IR fixtures separately assert actual table generation.
A passing self-differential test is not a substitute for the genuine dialect oracle.
The `O0332.BAS` batteries use the same portable function with observable text
written to RESULT.TXT. Their sidecars (`O0332.diff`, `modes: off speed`) make
`run-diff-tests.sh` test both `--no-optimize` and `--optimize -OZF` against the
genuine compiler or interpreter's output, separately from the round-trip lane.

## Still planned

- Floating operations outside the modeled IEEE/native arithmetic and MBF scratch boundaries,
  raw MBF result arrays and finite domains beyond bounded single-source expressions.
- Enable exact floating tables on additional targets after their routing and
  runtime precision contracts are verified.
- Verify output against genuine dialect oracles in both optimizer modes.
- Support additional operations only with equivalent runtime behavior.
