# O0268 — Profile collection and representation

| | |
|---|---|
| **Status** | ✅ Implemented — stable IR identities, versioned persistence, native instrumentation and DOS timer sampling |
| **Stage** | Compiler + runtime infrastructure |
| **IR** | ✅ `Ir/Profiling/IrProfile.cs`; blocks receive monotonic function-local `ProfileId`s when attached to an `IrFunction`, and `IrModule.Profile` is the shared consumer hook |
| **Verified by** | `IrProfileTests` — identity stability, object-based block/edge/call lookup, deterministic round-trip persistence, saturating merge, malformed-version rejection; `ProfileInputTests` — CLI loading, diagnostics, module attachment and empty-profile parity; `NativeProfileTests` — Linux executable training, profile loading and output parity; `Mos6502ProgramTests` and `DosArtifactPipelineE2ETests` — native disk snapshots and DOS timer samples |
| **Runtime/CLI** | `Ir/Profiling/IrNativeProfile.cs`, `IrDosInstrumentation.cs`, `CodeGen/CodeGenerator.Profile.cs`, `Backend/X86Native/X86NativeCompiler.Profile.cs`, `Backend/Mos6502/Mos6502Compiler.Profile.cs`, `pbc/Driver.cs` |
| **Related** | [O0269](O0269-profile-guided-inlining.md), [O0274](O0274-profile-guided-code-layout.md), [O0404](O0404-stale-profile-matching.md) |

## The idea

Every profile-guided optimization needs the same two things: a way to **produce**
execution counts, and a stable way to **attach** them to compiler objects.

Two production modes, as in every mature toolchain:

- **instrumented** — the compiler emits counters at block entries and call
  edges, the program writes them out at exit;
- **sampled** — a timer or hardware-counter interrupt records the instruction
  pointer, which is cheaper and unbiased but coarser. On DOS this means hooking
  `INT 08h` or a PIT-driven handler.

The representation is the harder half: counts must attach to **stable
identities** — procedure name plus a structural block ID — so a profile survives
compiler passes without depending on the block's current list position. Matching
profiles across changed source is a separate problem
([O0404](O0404-stale-profile-matching.md)).

## Implemented IR foundation

`IrFunction` assigns each block a monotonically increasing `ProfileId` the first
time it joins the function. Inserting a new entry or otherwise changing block
layout does not renumber surviving blocks. New blocks created by later transforms
receive new IDs instead of accidentally inheriting the heat of the block they
were cloned from.

`IrProfile` stores unsigned 64-bit counts for:

- block entries — `(function, block-id)`;
- CFG edges — `(function, source-block-id, target-block-id)`;
- direct calls — `(caller, block-id, call-ordinal, callee)`; the ordinal counts
  only calls, so unrelated arithmetic inserted earlier in the block does not
  perturb the call-site identity.

Profiles merge by saturating addition, so combining training runs cannot wrap a
hot counter back to cold. The JSON profile format carries an explicit magic name
and version, is written in deterministic key order, and rejects duplicate,
negative-ID, malformed and unsupported-version data on ingestion. A loaded
profile belongs on `IrModule.Profile`; consumers must treat a missing counter as
unknown and fall back to the same static heuristics they use when no profile is
attached.

The design follows the same separation used by LLVM instrumentation profiles:
serialized metadata maps counters back to compiler regions, while optimization
passes consume the resulting counts independently. GCC's `-fprofile-generate` /
`-fprofile-use` split is the model for the producer/consumer CLI.

Cross-build ingestion is available through `IrProfile.CreateFor(module)` and
`IrModule.UseProfile(profile)`; see [O0404](O0404-stale-profile-matching.md).
Legacy counter-only profiles remain readable but cannot prove structural identity.

## Profile input contract (O0268)

```bash
pbc --platform x64 --profile-generate profile.raw PROG.BAS     # Linux training executable (also x86-32)
pbc --platform 6502 --profile-generate TRAIN.RAW PROG.BAS      # C64; written to device 8
pbc --platform x86-16 --profile-generate TRAIN.RAW PROG.BAS    # DOS block/edge counters
pbc --platform x86-16 --profile-sample SAMPLE.RAW PROG.BAS     # DOS BIOS timer-tick samples
pbc --optimize --profile-use TRAIN.RAW PROG.BAS                # consume either form
```

- A training build rejects `--optimize`, `-OZF`, `--profile-use` and every emit/dump stage
  except a DOS `--emit-com`. It must be a standalone executable: units and non-DOS `.COM`
  output are rejected, and on DOS so are `$LINK` programs and `$COMPILE CHAIN` targets.
- The output name must be a 1–16 character disk file name on the 6502 and an ASCII
  path on DOS; `--profile-sample` is DOS-only.
- `--profile-use` reads the JSON profile or a native snapshot (recognised by its magic,
  `IrNativeProfile.LoadAny`). It needs IR compilation, so the dump stages and
  `--emit-basic` reject it.

Reference: [Ralf Brown's Interrupt List, IRQ0](https://fd.lod.bz/rbil/interrup/hardware/08.html)
and [DOS vector services](https://fd.lod.bz/rbil/interrup/dos_kernel/index.html).
Public ABI facts only; no external implementation code.

## Separate work items
- downstream policies such as profile-guided inlining and layout — those consume
  this representation rather than being folded into the collection layer.

With no profile, or with no matching counter for a transformed block, the
optimizer must use the static heuristics of
[O0104](O0104-block-placement.md), so one pipeline remains correct in both modes.
