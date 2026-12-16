# O0393 — Jump tables near their dispatch

| | |
|---|---|
| **Status** | ✅ Implemented (x86-16 inline dispatch tables) |
| **Stage** | Layout |
| **Source** | `Backend/MachineEmitter.cs` — `EmitIndexedJump`; `CodeGen/CodeGenerator.Backend.cs`; `CodeGen/CodeGenerator.PostLink.cs` — `TryAppendFragments`; `Emit/PostLinkLayout.cs` |
| **Gate** | `--optimize` (existing dispatch selection) |
| **Verified by** | `BackendSwitchDispatchTests`; `BackendDialectDifferentialTests`; optimizer battery `OnGotoIsJumpTable`; differential batteries `JMPTABLE.BAS` |
| **Related** | [O0029](O0029-select-jump-table.md), [O0394](O0394-literal-pool-placement.md), [O0374](O0374-hot-page-packing.md) |

## The idea

A jump table is **data read by hot code**: the dispatch loads from it on every
execution. Placing it far from the dispatch costs a second page or line for what
is logically part of the instruction sequence.

Keeping the table adjacent to the block that indexes it makes the whole dispatch
— range check, index, table, jump — one locality unit.

## What it needs

- Data placement to participate in the layout, not just code — which means the
  image writer must be able to interleave read-only data with code fragments
  rather than pooling all data at the end.
- Care in the emitted image: a table placed inside the code stream must not be
  *executed*, so it needs to sit after an unconditional transfer — which is
  exactly where the dispatch's own jump leaves it.

## Placement contract

- **Must:** an x86-16 indexed dispatch owns its complete inline payload (word
  addresses, optional byte indices or hash keys). The first payload byte
  follows the unconditional indirect jump; no executable fall-through enters
  the payload.
- **Must:** the post-link fragment includes the dispatch and its payload as one
  preserved body, regardless of the number of distinct successors. Reordering
  fragments must remap the table base and every address entry using existing
  near-code fixups; index bytes and hash keys remain unchanged.
- **Must:** optimized and faithful execution produce identical observable
  output, including holes and out-of-range values.
- **Should:** preserve the existing SPEED and SIZE dispatch selection and avoid
  introducing any new instruction or padding solely for placement.
- **Could:** measure page/cache locality separately.
- **Won't:** force tables for compare chains, introduce a general literal pool
  placer (O0394), or promise that a table spanning a cache-line boundary fits
  into one line.

## Observable behaviour

- Given a dense word table, a compressed table or a key-verified hash, when
  emitted, then its first data byte is immediately after the indexed jump.
- Given an indexed dispatch with only two distinct successors, when generating
  post-link metadata, then the dispatch remains an opaque preserved fragment
  rather than being interpreted as a direct conditional branch.
- Given a preserved fragment moved by post-link layout, when applying fixups,
  then its inline table remains adjacent and every entry still names its arm.

Reference: [LLVM MachineJumpTableInfo, EK_Inline](https://www.llvm.org/doxygen/classllvm_1_1MachineJumpTableInfo.html)
describes the general point-of-use placement strategy. The existing PB emitter
already implements inline tables; no external implementation code is reused.

## Implementation

The existing machine emitter already emits the address words, compressed indices
and hash keys inline. The layout layer now recognizes the indexed terminator
itself, rather than inferring the kind of branch from its successor count.
Source procedure ranges in linked images are recorded at emission, before any
private helpers, so anonymous labels inside a final table cannot truncate that
range. The existing PBU near-code relocation machinery moves the base references
and the address entries together with the dispatch fragment.

The tests assert actual encoded table addresses and payload placement, exercise
post-link reordering of a two-target compressed dispatch and compare raw output
between optimization modes in every advertised dialect. The historical compiler
oracle matrix remains the independent conformance gate: `JMPTABLE.BAS` in the
root and each existing dialect battery writes its dispatch output to RESULT.TXT
for comparison against the genuine compiler or interpreter. Dialects without an
available oracle remain covered by the in-process parity tests.
