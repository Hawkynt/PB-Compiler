# O0282 — Internal calling-convention specialization

| | |
|---|---|
| **Status** | 🟡 Partial — per-procedure selection includes words, BYREF near pointers, LONG and typed IEEE real register arguments, transfer-cost selection and comparison flags; small hidden-buffer aggregate results and explicit far pointer arguments; other wider shapes remain planned, and escaping or opaque result buffers and incomplete O0279 target sets keep the ordinary ABI |
| **Stage** | Whole-module IR + x86 back end (emission) |
| **Source** | `Ir/Passes/PrivateCallingConvention.cs`; `Backend/X86CallAbi.cs`; `Backend/MachineEmitter.cs`; `Ir/Passes/ReturnedConditionConvention.cs`; `Backend/InstructionSelector.cs`; `Ir/Passes/ReturnStructureReduction.cs`; `Ir/Passes/PrivateFarArguments.cs` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/PrivateCallingConventionTests.cs`, `CallingConventionTests.cs`, `PowerBasic.Compiler.Tests/Backend/X86DefinitionAbiTests.cs`, `PowerBasic.Compiler.Tests/Ir/PrivateResultConventionTests.cs`, `PowerBasic.Compiler.Tests/Ir/PrivateAggregateAbiTests.cs` |
| **Gate** | Optimizer + `$OPTIMIZE SPEED`; self-contained program only |
| **Related** | [O0021](O0021-register-parameters.md), [O0069](O0069-dead-parameter-elimination.md), [O0169](O0169-returned-condition-propagation.md), [O0070](O0070-leaf-frame-elision.md), [O0279](O0279-whole-program-devirtualization.md) |

## The idea

When the compiler owns every call site, the calling convention is an
implementation detail it may choose **per procedure**:

- leading word-sized `BYVAL` scalars in registers — the original
  [O0021](O0021-register-parameters.md) case;
- one-word BYREF near pointers in those same private register slots — implemented here;
- LONG arguments in Watcom's DX:AX/CX:BX register pairs — implemented;
- SINGLE in a register pair and DOUBLE in four registers; explicit far segment:offset arguments use legal pairs;
- unused arguments dropped ([O0069](O0069-dead-parameter-elimination.md));
- **multiple** return values in registers (a natural fit for `pb36` tuples);
- a Boolean result returned **in the flags**
  ([O0169](O0169-returned-condition-propagation.md));
- BYREF collapsing to direct access after inlining.

The current implementation reuses WATCALL machinery. AX, DX, BX and CX carry
one-word ABI values; a LONG or typed IEEE SINGLE takes DX:AX or CX:BX; a DOUBLE takes AX:BX:CX:DX (high to low). If a legal pair is unavailable,
that value and every later one use right-to-left stack overflow, which the caller
removes. O0282 is the private-ABI **policy**, not a second public convention.

## Implemented ownership policy

`PrivateCallingConvention` runs on the IR once the call graph is final (after
whole-program dead-code removal, under `$OPTIMIZE SPEED`) and decides independently
for each procedure:

- only in-module definitions with the BASIC convention are candidates; explicit
  source conventions are never replaced, and the module entry keeps its ABI;
- register argument candidates have only 16-bit integer, near pointer (BYREF), LONG or IEEE SINGLE/DOUBLE parameters; zero-argument procedures can still specialize their return;
- a procedure must have at least one direct call site, otherwise changing its
  ABI cannot remove call traffic;
- a procedure whose address is taken (a far entry for a delegate, or any use that
  is not the callee of a direct call) keeps the stack ABI, while an unrelated
  fully-owned procedure may still specialize;
- an indirect call with an incomplete O0279 target set remains a module-wide fence;
  a complete set fences only its possible targets. Address-taken procedures keep
  their existing ABI even if the set is complete;
- inline assembly anywhere is also a module-wide fence, since a text `CALL` is a
  caller the IR cannot see;
- units and separately linked programs retain the public stack ABI because
  outside callers are not visible (`IrModule.OwnsProcedureAbi`).

When the register candidate wins, the definition and every call site are respecified to
`IrCallConvention.WatcallFpc` together - Watcom's register convention as compiled with `-fpc`, whose
floats travel in registers; the source keyword `WATCALL` follows wcc's default `-fpi` and pushes them -
and the back end reads both from the IR. At the definition,
`MachineEmitter.EmitFunction` moves the register arguments straight into their
allocated registers when nothing needs them in the frame, and otherwise spills
them below BP and reads them back like stack parameters. No source-visible
declaration is rewritten.

## Requirements and acceptance

- Must preserve source-declared/public ABI, argument evaluation, rounding and observable results.
- Must use the same register placement at both ends; a DOUBLE requires all four
  registers and a failed placement sends that argument and its suffix to the stack.
- Must keep possible indirect targets and incomplete target sets safe; varargs,
  mismatching direct sites and non-owned signatures must not be specialized.
- Should reuse the existing dead-parameter pipeline before choosing the final ABI.
- Must compare BASIC and the available private register convention using an explicit transfer-cost proxy.
- Must use a flags result only for completely owned comparisons whose results are immediately branched on.
- Must transport proven written aggregate result words in up to four result registers, preserving untouched bytes.
- Must transmit an explicit far pointer as offset and segment, never reinterpret a near or implicit-heap pointer as an arbitrary segment:offset pair.
- Won't change the public foreign WATCALL declaration diagnostics or introduce
  external dependencies.

Given a typed IEEE argument, when its private register placement is selected,
then the caller rounds it at the same declared-width boundary as a stack call,
moves the little-endian words into the designated registers and the callee spills
them in reverse order into its ordinary parameter cell. Numeric and aggregate results
retain their existing ABI unless a separately proven flags or aggregate result is selected. Given an occupied register of the DOUBLE quartet, the DOUBLE
and following arguments remain on the stack. Given a complete indirect target
set, unrelated directly called procedures can specialize; given an unknown set,
no procedure can specialize.

## Transfer-cost policy

Estimate stack transfer as two weighted units per word (stack write and read).
Register transfer costs one unit for staging; add one per word when the
register prefix must spill (any multiword register value, an error handler or local allocation). Right-to-left caller cleanup adds one unit for a nonempty overflow
suffix. Common computation and call/return instructions cancel out. Choose
BASIC when its score is smaller; ties keep the existing private register
preference. Explicit far pointers have no legal BASIC native argument channel,
so the two-word private channel is required in that case. This is a deterministic static transfer-cost proxy, not measured
CPU cycles or a guarantee of globally optimal allocation.

## Returned-condition channel (O0169)

Given a closed, non-error-handling procedure whose ordinary exits each return
a single-use word comparison (possibly extended to a BASIC word) with the
same integer predicate, and every direct call is followed immediately by
its sole zero-test/conditional branch, then the native selector may return
the predicate in the x86 flags. No AX truth value is materialized; the caller
branches on the same predicate (reversed for equality to zero).
Operand order at return is fixed even when a compare would ordinarily mirror
its operands. RET explicitly reads flags in machine IR, and the frame epilogue
is MOV/POP/RET only. Caller-clean stack overflow cannot use this channel
because ADD SP overwrites flags; use the ordinary scalar result there.
Unknown/escaping callers, numeric result uses, nonadjacent branches,
incompatible predicates and hidden error control retain the scalar result.

The return channel is final native ABI metadata, not a change to the portable
SSA result type. It is not exposed to separately compiled callers.

## Explicit far arguments

Given an owned procedure and an opaque pointer formal for which every actual is
an explicit `IrFarPtr` (two word-sized segment/offset operands), and the formal
is only used for direct loads/stores through that address, then transfer offset
and segment in a legal Watcom pair (or adjacent stack words after overflow).
The callee uses the received segment rather than DS. Mixed near/far actuals,
pointer escapes and other uses retain their existing ABI. The implicit far heap
address space still represents an offset with a runtime-selected segment;
it is not interchangeable with an explicit far value.

## Aggregate result channel (O0281)

For internal BASIC UDT/tuple-returning functions, the binder already aliases the
function-result variable to its hidden trailing `$sret` BYREF parameter and rewrites
assignments/destructuring into calls supplying that buffer. MIR lowers these
procedures as void functions with the existing parameter; normal and explicit
returns emit `RET void`, not a scalar load of the UDT. The ordinary stack ABI
therefore remains available, and only the proven owned-buffer case below can
remove the hidden argument. External or explicitly non-BASIC UDT return ABIs
remain outside this lowering.

Given a fully-owned void procedure with a trailing `$sret` parameter, all
callers supplying the same-sized nonescaping local byte buffer, and a callee body that
only writes aligned word/LONG regions to that buffer, return the distinct written words (at most four, within eight bytes)
in AX, DX, BX, CX, in increasing byte-offset order. The hidden result pointer
does not cross the machine call. The callee writes its private frame cell
and stages the words at RET; the caller copies them to its original buffer
immediately after the call. Unwritten bytes remain untouched, including after
O0281 eliminates an unobserved store. Any read through the hidden callee
pointer, dynamic/escaping buffer, incompatible caller, hidden control flow
or unsupported field width retains the existing ABI. Every reachable normal return
must have written all transported words. Track the written-word mask along each
CFG path, merging repeated states; with four possible words there are at most
sixteen masks per block. A conditional write that could leave a caller byte
untouched on one returning path declines the entire register channel. Portable IR continues
to describe the original call and stores.

## Applies to the implemented slice

```basic
$OPTIMIZE SPEED

SUB Bump(value AS INTEGER)
  INCR value
END SUB

DIM n AS INTEGER
n = 41
Bump n
PRINT n
```

`value` is BYREF, so the ABI value is its one-word near pointer. For a fully-owned
`Bump`, that pointer can travel in AX instead of being pushed as a stack word;
the definition either keeps it in its allocated register or spills AX into a
frame slot before the body dereferences it. Reference semantics are unchanged.

LONG inputs now use register pairs. The hidden-buffer IR representation of small tuple results can use a separate register channel, for example:

```basic
FUNCTION DivMod(BYVAL a&, BYVAL b&) AS (LONG, LONG)
DIM q&, r&
q&, r& = DivMod(x&, y&)
```

— here the inputs can use Watcom pairs and the two LONG result fields fit the four-word return channel. The binder's destructuring buffer reaches this IR directly.

## Remaining proof and lowering boundaries

- Escaping, opaque and conditionally unwritten result buffers retain the ordinary ABI.
- O0069 already removes dead parameters and clones call shapes before O0282;
  the final selection uses the surviving signature and exact call shapes.
- Arbitrary indirect pointer flows for which O0279 cannot prove a complete target set remain fenced.

## References and licensing

The implementation is clean-room; no external implementation code is copied or
translated. [Open Watcom's 16-bit calling-convention documentation](https://open-watcom.github.io/open-watcom-1.9/cguide.html#16-bit-passing-arguments-using-register-based-calling-conventions)
is the ABI reference for register order, legal LONG pairs, the stop-at-stack rule
and caller cleanup; the non-80x87 (fpc) typed float argument register layout is
used only for private transport of the already-rounded IEEE words, not to change
the x87 result convention or expose a new foreign ABI. [LLVM's calling-convention model](https://llvm.org/docs/LangRef.html#calling-conventions) supplies the invariant that a
private convention is valid only when caller and callee agree. PB-Compiler uses
its own implementation of those behavioral rules.
