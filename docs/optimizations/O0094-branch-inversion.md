# O0094 — Conditional branch inversion

| | |
|---|---|
| **Status** | ✅ Implemented |
| **Stage** | Emitter / assembler |
| **Source** | `Backend/MachineBranchCleanup.cs` (post-allocation arm placement) |
| **Verified by** | `ConditionalBranchInversionTests`; `ConditionalBranchInversionExecutionTests`; `tests/diff/O0094.BAS` |
| **Gate** | Optimized x86-16 machine functions |
| **Related** | [O0041](O0041-branch-layout.md), [O0093](O0093-jump-threading.md), [O0104](O0104-block-placement.md) |

## Specification

**Must:** Preserve the two condition outcomes, all arm instructions and their order
within each arm, every CFG successor and all other incoming edges. Do not evaluate
the BASIC condition again. Reuse the x86 condition-code complement already used
by O0041. Do not change the faithful (optimizer-off) path.

Given four consecutive machine blocks (condition, first arm, second arm, join)
with distinct arm labels, where the condition branches to the second arm and
falls through to the first, and the first arm ends with a direct jump to the join,
the optimizer may exchange the arms and invert the condition:

```asm
    jcc     second
first:
    ...                      ; continuing arm
    jmp     join
second:
    ...                      ; terminating arm
    ret
join:
    ...
```

becomes:

```asm
    j!cc    first
second:
    ...
    ret
first:
    ...
join:
    ...
```

The continuing arm now falls into the join, so its closing jump disappears.
Both outcomes still reach exactly the same arm. For an ordinary diamond in
which **both** arms reach the join, the new first arm must instead jump over
the new second arm. Inversion moves the closing jump; it does not eliminate
it in this case. The shorter first arm can shorten the conditional branch span.

**Should:** Prefer the more frequently executed arm as fall-through when both
arms have unequal measured execution counts. Otherwise use the count of selected
machine instructions in each arm (excluding the jump to the join) as a cheap
size estimate; it is not an encoded-byte measurement. For a converging
diamond require a strictly smaller new first arm absent a profile preference.
For a terminating second arm, allow an equal estimate too, because a jump is
removed. A measured preference for the existing first arm takes precedence.
Without a measured preference, a terminating second arm is placed this way only
when the objective is not SPEED; under SPEED, [O0369](O0369-cold-return-path-outlining.md)
owns an unprofiled early return and moves it to the function's end instead.
Equal-size ordinary diamonds and ties without a strict benefit keep their
layout. Repeated application must not oscillate.

**Could:** Use encoded byte sizes and inferred edge probabilities when O0104
provides them.

**Won't:** General CFG scheduling, moving multi-block arms, guessing indirect
targets, or changing the unoptimized stream. Reject address-taken arms, opaque
inline assembly, shared arm entries, and any shape whose successors or terminal
transfers do not prove the transformation. The assembler still relaxes actual
branch distances after layout; do not assume the size estimate guarantees a
short encoding.

## Acceptance behavior

- Given a shorter second arm that returns, when optimized, then the condition is
  complemented, the arms exchange places and the continuing arm loses its jump.
- Given a shorter second arm that reaches the join, then the new first arm
  jumps to the join and the new second arm falls into it.
- Given measured unequal arm counts, then the more frequently executed arm
  takes precedence over the size estimate.
- Given an unprofiled shorter returning arm under a SPEED objective, then O0094
  leaves it to O0369, which moves the return after the join.
- Given shared or address-taken arm labels, opaque assembly, an unsupported
  control-flow shape or no improvement, then no inversion is made.
- Given a BASIC program exercising both outcomes, optimized and faithful
  execution must have byte-identical observable output in each dialect supported by the compiler's execution harness. The vintage
  PB35/PB36 differential battery also exercises the diamond via `tests/diff/O0094.BAS`.

## References

The Intel 80386 Programmer's Reference Manual, [Jcc — Jump if Condition Is Met](https://pdos.csail.mit.edu/6.828/2017/readings/i386/Jcc.htm),
defines the complementary x86 condition encodings. LLVM's
[MachineBlockPlacement](https://llvm.org/doxygen/MachineBlockPlacement_8cpp.html)
is a reference for the distinction between estimated block size and execution
frequency. This implementation uses the repository's existing machine
abstractions and condition complement, not external implementation code.
