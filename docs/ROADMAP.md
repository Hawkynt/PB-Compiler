# Roadmap — the open frontier, and what closing each item took

The running engineering log: what is still open, what is done, and - for the
done ones - the evidence and the wrong turns, because a finding recorded without
its false starts invites the next person to take them again.

Entries are grouped by frontier (foreign-object interop, the BASIC features
codegen still rejects, dialect front-end completeness, the optimizer and back end)
and each opens with its state in bold: **Done**, **Open**, or done in a named
partial sense. Claims here are measured - a differential count against the
genuine compiler, a named battery, an emitted instruction - not estimated.

For the per-optimization catalogue see [docs/optimizations/](optimizations/README.md);
for the requirements this works towards, [REQUIREMENTS.md](../REQUIREMENTS.md).

### Float precision: the declared type picks the formatter, it does not round the value

**Done.** PowerBASIC computes a float expression at the x87's own width and lets the static type
choose only the formatter - a SINGLE prints 7 significant digits, a DOUBLE 15. `LowerArithmetic` now
models that: a floating expression is computed in f80 and narrows where PB actually narrows, on the
store into a declared variable, which the `Coerce` at that use site emits because Coerce measures the
value's own width rather than trusting the PB type it is told. `LowerPrintItem` hands the formatter an
f80 and lets the routine's NAME pick the digit count - which is the runtime's own model, where
`rt_print_f32` and `rt_print_f64` share a body and differ only in the digits they set.

It took three attempts and two wrong diagnoses. `PRINT H?/3` with `H? = 200` came out `66.66666`
against PBC 3.50's `66.66667`; the cause was blamed first on the runtime ABI table, then on the
missing 80-bit frame cell. The cell was a genuine bug and is fixed (`MRegSize.Tbyte`, floats sized by
their own width instead of everything wider than a word being called a `Dword` - a DOUBLE was being
addressed through a dword reference - and float temporaries parked at x87 width), but it was not this
one: with all of it fixed the disagreement was unchanged, because the rounding was already in the IR
before any back end saw it, visible in the emitted LLVM as `float 0x4050AAAAA0000000`.

With it modelled, `rt_print_ext` / `rt_fprint_ext` are in the runtime ABI table and DIFF24.BAS agrees.
Differential: 102 compilations, 100 agreeing, 0 disagreeing.

The IR-to-BASIC writer follows the same contract (issue #612):

- **Must:** Given a SINGLE or DOUBLE expression computed at f80 width, when it is printed to the
  console or a file, render its arithmetic inline with operands of the appropriate BASIC type so
  the formatter's digit count is preserved without rounding the intermediate value.
- **Must:** Given a widening conversion of a stored SINGLE or DOUBLE, when the value is printed,
  preserve the original display precision; given an explicit narrowing conversion or typed store,
  keep that rounding boundary.
- **Must:** Given a nested expression, preserve grouping and evaluation order. Do not duplicate
  potentially trapping arithmetic or move it across control-flow or effectful statements.
- **Should:** Given the fixed-point and non-dyadic FOR loops in `tests/diff/DIFF35.BAS` under `pb36`,
  the rendered program writes the same file as the original, including the final counters and
  accumulated sums.
- **Won't:** Change the IR's floating-point semantics, runtime formatters, or other back ends.

### The direct emitter holds an integral operand on the x87 stack across a CALL — eight deep and it is silently wrong

**Closed by the direct emitter's retirement.** Every program now compiles through the IR back end,
which was already right on both reproductions below; the record is kept for the fault it describes.
PB computes integral `+`/`-`/`*` in floating point, and
`CodeGenerator` evaluates the LEFT operand onto the x87 stack before evaluating the right. When the
right operand contains a CALL, the left operand stays on that stack across it — and the 8087 has eight
registers. The eighth pending value overflows the stack and the answer is quietly wrong; there is no
trap, no diagnostic, and nothing in the corpus nests that deep.

Two reproductions, both diffed against genuine PBC 3.50 with `scripts/diff-one.sh … pb35`:

| program | PBC 3.50 | `pbc` direct | routed |
|---|---|---|---|
| eight distinct nested `Ax% = n% + A(x+1)%(n% + 1)`, no recursion | **45** | 52 | 45 |
| `SumI% = n% + SumI%(n% - 1)` at `n% = 20` | **210** | 245 | 210 |

The threshold is exactly the register file: `n% = 6` is right, `n% = 7` is wrong. Two spellings that
avoid holding anything across the call are right at any depth — `SumI% = SumI%(n% - 1) + n%` (the call
first) and `inner = SumI%(n% - 1) : SumI% = n% + inner`. `A1` disassembles to

```
    fild  [scratch]        ; ST(0) = n%    <-- pushed here
    ...
    call  A2               ; <-- and still here
    fild  [scratch]        ; ST(0) = the result
    faddp st, st(1)
```

so the fix is to spill `ST(0)` to a frame temp around a call in the right operand and reload after.
That is faithful — PBC 3.50 evidently does it, which is why it answers 45 — but it changes the bytes of
every `a + f(x)` in the corpus, so it needs the full 504-case differential battery to land rather than a
unit test. It is recorded here rather than attempted because it is a task of its own size.

The routed path is correct on both programs: it computes in integers after `IntegerRecovery` and spills
to the frame, so it has no eight-value ceiling.

### REDIM PRESERVE for memory-model arrays

**Implemented (#597).** Rank-one HUGE, VIRTUAL, EMS and XMS arrays preserve the
common byte prefix, zero-fill new storage and release the old allocation. The
DOS runtime copies HUGE blocks in 32 KiB chunks and EMS blocks by mapping one
page from each handle into separate physical windows. The descriptor is updated
only after copying; lower-bound changes raise Error 9. Regression coverage is
in `BackendPagedArrayTests`; see [PB36-LANGUAGE.md](PB36-LANGUAGE.md#memory-model-arrays-huge-virtual-ems-xms) for the contract and the
historical VIRTUAL compatibility distinction.

## A. Foreign-object interop / ABI (the active frontier)

Extends the OMF reader/linker + calling-convention work already landed.

### Must
- **Routed near ABIs. Done.** `IrCall` preserves the declared BASIC, PASCAL,
  CDECL, STDCALL, FASTCALL, MSFASTCALL, BCFASTCALL or WATCALL identity. The x86-16 descriptor maps order, cleanup, distance and
  register slots; routed CDECL/STDCALL callers use right-to-left argument groups and CDECL caller
  cleanup. Routed FASTCALL callers stage leading 8/16-bit or near-pointer values in AX/DX/BX.
  WATCALL also assigns LONGs to DX:AX or CX:BX, stops register allocation when no legal pair remains,
  pushes overflow right-to-left and removes it in the caller. Source
  procedure DEFINITIONS route under every convention as well, the register ones through a prologue
  that spills those same registers into their frame cells, and so do GENERATED definitions (clones):
  `X86CallAbi.TryDefinitionStackLayout` derives their spill plan from the IR signature and convention
  alone (`BackendGeneratedCloneRoutingTests` runs an O0283 clone under every register convention).
- **Vendor-specific register ABI identities. Done (#586).** `FASTCALL` stays the repository's own
  positional AX/DX/BX word convention. `MSFASTCALL` (Microsoft C 6.0/7.0 `_fastcall`) and `BCFASTCALL`
  (Borland C++ 3.1 `_fastcall`) are separate identities with the vendors' typed allocation, Pascal-order
  callee-cleaned stack and `@name` decoration; `WATCALL` remains distinct. The rules, their sources and
  what is verified against genuine objects are in docs/LINKER.md ("fastcall / watcall").
- **C++ name mangling / demangling.** *Diagnostic half done:* a C++ free function links
  through `ALIAS "<mangled public>"`, and `Emit/Omf/Demangle.cs` turns an unresolved
  Borland, MSVC or Watcom public back into `name(types)` in the link error
  (`DemangleTests`, [docs/LINKER.md](LINKER.md#c-mangled-symbols)). *Still TODO:* resolving
  a declaration to its mangled public without a hand-written `ALIAS`. *Touch points:*
  `Linker.Resolve`, `ALIAS` surface. This is the original question that opened the interop thread.
- **Far pointers & non-tiny memory models.** *Foreign far segments done.*
  `OmfToPbu` lowers far (`Base16`/`Pointer32`) fixups and data-segment fixup sites; segments
  addressed through their own frame (ungrouped `FAR_DATA`/`FAR_BSS`, medium/large-model
  `MODULE_TEXT`) fold into the one 64 KiB segment while it fits and otherwise get their own
  paragraph behind it, with every far FIXUPP measured against its real frame and an MZ
  relocation per segment word (docs/LINKER.md "Multi-segment images",
  `MultiSegmentLinkTests`: a 184 KiB large-model image runs under DOSBox). The BASIC
  program's own code beyond 64 KiB splits on `$SEGMENT` into far code segments, every
  procedure far as in PBC 3.50 (#891, docs/LINKER.md). *Still TODO:* `$SEGMENT` together with
  units or objects, and calling an EXTERNAL far (`RETF`) procedure directly from BASIC.

### Should
- **Register argument classes. Done (#588).** WATCALL LONG and far-pointer pairs (segment in the
  high register; a far-typed IR argument at a call site, or O0282's private far pair - BASIC source
  has no far-pointer parameter, so no source definition takes one); WATCALL floats follow wcc's default `-fpi` rule (on the stack, and every later
  argument with them), while O0282's private `WatcallFpc` identity keeps Watcom's `-fpc` register
  floats; MSFASTCALL/BCFASTCALL allocate ints, near pointers and LONGs by the vendors' tables and push
  floats. One planner, `X86CallAbi.PlanRegisterArguments`, serves call sites, source definitions and
  generated definitions. A Microsoft far pointer declines (QuickC 2.5 and C/C++ 7.0 disagree).
- **C-runtime linking (M3).** *No-crt0 subset done.* Beyond leaf `strlen`, a genuine
  `printf`-family routine now links and runs: Borland/Turbo C small-model **`sprintf`**
  formats an integer into a buffer through the real `CS.LIB` formatting engine
  (`_VPRINTER`/`_LTOA`/`_memcpy`/`_REALCVT`, ~5 members trimmed from 200+). DGROUP is laid
  into the single segment (every `_DATA`/`CONST`/`_BSS` relocated behind the code, `_BSS`
  folded as zero fill so its cells get a fixed offset and start zeroed without `crt0`); the
  one startup-provided symbol the integer path references but never executes
  (`_REALCVT`'s `__RealCvtVector`) is satisfied by a lazy, last-resort `CrtSupport` stub.
  *Still TODO:* the routines whose graph genuinely needs the C startup — MS C 6.0
  `sprintf` (buffered `FILE` + heap) and the `malloc` family — require hosting `crt0`'s
  DGROUP markers (`_edata`/`_end`/`_main`) and near-heap init (`__nheap_desc`/`__psp`);
  those fail cleanly with an unresolved-startup diagnostic today.
  *Touch points (done):* `OmfToPbu` DGROUP/BSS layout, `Emit/Omf/CrtSupport.cs`, `Linker`
  last-resort provider. *Remaining:* `crt0` hosting / DGROUP-marker synthesis.
- **Watcom CRT via `WATCALL` declarations** — now feasible since `WATCALL` exists
  (its CRT is register-convention; `_strlen`-style cdecl calls mismatch).

### Could
- **Emit OMF `.OBJ` / `.LIB`.** *Done — genuine MS-LINK compatible.* `OmfWriter`
  (`Emit/Omf/OmfWriter.cs`) emits a `PbuFile` as a 16-bit OMF object —
  THEADR/LNAMES/SEGDEF/PUBDEF/EXTDEF, chunked LEDATA (≤1024 B) and FIXUPP for every
  `PbuFixup` kind, MODEND. `OmfLibraryWriter` archives several such objects into a
  `.LIB` whose **hashed dictionary uses the genuine OMF library hash** (the real
  MS/Intel/Watcom `omflib_hash` — case-folding both-ends rotate, 37 buckets) so foreign
  linkers (LINK/Watcom/Borland, and via OMF any C/asm toolchain) resolve PB symbols
  through it. Verified to be the *same* hash all four staged toolchains' librarians use:
  it locates every public in the genuine Borland (`CS`/`MATHS`), Turbo C (`C[CLMS]`),
  MS C 6.0 (`SLIBCR`) and Watcom (`CLIB*`) runtime libraries (`CInteropTests`
  `LibHashMatches_*`). Both
  round-trip through our `OmfReader`/`OmfToPbu`/`OmfLibrary`; an independent in-test
  port of the genuine hash+search locates every emitted symbol; and genuine MS
  `LINK.EXE` consumes both an emitted object and an emitted `.LIB` (`OmfTests`,
  `OmfLibraryWriterTests`, `LinkOracleTests`). The CLI exposes both: `pbc --emit-obj`
  writes a linkable `.OBJ`, `pbc lib build out.LIB ...` writes an OMF archive
  (`EmitObjTests`, `LibBuildTests`).
- **Per-convention auto name-decoration. Done (#591).** Without an `ALIAS`, an import or a defined
  procedure's public is decorated for its convention: cdecl `_name`, stdcall `_name@N`, fastcall
  `@name`, watcall `name_`, pascal upper case (docs/LINKER.md, "Automatic name decoration").

## B. BASIC language features codegen still rejects

### Oracle-confirmed fidelity gap (found once the pb35 differential battery could run locally)
- ~~**LONG multiply overflow should trap Error 6, not store the sentinel.**~~ - done: an
  overflowing signed-LONG product narrowed into a LONG store range-checks before `FISTP` and raises
  Error 6, a wide use prints the full product, and DWORD multiply wraps - byte-identical vs PBC 3.50
  (`DIFF105`; the LONG `+`/`-` wrap is `DIFF113`). See docs/QUIRKS.md.


Straight from the `Unsupported(...)` survey.

### Should
- ~~`ON ERROR RESUME NEXT`~~ - done (inline mode; byte-identical vs PBC 3.50, battery `DIFF84`).
- ~~`ARRAY SORT`/`ARRAY SCAN` on non-string arrays, and `TAGARRAY`~~ - done: numeric arrays of every element kind (signed/unsigned BYTE/WORD/DWORD/INTEGER/LONG/QUAD, SINGLE/DOUBLE/EXT) sort and scan byte-identical vs PBC 3.50 (battery `DIFF86`), including ASCEND/DESCEND, all six SCAN relops, and `ARRAY SORT ... TAGARRAY`. The comparison runs on the x87 (elements widened into a staging cell), so unsigned values past their signed range still order by true value. FROM/TO ranges and COLLATE stay string-only (rejected for numeric arrays, as in genuine PBC).
- ~~Finish `QUAD` (64-bit integer) operators~~ - done: every `QUAD` operator (`+ - * \ MOD AND OR XOR EQV IMP`, comparisons, unary `- NOT`, and the float-typed `/` and `^`) is byte-identical vs PBC 3.50 (battery `DIFF85`). The remaining `Unsupported` arm in `EmitInt64Op` is an unreachable guard: the binder types `QUAD /` as DOUBLE and `QUAD ^` as EXT, so both run on the float path, never reaching the integral op switch.

### Could
- ~~**Graphics statements (`LINE`/`PSET`/`PRESET`/`CIRCLE`/`PAINT`/`DRAW`)**~~ - done: all are
  generated, including `LINE (x,y)-STEP(dx,dy), c, BF` (`LineStatementTests`, `CircleStatementTests`,
  `PaintStatementTests`, `DrawStatementTests`, `PlanarGraphicsDosBoxTests`); the remaining graphics
  gaps are listed under Features in the README.
- ~~**Constant-propagate the counter into unrolled loop bodies.**~~ - done in the IR middle end:
  each fully-unrolled copy is seeded with its counter literal
  ([O0066](optimizations/O0066-unrolled-counter-propagation.md)); the direct-emitter blocker
  described here went away with that emitter.
- `REDIM PRESERVE` of multidimensional memory-class arrays.
- Remaining `PRINT USING` mask tokens and numeric range (S2); see [runtime masks](PRINT-USING.md).
- ~~UDT compare/copy edge cases; `ABSOLUTE` arrays without an `AT` segment~~ — implemented for
  nested records, indexed record fields and supported typed dereferences; missing `AT` is
  diagnosed during binding. See [the specification and probe inventory](DIALECTS.md#whole-record-values-and-absolute-array-edge-cases-598)
  and `BackendUdtEdgeCaseTests`; legacy-oracle validation remains separate.

## C. Dialect front-end completeness (`docs/BASIC-FAMILY.md`)

The GW-BASIC, BASICA and QBasic front-ends **already exist and are oracle-validated**
(`--dialect gw|basica|qbasic`, byte-identical `DIFF01` batteries) — earlier roadmap
text here was stale. Remaining dialect work is *deeper per-dialect coverage*, not new
front-ends:

### Could
- ~~Broaden each dialect's diff battery beyond `DIFF01`~~ - done: arrays, string functions,
  `DATA`/`READ` and the error model, see [the table](BASIC-FAMILY.md#what-every-dialects-battery-covers).
- Run-time checks GW-BASIC makes and `--dialect gw` does not, measured with PC-BASIC 2.0.8:
  - error 5 for an argument out of range: `CHR$(300)`, `ASC("")`, `STRING$(-1,"x")`, `SPACE$(-1)`,
    `LEFT$`/`RIGHT$` with -1, `MID$(A$,0)`, `INSTR(0,A$,"b")`, `Q%(-1)`; `SQR(-1)` and `LOG(0)`
    raise 6 here instead of 5
  - error 6 for `CINT(40000)`, `HEX$(70000)` and `70000 \ 2`; error 9 for a subscript above the bound
  - `32767 + 1` is 32768 there and wraps here; `VAL("1 2 3")` is 123 there and 1 here
- ~~Per-family intrinsic-catalog gaps (e.g. GW vs QB `INSTR` start arg) verified
  against the oracle~~ - done: every name of the built-in catalog was compiled as a plain
  variable by genuine BASCOM 1.00, QB 3.00, BC 4.00/4.50/7.00/7.10 and run by GW-BASIC 3.23.
  `DialectFacts` records which release reserves each (QB 4.00 added `CLNG`, `SEEK`, `UCASE$` and
  nine more; PDS 7.00 `DIR$`/`CURDIR$`), and in a Microsoft dialect the rest belong to the program:
  its own `FUNCTION Round!` or `Repeat$`, an array `TALLY`. PowerBASIC's extra argument forms
  (`STR$` digits, `LTRIM$` set, `HEX$` width, `ASC` position, `CHR$` list, `RND` range, `PEEK`
  segment, bare `POS`/`FRE`/`LPOS`) are refused, as every original refuses them. GW-BASIC has
  `INSTR`'s start argument like the rest. Batteries `INTRNAME` (QB 4.0-PDS 7.1, QBasic) and
  `INTRNAMA` (GW, BASICA, QB 1.0-3.0). QBasic's own catalog was not probed (it validates the whole
  program before running it); it is taken as QB 4.5's.

### Known issue (oracle environment, not codegen)
- `pds70`/`pds71` diff batteries currently FAIL with "real PBC produced no RESULT.TXT":
  the genuine BASIC PDS 7.x `BC.EXE` oracle does not run in the current DOSBox setup
  (empty BCLOG, no `T.OBJ`). Pre-existing, reproducible, environment-side; our codegen
  is unaffected. Needs the pds7x oracle invocation re-validated under DOSBox.

## D. The platforms beyond DOS: 6502, x86-32, x64 (`docs/BACKENDS.md`)

All three are emitted by pbc alone. x86-32 and x64 compile integer and floating-point programs to
static Linux ELF files; the 6502 compiles integer and floating-point programs to a C64 `.PRG`. `NativeBatteryTests` and
`Mos6502BatteryTests` list every battery program each still declines, with the reason, and hold a
floor under how many they accept - they are this section's to-do list.

### Must
- **Every BASIC idiom on every platform.** `tests/idioms` holds one program per family - strings,
  `PRINT USING`, the clock and keyboard, the console, files sequential and random, `FIELD`, FIX and
  BCD, arrays with `ARRAY SORT`/`SCAN`, array parameters, records, control flow, error trapping,
  `DIR$`/`COMMAND$`/`ENVIRON$`, `DEF SEG`/`PEEK`/`POKE`/`DIM AT`/`HUGE`, and the DOS and BIOS
  services behind `CALL INTERRUPT` - and `FlatTargetIdiomTests` holds x86-32, x64 and the 6502 to
  what each program's DOS build prints; every program is also checked against genuine PBC 3.50.
  What a flat machine makes of each DOS idiom is tabled in `docs/BACKENDS.md`. Issue #603 adds
  virtual segment-register moves and explicit numeric segment overrides, native `FILES`, and
  native `CHAIN`/`RUN` with COMMON handoff, hosted `SHELL`/`EXECUTE` (trappable error 5 on the C64),
  and virtual string-manager word handles and live character addresses (`CALL GetStrLoc`). Other
  segmented addressing forms and full idiom/differential verification remain separate work.
- **The differential battery on the flat targets.** `FlatTargetDiffBatteryTests` compiles
  `tests/diff/**/*.BAS` for x86-32, x64 and the 6502 against the DOS build and pins, by name, every
  program that does not agree (`docs/BACKENDS.md`): `COLOR`, graphics, the console
  in a pipe and the C64's 46 KB.
  Compile time under `$OPTIMIZE SPEED` (`DIFF83`, `DIFF94`, `DIFF95`) dropped from tens of minutes
  to one or two per flat target: predecessors come from a cached map, dominance is a constant-time
  query, and frame-cell packing and liveness are no longer quadratic. CI runs the battery in a job of
  its own, two shards.
- **Smaller 6502 code.** Code is dominated by `LDA`/`STA` between memory cells, every SSA value
  living in one. Done: frames overlay along the call graph (the innermost in page zero), values
  whose lives never meet share a cell, a narrowing cast takes its source's cell, phi copies move
  straight to their phis, redundant accumulator loads go, and branches fall through to their true
  side (O0408-O0410). Phi cells coalesce with dying, non-interfering incoming cells; single-use
  byte ALU results stay in A for adjacent arithmetic or X for an adjacent variable shift (#605).

- **Registers on x86 (done, #607).** The native x86-32 and x64 emitter uses linear-scan allocation
  for integer temporaries in scratch-safe regions, with frame slots for spills and other values.
  See [the allocation contract](FLAT-X86-REGISTER-ALLOCATION.md).

### Should
- **RANDOM and BINARY files past 4 KB on the 6502** - they live in a RAM cache while open; a larger
  one would need the 1541's REL files, whose `P` command positions by record.

### Could
- **Further native OS runtime coverage** - FreeBSD and NetBSD console targets are implemented for
  x86-32 and x64 (see [native OS specification](NATIVE-X86-OS.md)); port the remaining file, directory,
  terminal and clock primitives before claiming the full Linux runtime feature set.

## Won't (for now)
- Win16 / protected-mode targets; 32-bit OMF.

## The direct tier's own optimizer and assembler

Two pieces of work that were deliberately not IR work, recorded here because the porting ledger below
would otherwise read as the whole optimizer story. The first went with the syntax-level optimizer; the
second is the assembler's and is still in use.

### O0016 value facts are a reduced product, not three lattices side by side

**Removed with the syntax-level optimizer.** `CodeGen/ValueFactReduction.cs`, `IntervalRange` and
`KnownBits` were deleted together with the direct tier; value ranges and known bits now come from
`Ir/Analysis/IrRangeAnalysis.cs` and `Ir/Analysis/IrKnownBitsAnalysis.cs`.

What it did: `ValueFacts` carried an interval, a known-bit set and a congruence next to each other,
and every consumer asked whichever domain happened to answer its question. `ValueFactReduction`
reduced the three against each other to a local fixpoint before anyone saw them: `[0,1]` proves
every bit above bit 0 is zero, a mod-8 residue fixes three low bits, and fixed low bits in turn imply
a power-of-two congruence. `IntervalRange` routed its binary, negate, `NOT`, compare and store-join
transfers through that reduction instead of computing an interval and discarding what the other two
domains would have added.

Contradiction was a first-class answer rather than a narrower lie: a range that left its declared
type's bounds, or a bit set demanding a bit be both one and zero, collapsed to `ValueFacts.Unknown`.
One representational hole was recorded rather than papered over - the interval payload was a signed
`long` and could not represent an unsigned 64-bit value with bit 63 set, so that case kept the bit
domain and dropped only the interval.

This was a pre-emission lattice the DIRECT emitter consulted, gated on `--optimize`. The IR's range
reasoning - `Sccp`, `CorrelatedValueProp`, `RangeCheckElim` over `IrRangeAnalysis` - never shared
anything with it.

### O0092: flag-safe zero and INC/DEC encodings, chosen after scheduling

**Done for two idiom families.** `Asm/Assembler.EncodingSelect.cs` runs once the SPEED scheduler has
fixed the instruction order and rewrites two shapes in the emitted buffer: `ADD r16,1` / `SUB r16,1`
become one-byte `INC` / `DEC`, and `MOV r16,0` becomes `XOR r16,r16`.

Both change the flags, so both are legal only where that difference cannot be observed, and the proof
is deliberately stronger than it has to be: a later instruction must FULLY redefine the arithmetic
flags before any recorded read of them, and any recorded flag read, any gap in the recorded run, or
reaching the end of the run without a complete redefinition makes the rewrite decline. That keeps
machine-level flag behaviour exact for inline asm and for callers, not merely for BASIC control flow.

The INC/DEC half is gated on the pre-386 target - `Allow386Jcc` is the assembler's already-established
boundary between the byte-starved default and every later selectable core - because the byte saving
stops being a universal SPEED win once execution and dependency cost matter more than the prefetch
queue. The order between the two families is load-bearing: INC/DEC runs first and the run is re-sorted
afterwards, so an `ADD`-1 that has just become a CF-preserving `INC` can no longer be mistaken for the
full flag kill that would have justified turning an earlier `MOV` into an `XOR`.

Still missing is the general case this is named for: a per-target encoding competition that costs
every alternative encoding against the selected CPU, rather than two hand-written families.

## The IR path towards output parity with the direct emitter

The IR path (`Ir/` -> `Backend/`) is now the only code generator: routing is mandatory, and a body
it declines is a compile error. What follows is the record of how it got there. Measured by
`BackendCoverageTests` over the 165-program battery, it reached:

| | |
|---|---|
| programs reaching the IR at all | **161 / 165** — every one the FRONT end accepts; the other 4 it rejects |
| **functions ROUTED in production, `--optimize`** | **263 / 263** |
| **functions ROUTED in production, `--no-optimize`** | **259 / 263** |
| **whole module bodies the back end owns** | **161 / 161** |
| functions the SELECTOR would take, if offered one | 263 / 263 |
| module bodies the selector would take | 161 / 161 |

The last two rows are what this table used to report as coverage, and they are not it.
`CodeGenerator.BackendProcs` refuses a procedure on its SHAPE — QUAD, BYTE, FIX, EXT or
record values, an unsupported BYREF pointee, a non-default calling convention, or error handling in
the body — before the selector is asked, so a procedure it skips lands in neither half of the ratio
and 263/263 means "of the functions we attempted, how many succeeded". The routed rows come from the
production code generator's own record of its own decision (`CodeGenerator.BackendDeclines`). The
optimized corpus gap is now empty: `LINKDEMO` routes when the census supplies the `MATHUNIT.PBU` named
by its `$LINK`; near CDECL/STDCALL declarations route too, as do FASTCALL, MSFASTCALL, BCFASTCALL
and WATCALL call shapes, including their LONG, far-pointer and float classes. With optimization
off, four selector gaps remain: two phi edge-copy cycles, one `FPToSI f80 -> i64`, and one `f32`
`select`. Near BYREF
INTEGER/WORD/LONG/DWORD/SINGLE/DOUBLE
parameters now route through one-word pointers and are pinned by mutation, aliasing, recursion,
optimizer-mode execution, and the SPEED caller/callee fixpoint. Whole classes the corpus never
exercises — QUAD, BYTE, FIX and EXT parameters and results, the four non-default conventions, error
handling in a procedure body — remain pinned one program each by `BackendRoutingGateTests`.

Dynamic STRING procedure values use the same one-word stack/AX representation as the direct emitter.
The IR now makes the non-representational part of that ABI explicit: BYVAL transfers ownership to the
callee, BYREF passes the owner cell, results transfer back to the caller, and locals, copy-in
temporaries, discarded results and BYVAL parameters are each released at their ownership boundary.
That routes the two string-returning corpus functions and the one string-parameter procedure in both
optimizer modes.

Dynamic-string `SWAP` now transfers the two raw runtime handles between their owner cells, including
far string-array elements, without duplicating or freeing either handle. That removes the last
procedure-body lowering decline and returns `CODEGEN.BAS` to production whole-module routing.

**Every function the selector takes is now allocated.** The last one that was not was `DIFF56`'s module
body — a 32-bit accumulation over a static array — and it took two independent repairs, one on each
side of the pressure:

- **the scheduler no longer manufactures pressure it cannot pay for.** With constant bounds the loop is
  unrolled, so all ten element loads are ready at the top of the block, and a list scheduler maximizing
  independence issues them there: ten live values on a six-register machine, where the selector's own
  serial order needed four. `MachineScheduler` now measures the peak simultaneous live count of a
  proposed order and keeps the written one when the reordering would cross the register file. Below six
  it changes nothing, so this only ever refuses a schedule that could not have been allocated.
- **the spiller has an answer for pressure it did not create.** Live-range splitting only considered
  values live across a full-register clobber, which is the pressure a `CALL` makes; four `LONG`
  accumulators wanted at once are eight words with no call in sight, and none of them can move to
  memory as it stands (a value loaded out of an array already has a memory operand in its defining
  instruction, so making it one too would be a memory-to-memory `MOV`). `Spiller.SplitOne` gained a
  second pass over plain pressure, with `MFunction.SplitValues` recording what it has already taken
  apart so the transformation terminates.

Each is load-bearing on its own: the accumulation routes without the scheduler gate, and the
four-accumulator procedure declines without the splitting pass whether it is scheduled or not.

### Inline assembly

Carried, not understood. `IrInlineAsm` holds the text of a `!` statement as an opaque barrier, and the
function containing one is flagged `HasInlineAsm` so `IrPassManager` skips it whole - the same trade
made for `HasErrorHandler`, and the one the direct emitter already makes.

It is a barrier rather than a modelled instruction deliberately. A modelled one needs every operand,
result and clobber the text implies, and a list that is one entry short miscompiles silently: the same
failure as an under-declared machine effect, which is how an `FSQRT` ended up scheduled past the store
that captured its answer. Guessing is worse than declining.

What it buys today is that inline asm stops being a **wall**. A program with one `!` line used to keep
every one of its procedures off the IR path; now only the procedure containing it is unoptimized, and
its siblings promote, fold and route normally. The IR-to-BASIC writer renders it back verbatim, which
is exact rather than approximate - the writer's target is PowerBASIC, so the faithful rendering of `!`
text is that text.

**The frame resolver is done.** Names are bound at LOWERING, against the semantic model, and travel on
the instruction: `IrInlineAsm.Names[i]` is the identifier that operand `i` addresses. The selector
turns each bound pointer into the machine cell it denotes, and `MachineEmitter.FrameResolver` answers
the assembler from those cells - so the emitter never has to know what a BASIC variable is, only where
this back end put it. That is the question the direct emitter's resolver could not answer for a frame
it did not lay out.

Collecting the names is done by ASSEMBLING the text against a throwaway target with a recording
resolver, not by scanning it: the real parser knows which tokens are registers, which are mnemonics
and which are operands. (The stand-in it answers with has to be MEMORY - a constant makes `MOV n, AX`
not an instruction, and every write-to-a-variable block reported itself unbindable - except for a
BASIC LABEL, which has to be answered as a label for the same reason: `JNZ [BP+0]` is not an
instruction either. So the probe asks the lowering which kind each name is rather than guessing from
the spelling, and reaches the conclusion the real resolver will.)

**A BASIC label binds too**, to the block's own address rather than to storage: `!JNZ AddLoop` is a
jump the CFG does not draw, and the address it needs is the `IrBlockAddress` an `ON ERROR` handler and
`CODEPTR32` are already named by. Which makes the keep-alive rule automatic - the block is
address-taken, so `SimplifyCfg` and `Sccp` may not merge or drop it.

**Closed:** a register an `!` statement loads now survives an intervening BASIC statement on the routed
path. The allocator used to be free to put a temporary in `CX` with no way to know the text cared, and
the direct emitter left `CX` alone by luck rather than by contract; the statement now DECLARES what it
defines and reads - the assembler reads it out of the text - and the allocator reserves the register
over the stretch between the two statements. `LOWLEVEL.BAS` relies on exactly this and routes whole,
printing 5 where it printed 1. A register something in between destroys (a call owns the whole
caller-saved file) still declines, because no allocation can answer that one.

**Inline asm routes.** Getting there needed one more thing, and it was not in the asm path at all: a
single-slot alloca is now addressed AS its slot rather than through the register its `LEA` put the
address in. Nothing indexes a scalar - only a multi-slot block needs a base to walk from - and that
register was costing real allocations, because a value used as a memory BASE is the one thing the
spiller cannot move, so any instruction clobbering the whole register file in between left it nowhere
to go. Inline asm is exactly such an instruction; the register file it clobbers is why the function
selected and never allocated.

**Dead single-slot alloca addresses — implemented (#614).** Given a single-slot alloca whose
address register has no machine-level reader after phi lowering, selection must omit its defining
`LEA`, including with optimization disabled. Direct stack-slot accesses, frame layout and zero-start
requirements remain unchanged. Given an address that is read as a value, a memory base/index/segment,
or on a phi edge, the defining instruction must remain. Multi-slot allocas retain their existing
last-slot address convention. This is a selection cleanup, not general dead-code elimination.

`LEA` computes an effective address without reading memory or modifying flags (Intel instruction
reference, [LEA](https://intel.github.io/SDM/instruction/LEA.html)).

### Float comparison as a value - implemented, and the precision gap it exposed is closed

`FLD lhs; FLD rhs; FXCH; FCOMPP; FSTSW AX; SAHF` then the usual -1/0 diamond, with the UNSIGNED
conditions because SAHF puts C3 in the ZF and C0 in the CF and the x87 never sets the sign flag. It is
now in the machine IR. `FSTSW AX` explicitly clobbers AX, `SAHF` explicitly reads it and writes the
flags, and both `FCOMPP` and the status transfer are x87 operations for scheduling purposes. All six
ordered predicates materialize BASIC truth as `-1` or `0` and survive scheduling and allocation.
This is the direct emitter's status-bit mapping. Comparisons involving a raw NaN reconstructed from
binary data still need a vintage-compiler oracle before either path can claim dialect-exact behavior.

The first implementation exposed fourteen differential disagreements. They were not an x87 temporary-
width problem: `DIFF02` printed `1.20000000447035` where the direct emitter printed
`1.20000004023314` because constant-step lowering built a DOUBLE IR constant directly from the host
`double` returned by `ConstantFolder`. That bypassed the source rule that an unsuffixed `0.3` is first
a SINGLE. Float literals now quantize at that source boundary, and a constant FOR step goes through
the same `LowerExpr` plus coercion path as a runtime step. Ten more programs participated in both
optimization modes at that milestone: 228 participating, 222 agreeing, 6 outside the executor's
opcode set, and 0 disagreeing.

### Signed 32-bit division and remainder - implemented through the DOS runtime

The IR's `SDiv` and `SRem` pair values now use the same ABI as the direct emitter: dividend in
`DX:AX`, divisor in `CX:BX`, and the selected result in `DX:AX`, calling `rt_ldiv` or `rt_lmod`.
The helpers handle runtime divisors, sign the remainder like the dividend, preserve the established
`MINLONG \ -1` result, and raise PowerBASIC Error 11 through `rt_raise` for zero. The four pinned
argument moves and the call declare their physical clobbers, so scheduling cannot split the sequence
and the allocator spills around it.

This removed all five `SDiv on i32` and the one `SRem on i32` census entries. Selection/routing moved
from 200 to 205 functions and whole-module ownership from 110 to 113 programs. The broader corpus
differential now reports 234 participating, 228 agreeing, 6 outside the executor's opcode set, and 0
disagreeing. `DIFF32` reaches the next honest blocker, an `i64`-to-`u32` truncation, instead of being
counted as complete merely because division selects.

### SINGLE/DOUBLE procedure ABI - routed through declared-width stack cells

IEEE `SINGLE` and `DOUBLE` BYVAL parameters and function results now use the direct emitter's
BASIC/PASCAL ABI end to end. A callee loads each incoming parameter straight from its caller-owned
four- or eight-byte stack cell. A caller first stores the x87-width intermediate into a temporary of
the parameter's declared width - the required IEEE rounding and encoding boundary - then pushes its
words high to low. A real function returns on `ST(0)`; its caller immediately parks the result in the
ten-byte cell used for float SSA temporaries, restoring the selector's empty-x87-stack invariant.

The scheduler now knows that a `PUSH` from a stack/data/parameter cell reads memory, so it cannot move
one of those pushes above the `FSTP` that creates the staged argument. Focused selection tests pin the
widths and word order; an executed two-argument `DOUBLE`/`SINGLE` function plus a `SINGLE` precision
boundary agrees with the direct emitter.

This removes both `FNDouble returns f32` call declines, the `Half returns f32` decline, and the
remaining `f32 parameter has no frame cell` decline. Selection/routing is now 209 of 233 functions and
whole-module ownership is 116 of 135 lowered programs, with zero allocation declines. The corpus
differential remains 234 participating, 228 agreeing, 6 outside the executor's opcode set, and 0
disagreeing: those programs already counted as participating because another procedure routed; the
new result is that their complete module bodies are now owned. `EXT`, MBF, BYREF reals, and wide/float
foreign register-convention values remain separate ABI work.

### Remaining DOS string kernels - explicit runtime ABI mappings

The IR's last three string calls with existing DOS implementations now cross the same explicit bridge
as the rest of the string runtime. `rt_str_compare` calls consuming `rt_strcmp` with handles in
`AX`/`DX`, then sign-extends its word-sized `-1`/`0`/`1` answer to the IR's `i32`. Two-argument
`rt_str_mid2` calls `rt_strmid` with the direct emitter's `DX=7FFFh` maximum-length preset.
`rt_str_mid_assign` calls `rt_midset` with target/start/limit/replacement in `AX`/`CX`/`BX`/`DX`; the
kernel consumes the replacement and returns the duplicated, mutated target handle in `AX` for the IR
store back to the lvalue.

The selector tests pin those registers, the preset, and the result extension. Executed tests use
runtime INTEGER start/length values and compare optimized and unoptimized routed images with the direct
emitter. Arbitrary true 32-bit indices still decline unless the existing word extraction proves that
narrowing is safe; their historical overflow behavior needs an oracle rather than an implicit truncation.

All four affected module bodies (`DIFF02`, `DIFF40`, `DIFF54`, and `STRINGS`) route at this milestone.
Selection and routing move 209 → 213 of 233 functions, whole-module ownership moves 116 → 120 of 135
lowered programs, and allocation declines remain zero. The differential moves to 242 participating,
235 agreeing, 7 outside the executor's opcode set, and 0 disagreeing.

### Shared arrays and STATIC locals - one data layout, stable identities

The x86-16 back end now addresses shared static arrays through the cells the direct emitter already
owns. A global-array GEP materializes `OFFSET g.name` plus its constant or runtime byte offset; loads
and stores then use the resulting address normally. No second data segment or competing layout exists.

`STATIC` locals use the same bridge, but their IR names now include their owning procedure:
`static.<procedure>.<local>` (and an overload index where PB 3.6 needs one). This makes two legal
`STATIC count` declarations distinct and lets emission resolve each name to the exact `VariableSymbol`
whose `SlotOf` cell the direct path uses. Synthesized globals such as `.data_cursor` no longer decline
either - see below.

This removes all four shared/static named-procedure declines in `SHAREDG` and `SUBFN`. Against the
post-pull census, selection and routing move **220 → 224 of 240**, whole-module ownership moves
**126 → 127 of 142**, and allocation declines remain zero. `SHAREDG` joins differential execution in
both modes, moving it to **256 participating, 249 agreeing, 7 emulator-limited, and 0 disagreeing**.

### Integer switch selection - every lowered named procedure now routes

`IrSwitch` now selects to an explicit 8086 compare chain. Byte and word selectors compare each case
directly. A dword selector first branches on its high word, then compares low words inside the matching
group, preserving all 32 bits without inventing a 32-bit machine instruction. Default and case edges
remain explicit in the machine CFG, and successor phi values are copied before dispatch.

Switch equality is defined once as fixed-width bit equality across SimplifyCFG, SCCP, and instruction
selection. Signed and unsigned spellings of the same pattern therefore agree (`i16 -1` is `i16 65535`),
while the verifier rejects non-integer conditions, out-of-width cases, and duplicate patterns.

Language-level `ON GOTO` first coerces its selector to the historical 16-bit `INTEGER`, matching the
direct emitter: `65537&` therefore selects arm 1. Focused execution covers negative, zero, every
in-range arm, the first value above the range, and that LONG-to-INTEGER truncation in both optimization
modes. The general raw-I32 switch path is separately verified through selection, scheduling, and
allocation.

Selection and routing move **224 → 225 of 240**, with zero allocation declines. The census now has
**no declined named procedures** among the programs that reach IR. Module ownership and the
differential counts remain 127/142 and 256/249/7/0: `CODEGEN.BAS` already participated through other
routed functions, while its `main` still honestly declines at an external call.

### Binary-record strings and paired runtime results - explicit and trimmable

The complete binary-record family now crosses the runtime ABI. `MKI$`, `MKL$`, `MKDWD$`, `MKS$`, and
`MKD$`, together with `MKBYT$`, `MKWRD$`, and `MKE$`, stage exact little-endian integer or
declared-width IEEE bytes in `rt_scratch`, allocate an owned BASIC string, and remain a separately
trimmable runtime section. `CVI`, `CVL`, `CVDWD`, `CVS`, and `CVD`, plus the
`CVBYT`/`CVWRD`/`CVE` aliases, use the existing copy/pad kernel. Selection then loads the exact byte,
word, dword, binary32, or binary64 scratch representation for both the ordinary and start-offset CV
forms.

The ABI also represents a 32-bit answer in `DX:AX`. Integer-range `RND`, `LOF`, and `LOC` copy both
halves immediately after their runtime call, giving scheduling and allocation explicit dependencies
on the physical result pair.

`DIFF08` and `DIFF58` now route as whole module bodies. Selection/routing moves **225 → 227 of 240**,
module ownership moves **127 → 129 of 142**, and allocation declines remain zero. The differential
moves to **260 participating, 251 agreeing, 9 emulator-limited, and 0 disagreeing**. `DIFF58` agrees
in both modes; both `DIFF08` executions stop only because the test executor does not yet implement DOS
device-information call `AX=4400h`. (The executor has since gained that call and the other DOS file services; see
the differential-execution section below.)

### Segmented raw-memory comparison - DS globals and SS locals

Whole `TYPE`/`UNION` equality now crosses the x86-16 runtime ABI without flattening a segmented
address to an offset. Selection derives DS for module/static objects and SS for frame objects, then
passes the left address in `DX:SI`, the right in `BX:DI`, and the byte count in CX. The separately
trimmable `rt_memcmp` kernel installs DS/ES, scans unsigned bytes with `REPE CMPSB`, restores both
segment registers, and returns -1/0/1 in AX; the bridge sign-extends that word to the IR's i32 result.

Focused tests cover equal and unequal records, module globals, stack locals, and both optimization
modes against the direct emitter. `DIFF10` becomes a complete module body: selection/routing moves
**227 → 228 of 240**, ownership moves **129 → 130 of 142**, and allocation declines remain zero. The
differential moves to **262 participating, 253 agreeing, 9 emulator-limited, and 0 disagreeing**.

### Segmented raw-memory copy/fill - exact tails and static storage

Whole-record assignment and static-array `ERASE` now cross the same segmented-pointer ABI through
LLVM's `memcpy` and `memset` intrinsics. Selection derives DS for module/static objects and SS for
frame objects. The separately trimmable `rt_memcpy` kernel consumes source `DX:SI`, destination
`BX:DI`, and byte count CX; `rt_memset` consumes destination `BX:DI`, fill byte AL, and byte count CX.
Both use byte-string instructions so a seven-byte UDT tail is copied exactly, and both restore every
segment register they change. A nonconstant LLVM volatility flag remains an honest selection decline.

Focused optimized/unoptimized tests cover odd-sized UDT copies and static-array zero fill. `DIFF23`
and `DIFF74` become complete module bodies: selection/routing moves **228 → 230 of 240**, ownership
moves **130 → 132 of 142**, and allocation declines remain zero. The differential moves to
**266 participating, 256 agreeing, 10 emulator-limited, and 0 disagreeing**; one new execution reaches
an existing direct-emitter test-CPU opcode limitation rather than being credited as agreement.

### The IR's own DATA pool and read cursor - two pools, never both live

`DATA`/`READ`/`RESTORE` lower to a length-prefixed blob (`.data`) and a read cursor
(`.data_cursor`), and the back end now lays both down itself as `ir_datapool` / `ir_dataptr`. They sit
*beside* the direct emitter's `rt_datapool` / `rt_dataptr` rather than replacing them, because the two
cursors do not mean the same thing: the IR's is a blob-relative **index**, the direct emitter's an
**absolute pointer**, and one cell cannot be both. `CodeGenerator.BackendOwnsData` is what makes two
pools safe - it refuses the whole arrangement when any procedure the direct emitter still compiles
also reads `DATA`, so no program can ever advance one cursor and consult the other. A `READ` of a
string item calls `rt_str_from_fixed` rather than `rt_str_const`: same routine underneath, but a
`DATA` item is *n* bytes at an offset into the pool where a constant is a whole pooled literal named
by its global, and only the second can be reached by naming one.

`DATAREAD` becomes a complete module body, and the differential still reports zero disagreements.

Getting there needed a load-forwarding fix that had nothing to do with `DATA` and everything to do
with when the assembler's bytes become true. `MOV WORD PTR [BP-88],OFFSET ir_datapool+21` is emitted
with a **zero placeholder** and the address written in when the label resolves, so
`FrameCellImmediate` - which reads the immediate straight out of the buffer - answered 0 for a cell
that was going to hold an address, and the reload was rewritten to `MOV SI,0`. It cost `DATAREAD` a
garbage string at `-O1` and nothing at all at `-O0`, the pass being off there; the pool bytes, the IR,
and every individual instruction all looked correct throughout. Any `MOV WORD PTR [BP+d],<label>`
followed by a reload had the same defect waiting - `DATA` is only the first construct to emit that
shape - and the pass now declines any store whose bytes a pending fixup will overwrite.

### QUAD storage, FIX/BCD, inline-asm exports and fixed-string LSET/RSET

Four independent declines, each holding one program, and two shared cells they uncovered. The census
moves to **156/164 programs lowered**, **254/256 functions selected and routed**, **154/156 module
bodies owned**, and the corpus differential to **302 participating, 289 agreeing, 13
emulator-limited, 0 disagreeing**.

- **`LSET`/`RSET` into a fixed-length string.** Both were lowered for a FIELD variable, where they
  justify a value inside the length the target already has. A `STRING * n` has no handle to justify
  inside: the bytes are the variable and the width is declared, so `LSET` is exactly the padded store
  an assignment already makes and `RSET` the same store against the far edge (`rt_storefixed_r`,
  which the DOS runtime already had and the ABI table did not).
- **A non-constant QUAD reaching the 64-bit printer.** A 64-bit integer has no register form here, so
  the selector now gives one a frame cell of its own and copies it with `FILD qword` / `FISTP qword`.
  The matching STORE had to land in the same step: without it a QUAD literal store went out through a
  386 operand-size prefix carrying half the value.
- **FIX (`@`) and BCD (`@@`).** Two types, not one. BCD is an `f80` cell whose bits are the value;
  FIX is a scaled `i64` whose scale lives in `pbvFixDigits`, a runtime cell - so the conversions are
  calls to `rt_fixdn` / `rt_fixup` and never a folded divide. No new `IrCastOp` was needed: the type
  map plus `Coerce` plus two ABI rows carry it.
- **Inline asm naming a runtime export.** `CALL GetStrLoc` was the one unbound name in `DIFF20`'s
  documented-ABI block - the string handle beside it already bound. An export is code, so it carries
  no cell and the machine emitter resolves it to the runtime's label.

The two cells the differential caught on the way, both pre-existing and both invisible until the
programs that read them routed: `ERL` was never recorded at a numeric line label, and every PB
internal variable (`pbvFixDigits`, `pbvScrnCols`, …) was given a private frame slot instead of the
runtime cell it names.

### Shared alias and loop dependence analyses

**Shared alias analysis and bounded affine loop dependence analysis.**

`Ir/Analysis/IrAliasAnalysis.cs` answers over `(pointer, access type)` pairs rather than over
pointers, which is the whole point: two two-byte accesses at offsets zero and one overlap although
their start addresses differ, and the pointer-only tests each memory pass used to carry said they
were unrelated. It decomposes an address into a root plus a constant byte displacement, treats two
independently allocated stack objects or two distinct globals as different objects, and answers
`MayAlias` for everything else - BYREF arguments, loaded pointers, casts, explicit far pointers,
dynamic offsets. The provenance model is deliberately that small: it recognizes only facts the IR
itself guarantees. `RedundantMemory`, `DeadStoreElim` and the data-layout transforms now all ask it,
and `CompletelyOverwrites` is what lets dead-store elimination drop a store the next one fully covers
rather than only one it starts at the same address as.

The [O0172](optimizations/O0172-loop-dependence-analysis.md) analysis recognizes wrap-free affine
byte addresses, and solves bounded single-index equations for equal or unequal strides using exact
integer arithmetic. It also reports feasible direction vectors for rectangular counted nests,
using interval and GCD disproval and bounded exact search. Both APIs preserve the completeness
boundary: the absence of an edge is evidence of independence only when the query is complete.
Single-loop consumers include prefix-scan formation, hosted parallel loop versioning and data-layout
transforms. The nested query provides the shared legality infrastructure for future loop
restructuring; the individual transformations retain their own additional legality conditions.
See O0172 for supported domains and the differential and exhaustive-enumeration verification.

### Pure forwarding blocks come out of the CFG

**Done.** `SimplifyCfg.EliminateForwardingBlocks` deletes a block that holds only phis and an
unconditional branch: incoming edges are retargeted at the successor and the successor's phis are
expanded to the predecessor-specific values that used to flow through the bridge. It refuses
everything that would need a value materialized on a critical edge, an instruction cloned, or a loop
header rewritten - an address-taken block, the entry, a predecessor that is also the successor, a
switch or indirect predecessor edge, a predecessor that already reaches the successor, or a bridge phi
with any user that is not a phi in the successor.

Two orderings are load-bearing, and each was found by breaking something:

- **it runs before trivial-phi removal.** Collapsing a successor phi first can leave the bridge phi
  used by a non-phi, which trips this pass's own live-bridge guard - and then the empty block is
  stranded in the graph for good.
- **a bridge carrying no phi is left alone.** That is just an empty block, and it is the
  single-predecessor merge's job. Folding it away here rewrites edges the loop passes still depend
  on: an empty preheader or unroll stub that disappears leaves a header phi the next unswitch or
  unroll clone cannot remap, and what comes out is a binary whose operand is itself. The selector then
  refuses the function, which cost two corpus programs.

### O0320-O0329: the data layout itself becomes an IR decision

**Done for private storage - and three of the ten never run in production.**
`Ir/Passes/DataLayoutTransforms.cs` is ten passes over one core: `ArrayOfStructsToStructOfArrays`
(O0320), `FieldReordering` (O0321), `HotColdFieldSplitting` (O0322), `StructurePackingByRange`
(O0323), `PointerCompression` (O0324), `ArrayPaddingAlignment` (O0325), `CacheConflictPadding`
(O0326), `DataTransposition` (O0327), `TemporaryArrayFusion` (O0328), `ArrayContraction` (O0329).

They are registered at the FRONT of `IrPassManager.Standard`, right after `mem2reg` and before
`unroll`, and the order inside that block is the argument for it: these passes need the explicit
memory graph and the ORIGINAL counted-loop shape, the aggregate rewrites have to run before AoS→SoA
destroys record identity, and unrolling afterwards is what folds the addresses they produced. Every
one declines escaped or opaque storage rather than speculating about aliasing, which is why they are
confined to private fixed-size storage and say nothing about a `DIM SHARED` array.

Three of them need facts target-neutral IR does not have - pointer storage width, vector width, cache
geometry - and take them from an `IrDataLayoutTarget`. **No production caller supplies one.**
`CodeGenerator.Backend.cs` calls `IrPassManager.Standard(this.OptimizeSpeed)` and leaves the parameter
null, so `ptrcompress`, `arraypad` and `cachepad` never register on the routed x86-16 path and are
reached only by explicit-target tests. O0324 also covers exact private packed pointer fields, with
bounds and region-dominance proofs; it does not change the source-level far-pointer ABI. Declining rather than guessing a target is the right
default - a layout pass that assumes the wrong pointer width miscompiles silently - but O0324/O0325/
O0326 are implemented and unreached, not implemented and running.

### O0330-O0339: idioms the middle end can now name

**Done, and every one of them is deliberately partial.** Each pass takes a narrow shape it can prove
and leaves the general case to a later layer, which is the same trade the string passes made:

- **O0330 library-call recognition** - `LibraryCallRecognition`, a SPEED-only module pass. A canonical
  counted byte fill or copy loop becomes `llvm.memset` / `llvm.memcpy`. The matcher is narrower than a
  general loop-idiom pass on purpose: one byte per iteration, unit positive stride, no other effects,
  and `memcpy` only when distinct storage objects prove the two sides cannot overlap.
- **O0331 bitset substitution** - `BitsetSubstitution`, a module pass at every optimization level. A
  non-escaping zero-initialized global INTEGER Boolean array is packed to one bit per element, and the
  proof is strict: every access a direct element GEP, every stored value exactly 0 or -1.
- **O0332 lookup-table generation** and **O0333 lookup-table elimination** - `LookupTableGeneration`
  (SPEED-only) evaluates a sufficiently expensive pure one-byte function over all 256 inputs and turns
  its call sites into indexed loads; `LookupTableElimination` runs the other way at every level,
  deleting a 256-byte read-only table whose every entry follows a formula never dearer than the load
  it replaces - constant, identity, XOR-mask or add-constant. The pair is not a contradiction: one
  mints a table where the body is expensive, the other removes one whose body turns out not to be.
  Float tables wait for an evaluator with the runtime's exact FP semantics.
- **O0334 binary-search recognition** and **O0335 perfect-hash dispatch** - one pass,
  `StaticSearchRecognition` (SPEED-only). A counted linear search over a read-only constant integer
  table becomes a balanced binary-search CFG when the table is strictly sorted and unique, and an
  `IrSwitch` otherwise - which reaches the target's existing perfect-hash dispatch selection for free.
  The switch default is the mandatory verification/failure path, so no key is ever assumed present.
- **O0336 FSM compilation** stays partial with no pass of its own: single-value classification chains
  fall out of the same `IrSwitch` recovery, while table-driven and multi-state machines remain planned.
- **O0337 polynomial evaluation** - `PolynomialEvaluation`. One-variable INTEGER polynomials go to
  Horner form where that removes multiplications. Floating point is excluded, not forgotten:
  reassociation changes the rounding and the IR has no fast-math contract to authorize it. It is
  placed after `reassociate` so it sees the canonical expression, and early enough that GVN and DCE
  collect the now-dead literal power tree.
- **O0338 reciprocal sequence reuse** - `ReciprocalSequenceReuse`, after LICM so an invariant divisor
  has already been hoisted where the repeated divisions are visible together. Only an EXACT
  power-of-two constant divisor is taken, because `x / d` and `x * (1/d)` need not round identically
  for anything else, and general reuse needs the same fast-math contract O0337 is waiting for.

**O0339 memory-routine specialization is the one that is not in the pipeline at all**, and that is a
decision rather than an oversight. `MemoryRoutineSpecialization` runs in the LATE BACKEND stage, from
`CodeGenerator.Backend.cs`, after the last middle-end sweep and beside `SwitchFormation`, for the same
reason: it wants the FINAL shape. Expanding a tiny `memcpy` into byte loads and stores hides the
aggregate behind it from `AggregateBlockScalarization` / `ScalarReplaceAggregates`, which would
otherwise prove the record's byte partition and delete the copy AND its storage outright - a strictly
better answer than open-coding it. Run it in the standard pipeline and it wins the race against the
transform that would have made it unnecessary. Once the optimizer has had every chance at the copy,
whatever is left is a real transfer worth specializing. Its threshold stops at four bytes, which
covers the motivating two-word record copy without stealing 7- and 8-byte transfers from the
target-specific REP/MOVSD cost policy, and it declines volatile transfers and far pointers.

### O0354-O0359: saturation and verification in the IR, four passes below it

**Done.** Two of the six are IR passes in `IrPassManager.Standard`; four are machine-level and could
never have been anything else.

`EqualitySaturation` (O0354) is the one that is not another sequential canonicalizer. Instead of
committing to the first matching rewrite, it keeps the whole local equivalence class of a pure integer
expression tree alive under a hard budget - 256 candidates, 8 rounds - and extracts the cheapest
result, replacing a root only when the winner is strictly cheaper. Shared subexpressions are leaves in
its cost model, so it never assumes an instruction can disappear while another user still needs it.
`VerifiedArithmeticLowering` (O0359) strength-reduces 16-bit constant multiplies and signed
power-of-two divides and remainders only after the candidate formula has been checked over the
COMPLETE 16-bit input domain. The verifier is part of the compiler, not of a design document: adding a
clever formula without proving every input simply leaves the candidate unavailable.

Below selection, `MachineScheduler` now runs `MachineCombiner` (O0356) and `SuperoptimizedPeepholes`
(O0355) before it schedules, and `MachineEmitter` runs `PostRegisterAllocationPeepholes` (O0357),
`LateLoadStoreOptimization` (O0358) and then O0357 again, because forwarding a spill slot leaves
self-copies the first sweep could not have seen. `SuperoptimizedPeepholes` searches a tiny x86-16
instruction vocabulary once at startup, proves each candidate over all 65,536 word inputs and keeps
only strictly cheaper replacements, so the hot path is a table lookup and no SMT solver becomes a
compiler dependency; it applies a replacement only where the flag difference is unobservable.

What makes those four safe is `MachineOptimizationState`, and it is worth naming. The optimizer-on
decision reaches the late pipeline through a `ConditionalWeakTable` marker attached by `Peephole.Run`,
which the selector invokes only for optimized selections - rather than by baking a code-generation
policy bit into `MFunction`. The same marker records the function's stack-slot count AT SELECTION, so
O0358 knows exactly which slots were appended by allocation and spilling and can confine itself to
that compiler-private region instead of guessing from size. Selector-owned frame cells are outside the
pass entirely, and no fact it learns crosses a block boundary, a call, inline assembly or an unknown
memory write.

### O0070: frame elision proved twice, once on each side of the ABI

**Done for parameterless frame-free procedures.** `Ir/Passes/FrameElision.IsCandidate` is the
middle-end half and is a pure eligibility question: after scalar replacement and mem2reg, a function
with no surviving `IrAlloca` owns no fixed local stack storage. Calls do not invalidate that - they
move SP while they execute but leave nothing persistent in THIS function's frame - and a function with
an error handler or inline asm is refused outright. That is all it claims, and claiming no more is
what keeps it target-neutral: it says nothing about the ABI and nothing about spills, because an SSA
IR that knew about `[BP+disp]` would have an x86 addressing mode baked into it.

`CodeGenerator.Backend.cs` gates the answer on `this.Optimize` and hands it to `MachineEmitter` as
`allowFrameElision`, and `MachineEmitter.CanElideFrame` re-checks the FINAL machine function before
acting: no parameters, no parameter bytes, no stack slots at all after allocation and spilling, no
`InlineAsm`, and no operand that is a `StackSlot` or a `ParamCell`. Only then are the `PUSH BP` /
`MOV BP,SP` omitted. Keeping the two proofs apart is the design; collapsing them into one would put
the ABI into the IR or the SSA reasoning into the emitter.

The consequence is that this only ever fires on a leaf-shaped, argument-free procedure today. A
routed procedure WITH stack parameters still needs BP to address them, because the emitter's argument
loads and frame cells are written against it, and a frame-pointer-free addressing mode off SP is a
separate piece of work.

### Wider integers and SIMD as IR operations - partial

The IR already has signed and unsigned 64/128/256/512-bit integer types. Fixed 64/128/256/512-bit
vector shapes and full-width integer constants now have a representation in the IR and unit format.
LLVM emission retains these types; portable legalization can lower memory-backed arithmetic to word
helpers or scalar lanes, and the DOS target can select its existing packed word kernels when available.
Unsigned 32-bit divide/remainder and a target-parameterized selector already exist.

Still open: general 64-bit machine values on x86-16, first-class wide source lowering, extended
calling conventions and phi legalization, and execution coverage across scalar and SIMD targets.
See [IR.md](IR.md) for the extended type contract.

### Facts about strings and arrays, not only numbers - implemented (#611)

The string/array counterpart of the O0016 integer facts lives beside `IrRangeAnalysis`
in `IrAnalyses.Strings` and `IrAnalyses.Arrays`. Consumers share the proof rather than
reconstructing string or array semantics at every use.

**Must — string facts.** Given a pooled literal, a bounded SPACE$/STRING$ count, CHR$, a
concatenation, a substring or alternative SSA definitions, when the handle is observed, then the
analysis supplies an inclusive length interval, emptiness/non-emptiness, common prefix/suffix and
known individual byte positions. Bytes are raw Latin-1 code units, not decoded Unicode text.
The interior map and recursive proof budgets are bounded; exhausting either loses precision.

**Must — memory and guards.** Given a borrowed LEN and a dominated observation of the same handle
(or the same stable cell), when the memory version is unchanged, then the integer range domain's
branch facts refine the length. A different memory version or an escaping/consuming use invalidates
the proof. MID$ assignment preserves length and establishes bytes only where the write is guaranteed
to fit and the replacement bytes are known. The current portable and DOS kernels clip writes rather
than guaranteeing that an invalid range traps; success alone does not establish a minimum length.
Functions with inline assembly or error handlers are excluded.

**Must — array facts.** Given fixed storage, a lowered DIM/REDIM descriptor or an element load,
when its reaching definition is proven, then physical bounds, source lower/extent bounds and
integer element facts are available. Fresh zeroing allocations and a covering nonvolatile zero
memset establish zero; nonzeroing allocations, partial writes and opaque calls do not. MemorySSA
joins constant element ranges across alternatives and rejects unknown paths and exhausted budgets.
A known allocator may be crossed for a non-escaping private stack descriptor, never for a shared
descriptor or arbitrary external call. A REDIM uses the new descriptor definition, not the original
declaration; the lowered source bounds, not the physical zero-based offset, govern Error 9.

**Should — spend the facts.** `IrRangeAnalysis` consumes the definition-only string domain and
array facts, so existing integer comparison/check folding removes proven Error 5/9 paths and
emptiness branches. The refined string domain in turn uses solved ranges and MemorySSA, avoiding an
analysis dependency cycle. `StringConstantFold` folds LEN, ASC, LEFT$/RIGHT$/MID$, comparisons and
INSTR when enough bytes/length information is available. It keeps runtime producers and releases
consumed handles at the observation. O0302's existing short/Horspool search specializes a computed
needle whose entire byte vector is known, without introducing another ABI entry.

**Could / Won't.** Array ordering, symbolic relations between different elements, arbitrary
interprocedural handle/descriptor identity, and general fixed-length compare/copy kernels are
precision/profitability extensions, not assumptions of this domain. Unknown values fall back to
the existing runtime/checks. ASC of an empty string and INSTR with an empty needle are deliberately
not folded because the native and flat runtime answers differ. No new runtime representation,
third-party dependencies or imported implementation code.

Regression scenarios are in
[`StringAndArrayFactTests`](../PowerBasic.Compiler.Tests/Ir/StringAndArrayFactTests.cs):
literal/fill observations, clipped edits, common and isolated bytes across SSA alternatives,
guarded and clobbered loads, search specialization, REDIM descriptor versions, reaching stores,
memory joins, allocation zeroing and static ERASE. Design reference:
[LLVM MemorySSA](https://llvm.org/docs/MemorySSA.html); language behavior is grounded in the
repository's lowering, runtime ABI and DOS/portable/C implementations.

### Porting the optimization catalogue to the IR — the real denominator

"Port the 421 optimizations to the IR" needs a denominator before it means anything, and 421 is the
wrong one. Every document in `docs/optimizations/` carries a **Stage**, and most of them say
*Emitter*, *Assembler*, *Register allocation*, *Layout*, *Linker* or *Scheduler*. Those are not IR
work by any reading — they are decisions about which instruction, which register, which encoding,
which address. The retargetable path needs its **own** versions in its own back end; it cannot
inherit them.

Measured by `OptimizationPortingLedgerTests`, which reads the Stage of every document:

| | |
|---|---|
| documented optimizations with a Stage | 421 |
| machine-level (not IR work at all) | **292** |
| portable to the IR | **129** |
| …already expressed on the IR | 21 |
| …still to port | **108**, of which **25** now carry an `IR` row |

So the target is 108, not 421 — and the bulk of it is still one category, *Mid-end* (52). The ledger
is a test with floors, so the portable share cannot shrink by reclassification instead of movement.

A ported optimization records an **IR** row in its own document, which is what the ledger counts.
`Stage` says where an optimization was *first* written and never changes; the `IR` row says where it
*also* lives now, and only grows. **41** documents now carry one — more than the 25 above, because
sixteen optimizations whose Stage is machine-level (constant folding, CSE, inlining, unrolling, LICM,
the O0320-O0327 layout family, O0350/O0352/O0353) grew an IR expression as well; the Stage field
records where they were born, not where they now also live.

Ported so far:

- **O0001 constant folding** — `Sccp` + `InstCombine` + `IrConstFold`.
- **O0002 dead-code elimination** — `Dce` + `DeadStoreElim`.
- **O0003 common subexpression elimination** — `Gvn`, and *global* where the emitter's is
  block-local: a subexpression shared across two blocks is still computed once.
- **O0006 inlining** — `Ir/Passes/Inliner.cs`, run by `IrMiddleEndPipeline.RunNativeModule` and followed by
  another full pass sweep: the point of inlining is not the call overhead but that the callee body
  becomes visible to the caller's optimizer, and nothing sees it until the passes run again.
- **O0007 loop unrolling** — `Ir/Passes/LoopUnroll.cs`, in the standard pipeline.
- **O0018 interprocedural constant propagation** and **O0159 return-value propagation** —
  `Ir/Passes/IpConstantProp.cs`, the two directions of the same fixpoint. In: a parameter every
  visible call passes the same literal for *is* that literal. Out: a function whose every `ret`
  returns the same constant hands that constant to its call sites. Both stand on `IsFullyVisible`,
  which declines `main` and any function whose address appears anywhere but a callee operand —
  because "every call site passes 1" is a statement about the *visible* calls, and is worthless if
  the module cannot enumerate them all. Registered with the new `AddModulePass`, so `RunOnModule`
  runs the function pipeline, then the interprocedural pass, then the function pipeline again.
- **O0027 copy propagation** — falls out of SSA: mem2reg leaves no copies to propagate.
- **O0028 loop-invariant code motion** — `Ir/Passes/Licm.cs`.
- **O0061 reassociation** — `Ir/Passes/Reassociate.cs`. The direct tier already merged adjacent
  constants; what it could not do, and this does, is order the *variable* leaves by a stable id, so
  `x+y+1` and `1+y+x` become the same tree and GVN numbers them as one value. Integer `+ * AND OR
  XOR` only: reassociating floating point changes the answer, which is why that is a separate,
  opt-in optimization and not this one.
- **O0097 repeated comparison elimination** — `Gvn` keys `IrCmp` by predicate and operands under
  dominator scoping, so a comparison recomputed where the first one dominates is reused.
- **O0132 whole-loop compile-time evaluation** — nobody wrote a pass for it; it falls out of
  unrolling composing with the constant propagation and dead-code elimination already there.
  `FOR i = 1 TO 5 / s = s + i / NEXT / PRINT s` becomes `PRINT 15`.
- **O0182 small local array scalar replacement** — `Ir/Passes/ScalarReplaceArrays.cs`. A tiny
  non-escaping array indexed only by constants is N variables wearing one name; split, mem2reg
  promotes each element into SSA and the rest of the pipeline can see through it. It sits *after*
  SCCP, because a subscript is not constant in the raw lowering — it is `index * sizeof(element)`
  with the index still an expression.
- **O0165 read-only global propagation** — `Ir/Passes/ReadOnlyGlobals.cs`. A module-level variable
  nothing ever writes reads as ZERO, which is what PB guarantees an uninitialized variable holds. It
  sounds like it would never fire, and it fires because DOS-era BASIC uses `DIM SHARED` where a
  modern program would use `CONST`.
- **O0022 dead procedure elimination** and **O0023 dead global elimination** — `Ir/Passes/GlobalDce.cs`,
  on the `--emit-c` / `--emit-llvm` path. On the native build `RunNativeModule` runs it for
  procedures only (`removeGlobals: false`, because DOS data is laid out from the bound program), and
  only when `IrModule.OwnsProcedureAbi` says the module sees every caller. It was once kept out of the
  hybrid x86 pipeline, where the IR module was not the whole program; with routing mandatory it is.
- **O0278 global variable localization** — `Ir/Passes/LocalizeGlobals.cs`. A scalar global whose only
  user is one function becomes an alloca there. "Only one user" is NOT the whole condition: a global
  keeps its value between calls and a local does not, so it also requires a store in the entry block
  with no load before it, which makes the incoming value unobservable.
- **O0111 redundant induction-variable elimination** — `Ir/Passes/PhiCongruence.cs`. Two loop-carried
  values advancing in lockstep are one value written twice. It has to start OPTIMISTICALLY, because a
  loop phi's latch value is derived from the phi itself and a pessimistic proof of that cycle is
  circular - which is also why GVN skips phis entirely and leaves these untouched.
- **O0161 function summaries** — `Ir/Passes/FunctionSummaries.cs`. Memory effects propagate
  monotonically through the direct-call graph, including recursive cycles. A separate positive
  normal-return proof requires an acyclic returning CFG and proven returning callees; purity alone
  never justifies removing a call. `dead-pure-calls` uses that proof and preserves NOINLINE barriers,
  including through wrappers. `RedundantMemory` uses the cached module summary to retain ordinary
  memory facts across proven non-writing, discardable internal calls. Pointer-parameter effects and
  escape use conservative local facts; matching literal integer returns are recorded. More precise
  capture and termination proofs are tracked by O0260/O0261.
  The checked external contracts in `IrEffects` still govern GVN and LICM: for example,
  `rt_str_len` consumes its handle and must not be treated as an ordinary pure read.
- **O0225 SSA construction** — `Ir/IrDominators.cs` + `Ir/Passes/Mem2Reg.cs`, the same Cytron
  construction the retired direct tier had.
- **O0185 CSE past a merge**, **O0186 CSE into a loop preheader** and **O0188 CSE of an IF
  condition** — no pass of their own either. All three were the direct tier PROVING, by walking the
  writes, that nothing between the two computations disturbed an input; in SSA that proof is the
  dominance relation `Gvn` already keys on, so the three shapes are one rule.
- **O0012 float demotion** — `Ir/Passes/FloatDemotion.cs`, the FOR-counter case, after `Mem2Reg` has
  made the counter a phi. It is sound only where the counter is BOUNDED: integer arithmetic wraps
  where the float form the lowering emitted does not.
- **O0114 loop unswitching** — `Ir/Passes/LoopUnswitch.cs`, and its placement after `Licm` is the
  composition, not a detail: a condition defined inside the loop cannot be specialized by cloning,
  because each clone gets its own copy of it.
- **O0134 recurrence shortening** — `Ir/Passes/RecurrenceClosedForm.cs`, the closed-form half only,
  for a constant step: an accumulator whose only work is adding a constant is `start + step * trips`.
  The general recurrence is not covered.
- **O0407 dead loop elimination** — `Ir/Passes/DeadLoopElimination.cs`, SPEED-only and immediately
  after `closed-form`, which is what empties the loop it then deletes. It is off under the ordinary
  objective because an empty loop may be an intentional delay loop.
- **O0350 overflow-check coalescing**, **O0351 pointer-check elimination**, **O0352 conversion range-
  check elimination** and **O0353 string capacity hoisting** — `OverflowCheckCoalescing`,
  `PointerCheckElim`, `ConversionRangeCheckElim` and `StringCapacityHoisting`. The ordering carries
  the reasoning: O0350 runs after the proofs that can delete individual Error 6 checks outright, so
  only genuinely consecutive guards are left to coalesce, and it refuses to speculate a side effect
  across one. O0351 shares the dominator-scoped edge facts with `CorrelatedValueProp` but counts only
  explicit pointer-null tests, because dereferencing address zero is not a fault on PB's DOS memory
  model. O0352 is the NaN-aware adjunct to the integer lattice and takes only floats whose provenance
  proves they are ordinary numbers. O0353 consumes the exact-trip append shape `strappend` produces
  immediately above it.
- **O0320-O0329** — the data-layout family, one section of its own above; all ten carry an `IR` row,
  including the three the routed path never registers.

Not yet ported: **O0062's loop fusion**. The retired `OptLoopFusion` pre-pass merged two adjacent
loops with the same trip count; it was deleted with the syntax-level optimizer and has no IR pass
yet, so O0062 is partial until one exists.

One piece of bookkeeping is outstanding and is recorded rather than quietly fixed: **O0330-O0339,
O0354 and O0359 are implemented on the IR** — the sections above name the passes and where they run —
**but their documents do not carry an `IR` row yet**, so the ledger does not count them and reports 41
where a dozen more have landed. The row is the ratchet the whole measurement rests on; the count is
wrong in the safe direction, but it is wrong.

O0132 is the argument for the whole exercise: a ported optimization that *enables* another without
further work is the compounding the retargetable path was supposed to get.

The porting also pays back the other way, which was not expected. Interprocedural propagation made
three corpus functions **stop** being selectable — it turned a parameter into a literal, and a
`select` with a constant condition reached the back end with an immediate where a register was
required. `InstCombine` had no `select` rule at all. Adding one (`select true, a, b → a`, and a
select whose arms match) recovered those three and 16 more: functions routed went 93 → 109. A gap
that had been sitting in the peephole tier since it was written was only visible once something
upstream started producing the shape that hits it.

The runtime traps and the error handler are **done**. `$ERROR BOUNDS / OVERFLOW / NUMERIC ON` now emit
their checks rather than merely accepting the metastatement, over dynamic arrays as well as static
ones; `ON ERROR` / `RESUME` / `ERROR n` / `ERRCLEAR` lower, along with the `ERR` / `ERL` / `ERADR`
cells a handler reads. See [IR.md](IR.md) for how a construct whose control flow no CFG can express is
kept sound - `IrBlockAddress` names the handler and `IrFunction.HasErrorHandler` takes the whole
function out of the optimizer, the same trade the direct emitter makes with `_trackResume`.

Ranked by the census at the time, what stood between that and full coverage. The list predates
mandatory routing and is kept as a record; every procedure body now routes or fails to compile, and
a procedure that arms a handler preserves its caller's through
`Backend/ProcedureErrorHandlerPreservation`.

1. **A PROCEDURE that arms a handler is still not routed** (the module body now is). The direct path
   saves the caller's handler triple on entry and restores it on every exit; the routed prologue has
   no equivalent, and routing without it would lose the caller's handler silently.
2. A tail of statements: `LSET` / `RSET`, `DIM AT`, `HEX$` with a digit count, `PRINT USING` /
   `LPRINT`, `FIELD`, `CHAIN`, and the `$COMPILE` / `$IF` / `$LINK` / `$STRING`
2. A tail of statements: `LSET` / `RSET` (`DIM … AT` and the memory-model classes `HUGE` /
   `VIRTUAL` / `EMS` / `XMS` came off this list - see the far-pointer notes in
   [X86-BACKEND.md](X86-BACKEND.md) and [BACKENDS.md](BACKENDS.md)), `HEX$` with a digit count, `PRINT USING` /
   `LPRINT`, `CODEPTR32`, `FIELD`, `CHAIN`, and the `$COMPILE` / `$IF` / `$LINK` / `$STRING`
   metastatements. `ARRAY SORT` / `ARRAY SCAN` came off this list: the parameter block is a set of
   stores to NAMED runtime cells, which the IR addresses directly, and only the array DESCRIPTOR
   needed a routine - it opens with a segment, and a segment register is not a value the IR can name
   (`rt_arr_desc`, DosRuntime.ArrayDesc). A string array routes too: reading or writing one of its
   elements is an element-indexed GEP, which the selector declined wherever it appeared until it
   learned to scale the index by the target's own pointer width (X86-BACKEND.md).
2. A tail of statements: `ArraySortStmt`, `PUT$`, `DIM AT`, `ERASE` of a static array, `HEX$` with a
   digit count, and the `$COMPILE` / `$IF` / `$LINK` / `$STRING`
2. A tail of statements: `ArraySortStmt`, `PUT$`, `IrFarPtr` (a `DIM … AT` element), `ERASE` of a static array, `HEX$` with a
   digit count, `CODEPTR32`, and the `$COMPILE` / `$IF` / `$LINK` / `$STRING`
   metastatements. `PRINT USING` and `LPRINT` now lower runtime masks as well as literals. `VARPTR` and `CODEPTR32` came off this
   list: an address is `ptrtoint` of the address `VARPTR32` already forms, and a LABEL's address is
   the `IrBlockAddress` an `ON ERROR` handler is already named by, jumped through by a new
   `IrIndirectBr` whose target list keeps the CFG honest about where a computed jump can land
   (X86-BACKEND.md). `CODEPTR32` of a PROCEDURE still declines: the direct emitter answers it with a
   far entry THUNK it synthesizes, and the IR has nothing of the kind to point at.
3. **Register allocation no longer loses selected functions:** all 192 selected functions route.
   Direct memory spills, address rematerialization, multi-definition/RMW live-range splitting and
   per-use argument reloads cover every allocation shape currently present in the corpus.
4. The largest remaining selection declines are runtime routines with no entry in the ABI table, a 32-bit
   compare used as a value, and a float phi with no frame cell. The table grows one routine at a time
   and only after its emitter has been read - see [X86-BACKEND.md](X86-BACKEND.md). Several of the
   remaining ones need the bridge to grow first, not just an entry: `rt_str_val` answers on `ST(0)`
   and the table can only name a register result; `rt_str_len` answers in a word where the IR declares
   a LONG; `rt_str_hex` needs immediate presets (`CL` = bits per digit) rather than register moves.

### Differential execution without the vintage oracle - DONE

**Record from the two-path period.** With the direct emitter retired there is no second code
generator to compare against: both builds these fixtures make now go through the same back end, and
the reference is the golden battery itself, which holds the program's observable output to the
genuine compilers. What follows describes the harness as it was built.

The parity question the IR path had to answer was narrower than the one the golden battery answers.
Byte-identity with PBC 3.50 was the *direct* emitter's job - the IR path is a different code generator
and does not match those bytes. What it had to match was the direct emitter's **observable
behaviour**: the same program, compiled both ways, printing the same thing. And the direct emitter was
a sound reference for exactly that, because the golden battery held *it* to the genuine compiler.

`PowerBasic.Compiler.Tests/Exec/Cpu8086.cs` is that executor: a real-mode 8086 interpreter over the
emitted MZ image (loader, relocations, the single-segment model the runtime documents, and the INT
21h/10h subset the runtime calls). `BackendDifferentialTests` compiles a program both ways, runs both
images, and compares the captured output. It needs no DOSBox and no vintage toolchain.

The rule that makes it worth trusting is that it **fails loudly**: an unimplemented opcode, an
unhandled DOS call or a runaway program throws, and the test is skipped rather than passed. Its x87
model keeps integral values exact through `FILD`, integral arithmetic, comparison and `FISTP`; this is
required because the real extended format has a 64-bit significand and represents every signed QUAD.

**Non-integral fidelity (#613).** The corpus differential runs the executor in its exact mode. Every
non-integral x87 value is then an `Extended80`: `FLD`/`FST` of SINGLE, DOUBLE and EXT, add, subtract,
multiply, divide, square root, comparison, `FRNDINT` and the integer stores round as the control
word's rounding field says, and SINGLE/DOUBLE stores narrow from the full 64-bit significand, so a
difference that lives in the eleven extra fraction bits of an 8087 temporary is a difference the
comparison sees. Signed zeros are kept, including the integer shortcut's cases (`FCHS` of +0, a zero
product with a negative operand, `x - x` rounded downward, `FRNDINT` of a small negative value).
Transcendentals (`FSIN` … `FPATAN`, `F2XM1`, `FYL2X`, `FSCALE`, `FPREM`, the constant loads) run the
production software-x87 engine, so they are deterministic and keep every operand bit, but they are not
a model of a particular Intel microcode revision. MBF values are bytes the runtime converts through
these same instructions, so they inherit the same exactness. The 24- and 53-bit precision-control
settings are not modelled: arithmetic under either one stops the run rather than rounding at the wrong
width.

**DOS file services.** Create (3Ch), create-new (5Bh), open (3Dh, with its read/write/read-write
access code), close, read, write, seek, delete, rename, find-first/next, IOCTL device information,
directories and free space run against an in-memory disk, and the error codes are MS-DOS's: 2 file
not found, 3 path not found, 5 access denied (writing a read-only handle, reading a write-only one,
renaming onto an existing name), 6 invalid handle (closing, reading or writing one that is not open),
0Ch invalid access code, 1 invalid seek origin, 50h create-new onto an existing file.
`Cpu8086DosFileTests` and `Cpu8086X87SignedZeroTests` pin both halves.

What it already proves, on programs it can run end to end: routed and directly-emitted code agree on
integer arithmetic, a constant divide, control flow through a loop and a merge, a value spilled across
a call, a SHARED global written by one path and read by the other, and a whole module body the back
end owns.

`BackendCorpusDifferentialTests` runs the same comparison over the **whole battery**, optimized and
unoptimized. The current run has 588 programs in which the back end participates: all 588 run both ways
and agree, 0 cannot be compared, and 0 disagree; `DIFF08` and every other file-writing program is
among the agreeing ones. No participating compilation throws. The outcomes stay separate deliberately: "not
compared" is never counted as agreement, because collapsing them is how a coverage number starts
lying. Any disagreement fails the build.

Getting the last one took two fixes, both real. `L& = A2% * B2%` with both operands 32767 answered
1073676288 against the exact 1073676289: PowerBASIC's integral arithmetic is float-shaped in the IR,
and (a) `IntegerRecovery` refused a leaf narrower than the target, so a 16x16 multiply widening into a
LONG was never recovered, and (b) it ran only AFTER the optimizer, so constant folding had already
collapsed the product in an `f32` whose 24-bit mantissa cannot hold 2^30. Recovery now widens narrow
leaves and runs before the optimizer as well as after - which is what lets the folding happen in
integers, exactly as the direct emitter's 64-bit x87 temporary computes it.

Getting here needed the interpreter to be checked against the one path already known to be right
(`InterpreterSanityTests`, against the direct emitter). It failed that check at first - a subtraction
reaching the FPU came out negated - and the cause was the Intel encoding trap the manuals are famous
for: the `DC`/`DE` register forms **swap** `FSUB`/`FSUBR` and `FDIV`/`FDIVR` relative to `D8`, so
`DE /5` is `FSUBP` (ST(i) - ST(0)) while `D8 /4` is `FSUB` (ST(0) - ST(i)). Reading /5 as "reverse" in
both directions inverted the sign of every subtraction PowerBASIC's float-shaped integer arithmetic
put through the FPU. Three of the four "disagreements" the harness first reported were that bug, in
the harness rather than in either compiler - which is why the reference is checked before its verdicts
are believed.

**Superseded note.** `InterpreterSanityTests` checks the interpreter against the one path already
known to be right - the direct emitter, whose bytes the golden battery holds to PBC 3.50 - and two of
those checks fail: a subtraction of two VARIABLES comes out negated, while `PRINT x%` and every
constant-folded case are right. So the fault is in the interpreter's execution of the direct emitter's
two-operand subtract, and the three corpus disagreements it currently reports are the interpreter's,
not the back end's. The corpus fixture is therefore `[Explicit]` and the failing sanity cases carry the
diagnosis: a harness whose reference is wrong is worse than no harness. Finding that subtract is the
next step, and it is a bounded one.

It still earned its place on the first run by finding a real miscompilation that every static check had
missed: `sext i1 1 to i16` folded to **1** where BASIC's TRUE is **-1**, so every comparison the
optimizer could decide at compile time went out as 1 - on the native, C and LLVM back ends alike.

---
*Optimizations are owned by the separate optimizer instance; ABI/interop items
above are front-end/linker work for this instance unless noted.*
