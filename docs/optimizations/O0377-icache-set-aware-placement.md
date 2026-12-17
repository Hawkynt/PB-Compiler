# O0377 — Instruction-cache-set-aware placement

| | |
|---|---|
| **Status** | ✅ Implemented for sampled hot entry conflicts in profiled x86-16 links |
| **Stage** | Layout |
| **Source** | `CodeGen/TargetCost.cs`, `CodeGen/CodeGenerator.Units.cs`, `Emit/InstructionCachePlacement.cs`, `Emit/PostLinkLayout.cs`, `Emit/Linker.cs` |
| **Tests** | `InstructionCachePlacementTests` |
| **Related** | [O0326](O0326-cache-conflict-padding.md), [O0374](O0374-hot-page-packing.md), [O0174](O0174-target-cost-models.md) |

## Specification

The cache set repeats every cache-size / associativity bytes. Two distinct
cache lines mapping to one set do not necessarily evict one another: the
set must run out of ways first. Use representative target geometry (not
host CPU detection): 486 DX unified 8 KiB / 4 ways / 16-byte lines,
original Pentium instruction 8 KiB / 2 ways / 32-byte lines, Pentium Pro
instruction 8 KiB / 4 ways / 32-byte lines. Earlier tiers have no model.

The compiler wires this into the existing profiled linked EXE path; standalone
EXE/COM emission and non-x86-16 backends do not use that linker. A caller of
`Linker` supplies `UsePostLinkProfile` and `UseInstructionCachePlacement`.

### Requirements (MoSCoW)

- **Must:** after O0276 clustering, visit fragment-aware procedure entries
  in final unit and offset order. Consider an entry hot only when its block
  zero has a nonzero sample count. Use the existing stable profile.
- **Must:** count distinct hot entry cache lines per set for every possible
  line phase of the paragraph-aligned DOS load address (0 for a 16-byte
  line, 0 and 16 for a 32-byte line). When the new entry would exceed the
  ways in every phase, try a single line of NOP padding immediately before
  that entry, provided the destination fits in every phase. Keep function
  and block order unchanged.
- **Must:** run only for explicit SPEED optimization with a supplied profile
  and supported target. Keep the image entry at zero, preserve opaque bytes,
  use the existing relocation/fragment mapping, and decline padding if the
  64 KiB image budget or retained short-branch reach would be exceeded.
- **Should:** keep placement deterministic and count previous hot entries at
  their final addresses, including across units; preserve the unpadded image
  when padding is declined.
- **Could:** use full hot block footprints, interprocedural transition counts,
  and more detailed target geometry in a later optimization.
- **Won't:** infer heat without a profile, split a procedure, reorder opaque
  code, guarantee measured cache misses, or introduce a new PBU format.

### Observable behaviour

- Given three sampled procedures exactly 4096 bytes apart on original Pentium,
  when linking for SPEED, then the third entry moves by 32 bytes and its
  relative calls, exports, absolute code fixups and fragment offsets follow it.
- Given only two such entries, a cold third entry, no cache model, no profile,
  or a non-SPEED target, when linking, then no cache padding is emitted.
- Given hot entries with different byte positions within a line, count their
  distinct cache lines rather than their byte addresses. Decline a move if
  the new set would also overflow or if only one load phase conflicts.
- Given insufficient space or a retained short transfer that cannot reach
  across the padding, when linking, then keep the original layout.

The model is deliberately conservative: two entries on the same cache line
consume just one way, and a conflict must exist for all possible load phases.
A nonzero sample is evidence of execution, not proof of temporal overlap.
The 486's unified cache can also contend with data. Address-observing code
is subject to the same existing O0276 relocatable-code contract.

## References

Hardware facts from Intel's *Embedded Intel486 Processor Hardware Reference
Manual* (cache organization), *Pentium Processor Family Developer's Manual*
(cache organization), *Pentium Pro Family Developer's Manual*, volume 2
(L1 caches), and *Intel 64 and IA-32 Architectures Optimization Reference
Manual* (set-conflict stride). Independent implementation from these
documented facts; no third-party implementation code or dependencies.

- https://www.manualslib.com/manual/814493/Intel-Embedded-Intel486.html?page=268
- https://www.eserviceinfo.com/preview_html.php?fileid=88595&previewid=216371
- https://stuff.mit.edu/afs/sipb/contrib/doc/specs/ic/cpu/x86/pentium-pro/vol2.pdf
- https://www.intel.com/content/www/us/en/developer/articles/technical/intel-sdm.html
