# O0380 — Selective function alignment

| | |
|---|---|
| **Status** | ✅ Implemented (refines [O0232](O0232-procedure-entry-alignment.md)) |
| **Source** | `Ir/Passes/SelectiveFunctionAlignment.cs`; `CodeGen/CodeGenerator.FunctionAlignment.cs`; `CodeGen/TargetCost.cs` |
| **Verified by** | `SelectiveFunctionAlignmentTests`; `BackendDialectDifferentialTests` |
| **Stage** | Emitter / layout |
| **Related** | [O0232](O0232-procedure-entry-alignment.md), [O0374](O0374-hot-page-packing.md), [O0174](O0174-target-cost-models.md) |

## The idea

Aligning every procedure entry to 16 bytes costs, on average, eight bytes per
procedure. For a program with 200 procedures that is 1.6 KB of padding — which
on a 640 KiB machine, and inside a 64 KiB code segment, is not nothing.

Aligning by **profile weight** keeps the fetch benefit for the procedures that
are called often and returns the bytes for the rest.

## What it needs

- Call counts ([O0268](O0268-profile-collection.md)) — or, statically, the
  observation that a procedure called from inside a loop is worth aligning and
  one called once is not.
- The target's actual alignment benefit
  ([O0174](O0174-target-cost-models.md)): on an 8086 it is **zero**, so the
  blanket rule should already be off there, and the padding is pure loss.

## Requirements (MoSCoW)

- **Must:** replace blanket O0232 padding for source procedures, generated
  definitions and semantic-merge helpers with a shared 16-byte entry policy.
- **Must:** only consider alignment when optimization is enabled, the target
  cost model supports it (486 or later), and the objective is not SIZE.
- **Must:** identify hot direct callees from the final IR: a reachable natural
  loop call or at least two reachable direct call sites is static evidence.
  If a stable entry observation exists in the module profile, its count
  takes precedence (two or more executions qualifies). Unknown or indirect
  calls alone do not justify padding.
- **Must:** leave labels after any pad, preserve ABI and execution, and never
  change procedure order or add padding on earlier CPUs or unoptimized builds.
- **Should:** keep the classification independent of the emitter and reuse
  existing dominator/loop analysis.
- **Could:** refine the threshold with measured fetch costs in a later pass.
- **Won't:** introduce profiling instrumentation, a new profile file format,
  or change loop-top alignment.

## Observable behavior

- Given a 486+ optimized program with a single straight-line call to a
  procedure, when emitted, then no entry alignment is requested for it.
- Given a reachable loop call (or repeated direct call sites), when emitted
  on a supported target, then its callee requests 16-byte entry alignment.
- Given a SIZE objective, an earlier target or optimization disabled, when
  emitted, then no procedure entry requests alignment.
- Given either optimizer mode, execution must produce identical output.

The policy is an original implementation of the documented behavior; GCC's
[alignment options](https://gcc.gnu.org/onlinedocs/gcc/Optimize-Options.html)
likewise distinguish cold functions from performance alignment. No GCC source
is incorporated (GPL-licensed implementation).
