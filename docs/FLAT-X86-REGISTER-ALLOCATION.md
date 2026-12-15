# Flat x86 register allocation (#607)

## Requirements (MoSCoW)

- Must: x86-32 and x64 allocate native-width integer SSA temporaries in physical registers, using a deterministic linear scan of inclusive live intervals. Overlapping values, including operands at a definition, must not alias.
- Must: retain the existing shared frame slots for spills and unsupported values. Calls, non-local transfers, phis and block boundaries must never depend on unpreserved registers. Functions with error handlers retain their existing storage.
- Must: preserve the existing ABI, integer widths and output, including when pressure exceeds the register pool.
- Should: avoid frame reads and writes for register-resident values, including loads, simple arithmetic and stores/returns.
- Could: extend the eligible lowering regions and pool in a later change.
- Won't: introduce a second calling convention, new dependencies, or change the DOS allocator.

## Allocation contract

Use the existing SSA live intervals from ValueLiveRanges. Within a basic block, a straight-line region of loads, stores, returns and native-width ADD/SUB/AND/OR/XOR is safe for BX/SI/DI: the existing lowering uses AX/CX/DX for scratch. A byte value may only use BX (the encoder has no SIL/DIL); words and dwords use all three, and qwords do so on x64 only. An interval is eligible only when its definition is a supported load or arithmetic operation and every use is inside the same region, with no phi or implicit cross-block use. All other instructions cut the region. Alloca addresses, floats, pointers and wide i386 values retain frame storage. No register location survives a call or branch. Spill the incoming interval when no legal register is free; expire intervals only after their last use. The frame allocator handles every unassigned value as before.

## Observable behaviour

- Given two overlapping native integer temporaries, when compiled, then their registers differ and neither needs an SSA frame cell.
- Given disjoint lifetimes, when allocated, then a register can be reused.
- Given more simultaneous values than legal registers, then remaining values have frame slots and produce the same result.
- Given a call, CFG edge or error handler, then values which cannot safely stay in registers remain in memory.
- Given native integer arithmetic, then the emitted code uses register-register arithmetic instead of storing and reloading every result; both executable targets preserve output.

## References

Poletto and Sarkar, [Linear Scan Register Allocation](https://doi.org/10.1145/330249.330250), 1999, and Intel's [architecture manuals](https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html) describe the algorithm and physical register aliases. Use the existing repository live-range analysis and independently implement the target constraints; no external implementation code is copied.
