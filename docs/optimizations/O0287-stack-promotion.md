# O0287 — Stack promotion

| | |
|---|---|
| **Status** | 🟡 Partial — exact-size PRINT trees up to 64 bytes and signed INTEGER/LONG STR$ frame promotion; full dialect verification pending |
| **Stage** | Mid-end |
| **IR** | `Ir/Passes/StringStackPromotion.cs`, run by `IrMiddleEndPipeline` after the string canonicalizers and before O0339 |
| **Tests** | `O0287StackPromotionTests`, `BackendStringLifetimeTests`, `BackendDialectDifferentialTests`, `STRSTACK.BAS` in the differential batteries |
| **Related** | [O0260](O0260-escape-analysis.md), [O0286](O0286-allocation-elimination.md), [O0182](O0182-small-array-scalar-replacement.md) |

## The idea

A non-escaping dynamic allocation of **bounded size** can live in the frame
instead of the heap: no `StrMem`/`StrFree`, no descriptor-table slot, no
compaction pressure, and the epilogue reclaims it for free.

The first implemented slice keeps the representation proof deliberately narrow.
PowerBASIC's DOS dynamic string is a **handle into the runtime descriptor table**,
not a pointer to its bytes. An `alloca` therefore cannot simply replace a string
handle. `StringStackPromotion` only crosses that boundary when it controls the
complete value from construction through consumption.

## Implemented slice

The pass recognizes exact-size producer trees made only from:

- `CHR$` (one byte),
- pooled string literals,
- pairwise concatenation,
- O0352's literal-append form, and
- O0024's multi-concat form.

A tree is promotable only when every producer has exactly one user, every
producer is in the same basic block as the consumer, the complete value is no
larger than **64 bytes**, and the sole final use is `PRINT` or `PRINT #`.
Stores, returns, phis, BYREF uses, unknown calls, second readers, error-handler
functions and inline-assembly functions all fail closed.

The bytes are materialized into an `alloca i8, N`. The x86-16 raw-print ABI is
older than that representation: `rt_print_str` takes a DS-relative literal-style
address while an `alloca` is SS-relative. The pass therefore performs one final
raw `memcpy` from the stack object into a compiler-owned 64-byte DS staging
buffer immediately before `rt_print_str` / `rt_fprint_str`. No string descriptor,
heap block, allocation or free is created.

That staging copy is what makes the finished shape x86-16 specific rather than
target-neutral, so the pass is not part of `IrPassManager.Standard()`. It runs
from `IrMiddleEndPipeline` alongside the other steps that want the final,
target-shaped IR - after every string canonicalizer, and before
[O0339](O0339-memory-routine-by-size.md), which expands the two small
copies the same way it expands any other constant-size transfer. The hosted portable-runtime path retains the existing exact-size rewrite,
but does not enable the DOS-only numeric rewrite. The IR-to-BASIC writer
keeps the handle graph.

LLVM's `alloca` lifetime model is the reference for the frame object: storage is
part of the current function's stack frame and is reclaimed on return. The pass's
escape rule is intentionally stricter than LLVM's general pointer-capture model
until O0260 provides a shared repository-wide analysis.

## Example reached today

```basic
SUB EmitTag(BYVAL code&)
  PRINT CHR$(code&) + ":"
END SUB
```

The temporary two-byte dynamic string is built in the frame and printed as raw
bytes; the string heap is not involved.

## Bounded numeric values — requirements

The motivating shape is a signed numeric value whose decimal representation has a known maximum length:

```basic
SUB Format(BYVAL n&)
  LOCAL t$
  t$ = STR$(n&)              ' at most 12 bytes, never leaves this procedure
  PRINT t$
END SUB
```

**Must:** given signed INTEGER or LONG STR$ with a direct PRINT/PRINT # use,
or a private SSA value with only consuming PRINT duplicates and its terminal
free on every reachable normal exit or before re-executing the producer,
optimized DOS compilation shall allocate at most
12 bytes in the frame and materialize the value at the original producer.
The formatter returns the actual byte count (including the leading sign/space,
excluding the PRINT trailing space), not the maximum length. The signed
minimum, zero and positive maximum must retain their exact bytes. Printing
must follow the dynamic-string output path, including file column accounting
and capture behavior, but without a descriptor or heap free.

**Must:** given a store, returned handle, phi, unknown use, or a duplicate
used for anything except one PRINT, the handle graph remains intact.

**Must:** for a cross-block numeric lifetime, track whether the frame holds a
live value along each reachable control-flow edge. A producer may execute only
when dead; copies and their PRINTs require a live value; a consuming PRINT or
free ends that lifetime. Reject a normal exit with a live value, a second
release, an observation after release, and re-entry to a live producer.
Each copied handle and its consuming PRINT must still be in the same block.
This permits a local read in a loop and a release after the loop, and permits
mutually exclusive release sites, without moving the allocation across effects.
The optimizer-off and portable runtime paths must not acquire DOS-only calls.
The existing exact-size tree rules and 64-byte cap remain unchanged.

**Should:** reuse the DOS decimal printer rather than introduce a second
conversion algorithm. The segmented destination is explicitly SS-relative;
the raw consumer receives a pointer and a length, never a fake handle.

**Must:** given a single-use, same-block tree of bounded literal, CHR$, signed
STR$, concatenation or substring producers, promote the complete tree when
its conservative capacity is at most 64 bytes. Track actual lengths separately
from capacities. A concatenation copies exactly the produced bytes into a
separate frame slot; a substring of a bounded frame value is a pointer/length
view. LEFT$, RIGHT$ and MID$ clamp signed-word counts and 1-based starts,
including empty results. Decline counts or starts not proven representable
in the DOS word ABI, and leave unknown/escaping producers unchanged.

**Could:** extend the proof to arbitrary heap-source substrings, additional
numeric types and additional consuming operations.

**Won't:** invent a general representation for escaping dynamic strings or
implement O0260 in this pass. Unsupported graphs remain on the heap.

Reference: [LLVM alloca](https://llvm.org/docs/LangRef.html#alloca-instruction)
for frame lifetime; DOS formatting and ownership are defined by the existing
repository runtime. No external implementation code is imported.

## Numeric implementation and verification

The DOS numeric formatter captures the existing signed decimal printer, removes
its trailing PRINT space, and copies the actual bytes into a 12-byte frame
slot at the original STR$ evaluation. The length is an SSA result. The frame
printer uses the segmented address and the dynamic-string output path, without
allocating a descriptor or freeing a handle. Private copies may be removed
only when all their uses are PRINT and the owner is released along every
normal exiting path. A finite two-state CFG walk verifies the lifetime,
including backedges; the byte slot remains fixed in the entry frame.

The `STRSTACK.BAS` fixtures exercise signed integer boundaries and direct and
assigned strings against the configured historical dialect oracles. The harness
explicitly runs the original source with optimization both disabled and enabled.
The full oracle matrix remains to be verified. Arbitrary heap-source slices
and other handle-visible uses remain outside the bounded-tree proof.

## Correctness constraints

- A promoted object must have a conservative size bound within the 64-byte frame
  budget.
- No promoted byte pointer may be passed where a dynamic-string **handle** is
  expected.
- An escaping value or one with an unsupported observation must stay a handle.
- `ON ERROR` / `RESUME` functions are excluded; their hidden control flow and
  handle cleanup cannot observe a frame-backed pseudo-string.
- The DS staging buffer is only used in the straight-line copy-then-print
  sequence; nothing can observe it between those operations.
