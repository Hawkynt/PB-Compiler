# O0396 — Import thunk placement

| | |
|---|---|
| **Status** | ✅ Implemented for the current direct-import, single-segment linker; exact call instrumentation and multi-segment placement remain separate |
| **Stage** | Linker layout |
| **Source** | `Emit/ImportCallLayout.cs`, `Emit/Linker.cs` |
| **Verified by** | `ImportCallLayoutTests`, `UnitLinkTests` (profiled DOSBox golden output, PB35/PB36 and both optimizer modes) |
| **Related** | [O0361](O0361-weighted-call-graph-clustering.md), [docs/LINKER.md](../LINKER.md), [O0397](O0397-indirect-target-clustering.md) |

## Specification

Calls into linked PBU/PBL units, foreign OMF objects and CRT routines are
currently resolved directly by the single-segment DOS linker. There is no
separate import-stub table to move. Place the existing resolved entry points
near their callers by moving complete provider code regions; do not introduce
an extra JMP merely to create a thunk.

### Requirements (MoSCoW)

- **Must:** after extraction, symbol/signature validation and O0276 rewriting,
  and before final relocation, use cross-unit code-site `ImportCall` fixups
  as weighted edges to their resolved entry offsets. A matching stable
  `PostLinkProfile.BlockCounts` counter supplies the site weight (including
  zero); otherwise use one static reference. Sampled block counts are a
  proxy, not exact per-symbol instrumentation.
- **Must:** run only when a post-link profile is explicitly supplied; preserve
  the default unprofiled byte layout. Keep MAIN at offset zero. Treat every
  other participating unit's code as an indivisible, word-aligned fragment.
  Keep data order, BSS size, library selection and symbol resolution unchanged.
- **Must:** accept only strictly lower weighted sums of absolute distances
  from the end of each relative operand to the resolved entry, accounting
  for padding. Use one deterministic insertion pass of adjacent swaps, retaining ties. Ignore
  address-only imports, same-unit edges and data-site fixups in the objective.
  Apply all fixups using the final bases, including address-taken imports,
  internal offsets and segment relocation sites.
- **Should:** preserve code length and avoid extra instructions, copies of
  linked routines or dependencies.
- **Could:** use exact instrumented per-call-site counts when the producer
  and linker profile format support them.
- **Won't:** split opaque OMF objects, invent thunks for direct near calls,
  or change the current single-segment memory model.

### Observable behavior

- Given a hot import separated by cold units, when a profile is supplied,
  then its provider moves closer without changing the direct call target.
- Given competing profiled calls, when reordered, then the weighted distance
  strictly decreases; given equal costs or no profile, the original order
  remains unchanged.
- Given a moved foreign or BASIC provider with absolute/code/data/segment
  fixups, when linked, then those fixups still refer to the same logical
  locations and the data layout is unchanged.
- Given unresolved imports or signature mismatches, when linked, then
  the existing diagnostics remain in force.

### Reference and scope

LLVM's [profile-guided section layout RFC](https://lists.llvm.org/pipermail/llvm-dev/2017-July/116018.html)
describes weighted call-graph placement; Microsoft's
[import call documentation](https://learn.microsoft.com/en-us/cpp/build/importing-function-calls-using-declspec-dllimport)
explains why unnecessary thunks should be avoided. The implementation uses
an independent adjacent-swap policy over existing PBU relocations; no
external implementation code or dependencies are incorporated. The expected
gain is modest in the current 64 KiB image; multi-segment placement remains
outside this scope.
