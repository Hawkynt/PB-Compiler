# O0268 — Profile collection and representation

| | |
|---|---|
| **Status** | 🟡 Partial — stable IR identities, block/edge/direct-call counts, merge and versioned persistence are implemented; profile input and Linux x86 and C64 instrumentation are implemented; DOS collection and sampling remain |
| **Stage** | Compiler + runtime infrastructure |
| **IR** | ✅ `Ir/Profiling/IrProfile.cs`; blocks receive monotonic function-local `ProfileId`s when attached to an `IrFunction`, and `IrModule.Profile` is the shared consumer hook |
| **Verified by** | `IrProfileTests` — identity stability, object-based block/edge/call lookup, deterministic round-trip persistence, saturating merge, malformed-version rejection; `ProfileInputTests` — CLI loading, diagnostics, module attachment and empty-profile parity; `NativeProfileTests` — Linux executable training, profile loading and output parity |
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

## Profile input contract (O0268)

**Must:** accept `--profile-use <file>` on executable/object and hosted IR
emission paths. Load the versioned profile exactly once per invocation and attach
it before the middle end runs, including when optimization is disabled.
A missing, unreadable or malformed file is a compile error, not a silently cold
profile. Explicit profile input is rejected for token/AST/binder dumps and the
AST-only BASIC writer, which cannot consume IR metadata.

**Should:** reuse the same profile for each C64 heap-size retry and keep profile
ownership independent of optimization policy.

**Could:** add optional profile merging at the CLI in a separate change.

**Won't:** introduce an LLVM or GCC profile file dependency. Stale source matching
and optimization policy remain the responsibility of O0404 and the individual
consumer passes.

### Observable behavior

- Given a valid profile, when a module is lowered, then the supplied profile is
  available on the module before optimization, without rewriting the counters.
- Given no profile or an empty profile, when compiling the same source, then
  output is unchanged.
- Given malformed input, a missing path, or a duplicate profile switch, when the
  compiler is invoked, then it exits with a profile diagnostic.
- Given an IR unit output that bypasses optimization, when profile input is
  requested, then the compiler diagnoses the unsupported combination.

The CLI separation follows [GCC instrumentation options](https://gcc.gnu.org/onlinedocs/gcc/Instrumentation-Options.html)
and the metadata/consumer separation follows the
[LLVM instrumentation profile format](https://llvm.org/docs/InstrProfileFormat.html).
These are design references, not source or binary-format dependencies.

## Linux native instrumentation contract

**Must:** `--profile-generate <file>` builds a training executable for x86-32
or x64 (C64 support is described below). Training disables discretionary optimization, captures site identities
before runtime definition and legalization, and instruments only surviving
original sites. Both Linux process exit paths flush a separate profile file;
BASIC stdout and the exit code are unchanged. Generation and use are mutually
exclusive, and generation is rejected for other targets and non-executables
until their runtime collectors exist.

The native writer stores a versioned raw snapshot: ASCII `PBPROF01`, a
little-endian unsigned 32-bit site count, one little-endian unsigned 64-bit
counter per site, and a version-1 JSON site map occupying the remainder. The existing JSON
map fields identify each site; their count values are distinct zero-based
indices into the counter vector. Only actually emitted sites appear in the map.
A native snapshot is accepted by `--profile-use` and converted to the ordinary
`IrProfile` representation; the JSON persistence format itself is unchanged.
Malformed lengths, duplicate indices and trailing/truncated data are rejected.
Counters saturate. A runtime file error is best-effort collection failure,
not a change to the BASIC program's result.

**Should:** retain ordinary static heuristics for unobserved sites.
**Could:** add merging and report conversion commands later.
**Won't:** fabricate observations for sites introduced by legalization or
attempt cross-source matching (O0404).

Given a training executable with a branch and direct calls, when it runs,
then its output and exit status match the uninstrumented executable and the
profile reports the traversed sites. Given its snapshot, when the same
source is recompiled with profile input, then the native counters are
available through the existing IR representation.

## C64 native instrumentation contract

**Must:** accept `--platform 6502 --profile-generate <name>` for PRG
executables. The destination is a 1541 device-8 sequential file name, not a
host path (1–16 ASCII letters, digits, dots, hyphens or underscores).
Capture the same original site identities and write the same native snapshot
format as Linux. Counters start at zero each time the program is entered.
Flush after closing the program's own files but before restoring BASIC's
machine state. Use the existing KERNAL-backed file implementation and treat
a drive or channel error as best-effort collection failure.

Given a program that prints and loops, when the instrumented PRG returns to
BASIC, then the emulator's screen, stack and zero page agree with the
uninstrumented program and the virtual disk contains a readable snapshot.

Reference: [Commodore 64 Programmer's Reference Guide, KERNAL routines](https://www.devili.iki.fi/Computers/Commodore/C64/Programmers_Reference/Chapter_5/page_272.html).
The existing runtime owns the ABI; no external implementation is imported.

## DOS native instrumentation contract

**Must:** accept `--platform x86-16 --profile-generate <file>` for standalone
COM and EXE programs. The destination is an ASCII DOS pathname. Reject linked
units, libraries and CHAIN images for training rather than report incomplete
whole-program counts. Record block entries, direct calls and explicit CFG
edges in the original IR before legalization. Indirect transfers whose
source edge cannot be distinguished are unobserved, not zero. Instrumentation
uses ordinary IR calls and edge splitting with phi repair, so the existing
selector, ABI and allocator account for the instrumentation. Flush the same
snapshot at the runtime's common exit, using DOS create/write/close services,
preserving the program exit code. File errors are best-effort collection failure.

Given the same program in a COM or EXE container, when it exits in the emulator,
then the instrumented build writes the same output and returns the same exit
code, with its profile on the virtual disk.

Reference: [DOS INT 21h file functions](https://dosasm.github.io/docs/references/list_Interrupt.en).
Only the public ABI is used; no reference implementation code is imported.

## Still planned

- target-runtime counter emission/flush for DOS images;
- sampled collection (DOS timer/PIT hook) and address-to-block mapping;
- stale-profile structural matching after source changes
  ([O0404](O0404-stale-profile-matching.md));
- downstream policies such as profile-guided inlining and layout — those consume
  this representation rather than being folded into the collection layer.

With no profile, or with no matching counter for a transformed block, the
optimizer must use the static heuristics of
[O0104](O0104-block-placement.md), so one pipeline remains correct in both modes.
