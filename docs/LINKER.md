# External object/library linking (OMF) — design scope

## Goal

Let a compiled program call into **third-party object code** distributed as the
DOS-standard **Intel OMF** `.OBJ` files and `.LIB` archives — the format produced
by every period C compiler (Microsoft C, Borland C, Watcom), by MASM/TASM, and by
the BASIC compilers (QuickBASIC, PowerBASIC, BASIC PDS). Concretely:

- `$LINK "GRAPHX.LIB"` / `$LINK "MOUSE.OBJ"` pulls external modules into the image;
- `DECLARE FUNCTION Foo CDECL ALIAS "_Foo" (BYVAL x AS LONG) AS LONG` binds a BASIC
  call site to an external public symbol, with the calling convention spelled out.

This is the bridge to **3rd-party libraries**: C SDKs, hand-written asm, and
routines compiled against the QB/PB runtimes.

### Non-goals
- Optimizing *through* linked binary code. A linked module is opaque machine code,
  not IR — the optimizer cannot run SSA across it. The realistic link-time win is
  **dead-module elimination** (only pull library modules whose publics are actually
  referenced), which is selective extraction, not optimization of foreign code.
- Building a final *executable* from PB objects via a foreign toolchain end to end.
  A finished *program* is emitted as a DOS MZ image directly. OMF *objects* and `.LIB`
  archives are now produced — `OmfWriter` lowers a `PbuFile` to a `.OBJ` that genuine
  `LINK.EXE` consumes, `OmfLibraryWriter` archives them into a `.LIB` whose dictionary
  uses the **genuine OMF library hash** (`omflib_hash`, validated against a real MS C
  6.0 `SLIBCR.LIB`) so foreign linkers resolve PB symbols through it, and the CLI
  exposes both (`pbc --emit-obj`, `pbc lib build out.LIB`). What remains future work is
  the C startup/DGROUP contract a foreign linker needs to assemble those objects into
  the final image.

## Where we are today

`Emit/Linker.cs` already is a small linker, but only for **our own** unit format
(`PbuFile`/`PblFile`): it resolves `PbuImport`↔`PbuExport` by name+signature across
units and applies `PbuFixup`s (`ImportCall` = 16-bit near call, `ImportOffset` =
absolute offset) while concatenating each unit's code/data into the single real-mode
segment that `MzExeWriter` emits. There is **no OMF reader** — so no C/QB/PB `.LIB`
can be linked. The DECLARE surface we need mostly exists already: `CDECL`, `ALIAS`,
`BYVAL`/`BYREF`, and `SEG`/`ANY` are all parsed and honored for *our* calls.

## OMF in one screen

An OMF object module is a record stream; the records the linker must understand:

| Record | Purpose |
|--------|---------|
| `THEADR`/`LHEADR` | module name |
| `COMENT` | comments — **incl. the default-library directive** (link a runtime automatically) and the WKEXT/IMPDEF/LNAMES-style extensions |
| `LNAMES` | name pool (segment/class/group names) |
| `SEGDEF` | a segment: name, class, size, alignment, combine attribute |
| `GRPDEF` | a group of segments addressed off one base (e.g. `DGROUP`) |
| `PUBDEF` | **public** symbols this module exports (name → segment:offset) |
| `EXTDEF` | **external** symbols this module imports (resolved from other modules/libs) |
| `LEDATA`/`LIDATA` | the actual bytes (`LIDATA` = run-length *iterated* data — must be expanded) |
| `FIXUPP` | relocations: patch a location using a `FRAME` (seg/group/target) and a `TARGET` (segment/extdef + displacement), in `SEG`/`OFFSET`/`SEG:OFFSET`/`SELF-relative` flavors |
| `MODEND` | end of module, optional program entry point |

A `.LIB` is a concatenation of OMF modules plus a **dictionary** (hashed
`symbol → module offset` blocks) so the linker can pull *only* the modules that
satisfy unresolved externals.

## Architecture

```
.OBJ / .LIB  ──▶  OmfReader ──▶ OmfModule {segments, groups, publics, externals,
                                            data blocks, fixups}
                                      │
$LINK targets ─────────────────────▶ Linker (extended)
PBU/PBL units ─────────────────────▶  • build the public-symbol table (ours + OMF)
                                      • selective .LIB extraction (dictionary)
                                      • lay OMF segments into our segment/groups
                                      • resolve EXTDEF ↔ PUBDEF (+ DECLARE aliases)
                                      • apply OMF FIXUPP and our PbuFixup
                                      │
                                      ▼
                               MzExeWriter (unchanged)
```

`OmfReader` and an `OmfModule` model are new (`Emit/Omf/`). `Linker` gains a second
front end (OMF modules alongside PBU units) but keeps one back end: everything is
relocated into the image `MzExeWriter` already produces. A BASIC call site that the
binder resolved to an external OMF public emits the same call shape we already use
for `DECLARE`d externals; only the *resolution* and *relocation* are new.

## The hard part: memory model & ABI

Our target image is effectively **tiny**: one segment with `CS = DS = SS`. That
constrains what foreign code can be linked and is the crux of the whole feature.

- **Memory model.** Only objects built for a compatible model link cleanly. Tiny/
  small C (near code, near data in `DGROUP`) maps onto our single segment by
  relocating `_TEXT`/`_DATA`/`CONST`/`BSS` into it. Compact/large objects that use
  **far pointers** now link too **as long as the whole image fits 64 KiB**: since
  everything lives in one combined segment loaded at a single paragraph, a far
  reference's segment is simply that load segment, so `OmfToPbu` lowers a `Base16`
  (segment word) to an MZ relocation and a `Pointer32` (seg:off) to an offset half
  plus that relocation — fixup sites in a data segment included (`PbuFixup.InData`).
  Objects whose far segments do **not** fit next to the program get real per-segment
  layout — see [Multi-segment images](#multi-segment-images-beyond-64-kib) below.

### Multi-segment images (beyond 64 KiB)

The BASIC program, the runtime and every near foreign segment (`_TEXT`, DGROUP's
`_DATA`/`CONST`/`_BSS`) still share the one 64 KiB main segment. A foreign segment that its
compiler addresses through **its own frame** is kept apart instead: `OmfReader` now parses
`GRPDEF` and each FIXUPP's frame method/datum, and `OmfSegment.IsFar` marks an ungrouped
`FAR_DATA`/`FAR_BSS` segment or a medium/large-model code segment (`MODULE_TEXT`, as opposed to
`_TEXT`). `OmfToPbu` lowers such a segment to `PbuFile.FarSegments` and every fixup touching
one - its site, target or frame, or an external's segment word - to a frame-aware
`FarOffset`/`FarSegment` fixup (`PbuFarRef`: site section, target section or import, frame
section; in-memory only, never written to a PBU).

The `Linker` then decides once per link:

- **Everything fits 64 KiB** → the far segments are folded behind the data area. Every frame
  is the load segment, exactly the single-segment model above, and no image grows.
- **It does not** → the main segment is padded to its full 64 KiB in the file and each far
  segment gets its **own paragraph** from 1000h on (`LinkedImage.Far`/`FarSegments`). An
  offset is the target's linear address minus its FIXUPP frame's base (F0 SEGDEF, F4 location,
  F5 target, F2 the external's provider; F1 groups are the main segment); a segment word gets
  that frame's paragraph plus an MZ relocation, which `MzExeWriter` records in the relocation
  table relative to the 64 KiB window holding it (`seg = 1000h·n`). A far export resolves to
  its own frame, so another module's `CALL FAR`/`SEG` of it works across modules too.
- The startup's string and array heaps normally sit at CS+1000h/CS+2000h - where the far
  segments now are - so the code generator raises the startup's `ADD AX,1000h`
  (`rt_heapbase`) by the far area's paragraphs, and the EXE header reserves just the heaps
  behind the image.

Rejected with a `link:` diagnostic rather than miscompiled: a near reference (a BASIC
`DECLARE`d call, a self-relative jump, an offset measured against the main frame) to
something that landed beyond 64 KiB, a far segment over 64 KiB, and a far area past
conventional memory. `MultiSegmentLinkTests` covers both layouts on a hand-built
large-model object (near entry → `CALL FAR` into far code that reads two 60 KiB far-data
segments, one through a far pointer stored in the other), the MZ relocation entries, the
rejections, and runs the 184 KiB program under DOSBox after churning the string heap.

**`$SEGMENT` (#891).** The BASIC program's own code splits as PBC 3.50 splits it: each bare
`$SEGMENT` starts a code segment of at most 64 KiB (Error 408 "Segment exceeds 64k" past that).
The main segment keeps the module body, the runtime, DGROUP's data and the stack; each far
segment is assembled on its own and placed on a paragraph behind the main segment's full
64 KiB, with the heaps behind the far segments. In such a program every procedure is FAR, as
in PBC 3.50: a caller in its own segment enters it by `PUSH CS` and a near `CALL`, any other by
`CALL FAR [vector]` through a dword in DGROUP whose segment word is an MZ relocation, and it
leaves by `RETF n` with its arguments from `[BP+6]`. Far code reaches the near runtime through
a bridge in the main segment (`CALL routine`, `RETF`), which the runtime's register arguments
make sufficient, so an error raised there unwinds to a main-segment `ON ERROR` as usual. Code
tables in a far segment (jump tables) are read through `CS`. A far segment's layout passes slide only
the labels it bound itself; every other label is the main segment's, including the BSS blobs the
runtime positions behind the image, and keeps its offset whatever the far segment cuts (#977). Not supported yet, and refused by
name: COM output, units/libraries/objects, inline assembly, calls through pointers, and
`ON ERROR` inside a far segment. `pbc --list` names each procedure's segment and size, and
`pbc --list --segment-each` measures a program that does not fit one segment yet, one
procedure per far segment (docs/PIPELINE.md, #978). `CodeSegmentTests` runs a three-segment program against
PBC 3.50's own output and the 150-function program of #918 (six segments, "sum 226500").
F3 absolute frames are treated as the main segment, as
before. Real compact/large-model compiler output is exercised only by the CI-gated
`CInteropTests` far-data case, which still fits and therefore folds.

- **cdecl (C).** Caller pushes args right-to-left and cleans the stack; result in
  `AX`/`DX:AX`; publics are decorated with a leading underscore (`_Foo`). We already
  emit the CDECL convention and support `ALIAS`; both the direct emitter and an IR-routed caller
  therefore cross a `DECLARE ... CDECL ALIAS "_Foo"` boundary with the same order and cleanup.
  **Caveat:** a C library
  routine that calls `malloc`/`printf`/… drags in the **C runtime**, so its CRT
  `.LIB` (or a no-CRT/freestanding build) must be linked too; the CRT also wants its
  startup/`DGROUP` init. M1 scope = self-contained, no-CRT objects (hand-asm or
  freestanding C); CRT support is M3.

- **stdcall / pascal.** Two callee-cleans conventions used by Win16/OS2 and Pascal
  toolchains. **stdcall** pushes args right-to-left like cdecl but the *callee*
  cleans the stack (its `RET n`), so the caller emits no `add sp`. **pascal** pushes
  left-to-right and the callee cleans. Both are emitted: `DECLARE ... STDCALL|PASCAL
  ALIAS "..."` gets the argument order and stack discipline right. Without an `ALIAS`
  the public is decorated automatically (see "Automatic name decoration" below). (stdcall is a Win32 convention — no 16-bit DOS
  C compiler we ship emits it, so it is supported but not validated against a real object.)

- **fastcall / watcall (register conventions).** Args go in registers, not (only) on
  the stack. There are four identities, because the vendors' rules are not interchangeable:

  | keyword | registers by argument class | stack part | public |
  |---|---|---|---|
  | `FASTCALL` | the repository's own: arguments 1-3 by position in AX, DX, BX, each one word (BYVAL <= 2 bytes or BYREF) | left to right, callee pops | `@name` |
  | `MSFASTCALL` | int/char AX, DX, BX; near pointer (BYREF) BX, AX, DX; LONG DX:AX only; float, double, aggregate on the stack; far pointer declines | left to right (Pascal), callee pops | `@name` |
  | `BCFASTCALL` | as `MSFASTCALL`, but a far pointer is pushed | left to right, callee pops | `@name` |
  | `WATCALL` | word AX, DX, BX, CX (first free); LONG and far pointer DX:AX or CX:BX (high word / segment in DX or CX); float and double on the stack, and every later argument with them | right to left, caller pops | `name_` |

  Sources, by rung of the sourcing ladder (AGENTS.md):
  - **Microsoft** (vendor documentation): C/C++ 7.0 `clang.hlp` topic "__fastcall" gives the type
    table, "Arguments are allocated to suitable registers if available, and are pushed onto the stack
    otherwise", and "Structs, unions, and all floating-point types are always pushed onto the stack";
    `cl.hlp` "/Gr" says the remaining parameters use the Pascal convention, and "Calling Conventions
    (/Gr, /Gc, /Gd)" gives the "leading @, and mixed case" name. QuickC 2.5 `qc.hlp` "_fastcall" has
    the same table except that a far pointer travels in **ES:BX**, where C/C++ 7.0 pushes it. Which of
    the two Microsoft C 6.0 follows could not be confirmed from documentation, so a far pointer under
    `MSFASTCALL` is a diagnostic rather than a guess (BASIC source cannot produce one today anyway).
  - **Borland** (vendor documentation): C++ 3.1 User's Guide, Appendix A, "Parameter rules" and Table
    A.2 (char AL/DL/BL, int AX/DX/BX, long DX:AX, near pointer AX/DX/BX; far pointer, union, structure
    and floating point on the stack; at most three parameters in registers) and "Function naming"
    (`@` prefix); C++ 4.0 Programmer's Guide, Table 2.9 (`__fastcall` pushes "Left first", the callee
    pops). **Unconfirmed detail:** Table A.2 lists near pointers as AX, DX, BX, while the same page
    warns not to assume the register assignment follows parameter order, and a published capture of
    Borland C 3.1 `bcc -S` output (17 signatures, ali-mosavian/llrm issue 241 - a rung-4 source) shows
    BX, AX, DX, matching Microsoft. The implementation follows the observed BX-first order; the
    `CInteropTests` case `VendorRegister_PointerFirst_bcc31` settles it wherever the genuine compiler
    runs.
  - **Watcom** (vendor documentation): Open Watcom C/C++ User's Guide, "Passing Arguments Using
    Register-Based Calling Conventions" (the word, pair and far-pointer rules), "Calling Conventions
    for 80x87-based Applications" (with `-fpi`/`-fpi87`, wcc's default, "all floating-point arguments
    are passed on the 80x86 stack" and a later argument follows an earlier stacked one), and the
    predefined `__watcall` alias `"*_"`. Watcom's `-fpc` rule - a float in a pair, a double in AX, BX,
    CX, DX - is the private `WatcallFpc` identity O0282 uses between procedures it compiles on both
    sides; no source keyword selects it.

  All four are emitted for **calling and defining**: a defined `SUB/FUNCTION` with a register
  convention spills the incoming registers into its frame cells, after which the body reads ordinary
  frame parameters; pair spills run high-to-low so each cell is little-endian. FASTCALL, MSFASTCALL and
  BCFASTCALL return with `RET n`; WATCALL returns with `RET` and its caller restores SP. Call sites,
  source definitions and generated definitions (clones) all place arguments through one planner,
  `X86CallAbi.PlanRegisterArguments`, so they cannot disagree. Aggregate register classes remain a
  diagnostic.

  Verification. Against **genuine objects**, where the vintage toolchains run (CI): Borland and
  Microsoft `FASTCALL` word calls and Watcom's mixed word/LONG allocation (`CInteropTests`), plus the
  `VendorRegister_*` cases for `BCFASTCALL`/`MSFASTCALL` near-pointer and LONG placement and `WATCALL`
  floats. Those toolchains are not available on every machine, so these vendor cases have not yet run
  against a genuine object here. By **specification only**: `VendorRegisterConventionTests` links
  hand-assembled leaf objects written from the tables above (pointer in BX, LONG in DX:AX, a second
  LONG and a float pushed while a later int still takes a register, Watcom's stacked float) and runs
  them; `X86DefinitionAbiTests` pins the definition layouts; `BackendRegisterConventionRoutingTests`
  round-trips every value class through a BASIC definition and its callers.

- **PowerBASIC.** A 3rd-party PB `.LIB` (genuine PBC output) uses PB's BYREF
  convention and PB's string/runtime entry points. We already *emulate* PB's runtime
  (string manager, error model), so this is the **most compatible** foreign ABI —
  the work is matching PBC's runtime symbol names/entry contract so its objects find
  our equivalents. M4.

- **QuickBASIC / PDS.** QB/PDS objects assume their own runtime (BRUNxx/BCOMxx: far
  string descriptors, the BASIC heap, error/event handlers). Calling one generally
  means **hosting that runtime**, which is a large dependency. Scope to a *subset*
  first — routines that take/return only numerics and don't touch the BASIC runtime
  — and treat full QB-runtime hosting as out of M1–M4. M5+.

### C++ mangled symbols

A C **`extern "C"`** function (or a C file compiled by a C compiler) exports an
*undecorated* public — just the cdecl `_name`. A function compiled **as C++**,
however, has its public **name-mangled** to encode the argument signature (so the
linker can tell overloads apart). The mangling is per-compiler:

| Compiler | `int square(int)` mangles to | scheme |
|----------|------------------------------|--------|
| Borland / Turbo C++ | `@square$qi` | `@`name`$q`‹arg type codes› |
| Watcom C++ | `square_$n(i)i` | name`$n(`‹args›`)`ret |
| MSVC | `?square@@YAHH@Z` | `?`name`@@`‹conv›‹ret›‹args›`@Z` |

The Borland codes above are **real** — harvested from genuine BCC 3.1 output
(`BCC -c -ms -P`): `i`=int, `l`=long, `d`=double, `v`=void(empty list), `c`=char
(`zc`=signed char), prefix `u`=unsigned / `z`=signed / `p`=pointer. So
`@many$qzciuil` is `many(signed char, int, unsigned int, long)`.

**The key fact for linking:** a C++ *free* function still uses the **cdecl argument
convention** — only the **name** is mangled. So no new codegen is needed to call one;
you just `ALIAS` the exact mangled public:

```basic
DECLARE FUNCTION square CDECL ALIAS "@square$qi" (BYVAL x AS INTEGER) AS INTEGER
PRINT square(5)   '-> 25, resolved against the C++ object's @square$qi public
```

Because the linker resolves foreign publics **case-sensitively** (and the mangled
string is just an ordinary symbol), `ALIAS "@square$qi"` resolves with no special
handling. `CInteropTests.Link_GivenCppFunctionCompiledAsCpp_…` proves this
end-to-end: it compiles `int square(int)` with `BCC -P` (forcing C++), confirms the
object exports `@square$qi`, links it behind a BASIC `square(5)`, and the program
prints `25` under DOSBox.

**Demangler (`Emit/Omf/Demangle.cs`).** A `static Demangle.Parse(symbol)` turns a
mangled public back into a legible `name(types)` and reports the scheme; `extern "C"`
/ plain publics come back as `MangleScheme.None`. It decodes Borland (verified),
MSVC, and Watcom free-function signatures. Its purpose is **diagnostic**: when the
linker hits an unresolved external that *looks* mangled, the `LinkException` appends
the demangled form, e.g.

```
unresolved symbol @square$qi (C++ Borland symbol for square(int)) (imported by MAIN)
```

so the user can see exactly what to put in the `ALIAS`. (Watcom C++ `wpp` is not
staged in the toolchains — only the 16-bit C compiler `wcc` — so the Watcom scheme is
decoded structurally but not validated against a genuine Watcom C++ object.)

## Language surface (mostly already present)

- `$LINK "name.OBJ" | "name.LIB"` — extend the existing `$LINK` (today PBU/PBL) to
  sniff the OMF signature and route to `OmfReader`.
- `DECLARE SUB|FUNCTION Name [CDECL|STDCALL|PASCAL|FASTCALL|MSFASTCALL|BCFASTCALL|WATCALL] [ALIAS "public"] (params...) [AS type]` —
  already parsed. The keyword selects the foreign convention; absence selects the BASIC
  (BYREF) one; `ALIAS` gives the exact public name, and without it the name is decorated
  for the convention; `BYVAL`/`BYREF`/`SEG` per param.

### Automatic name decoration

A procedure with no `ALIAS` is imported - and, when defined here, exported - under the public
its convention's C compiler writes (`ExternalNameDecoration`, `ExternalNameDecorationTests`):

| convention | public | reference |
|---|---|---|
| BASIC | `Name` | unchanged; every PB unit has always exported this |
| `CDECL` | `_Name` | Microsoft C/C++ 7.0 `cl.hlp` "C Calling Convention (/Gd)"; Borland C++ 4.0 Programmer's Guide, Table 2.9 |
| `STDCALL` | `_Name@N` | Microsoft's Win32 rule, N = argument bytes pushed (one word per BYREF, the value rounded up to words per BYVAL). Borland's Table 2.9 lists "No change" for its own `__stdcall`; no 16-bit DOS compiler in the toolchain set emits stdcall, so the Microsoft form is chosen and `ALIAS` covers the other |
| `PASCAL` | `NAME` | upper case: Microsoft `cl.hlp` "Pascal Calling Convention (/Gc)"; Borland Table 2.9 |
| `FASTCALL`, `MSFASTCALL`, `BCFASTCALL` | `@Name` | Microsoft `cl.hlp` "Calling Conventions (/Gr, /Gc, /Gd)": "leading @, and mixed case" (the 16-bit compilers add no `@N` suffix); Borland C++ 3.1 User's Guide, Appendix A, "Function naming" |
| `WATCALL` | `Name_` | Open Watcom C/C++ User's Guide, predefined `__watcall` alias `"*_"` |

`Name` keeps the case it was declared with, because foreign publics match case-sensitively; the
linker's leading-underscore fallback still applies on top. A BASIC importer and a BASIC definition
that use the same convention agree without either writing an `ALIAS`. Verification: the decorated
imports and exports are asserted on emitted units, and a STDCALL object publishing `_addone@4` links
and runs without an `ALIAS`; the publics of genuine Borland, Microsoft and Watcom objects are the
ones the `CInteropTests` cases name, which run only where the vintage toolchains are available.
- New diagnostics: unresolved external, duplicate public, unsupported memory
  model/fixup, ABI mismatch.

## Optimizer interaction

The SSA/SCCP/DSE/inlining chain runs on the bound model of **our** source and stays
fully active regardless of what is linked. A call into a linked module is an
**opaque external call** — exactly how `DECLARE`d externals are already treated
(arguments escape, no inlining or cross-call propagation into it). The only
link-time transform on foreign code is **dead-module stripping** via the `.LIB`
dictionary (don't emit modules nothing references), mirroring the P1 runtime trimmer
we already apply to our own sections.

With an explicitly supplied `PostLinkProfile`, [O0396](optimizations/O0396-import-thunk-placement.md)
additionally orders whole participating code regions by weighted distances from
relative import sites to resolved entries. MAIN remains first; the data order,
unit extraction and symbol binding are unchanged. PBU and OMF use the same
relocation path, so no additional import thunk instructions are needed.
Without a profile, the historical unit order is retained.

## Milestones

- **M1 — OMF object reader + tiny/small cdecl. ✅ Implemented.** `Emit/Omf/OmfReader`
  parses `.OBJ` (THEADR/LNAMES/SEGDEF/PUBDEF/EXTDEF/LEDATA/LIDATA/FIXUPP/MODEND) and
  `.LIB` (page-walked members); `OmfToPbu` lowers a module to a synthetic unit so the
  existing `Linker` lays it out and resolves it. `$LINK "x.OBJ"`/`"x.LIB"` is wired in
  the driver; `DECLARE ... CDECL ALIAS "_sym"` names the external public (the codegen
  external label now uses the alias). End-to-end tests call leaf CDECL objects from both emission
  paths, including a routed two-argument subtraction that makes order observable. Far (`Base16`/
  `Pointer32`) and data-segment fixups are lowered into the single 64 KiB segment
  (a far reference's segment becomes the load segment); far segments that do not fit
  get their own paragraphs (see "Multi-segment images").
- **M2 — `.LIB` archives.** Dictionary parse + selective extraction + dead-module
  stripping; multi-module resolution.
- **M3 — C runtime (startup/DGROUP). ✅ Implemented for the no-crt0 subset.** A genuine
  `printf`-family routine now links and runs: Borland C++ 3.1 / Turbo C 2.0 small-model
  **`sprintf`** formats an integer into a buffer through the real library's formatting
  engine (`_VPRINTER` + `_LTOA` + `_memcpy` + the `_REALCVT` trampoline — ~5 members
  pulled from the 200+-member `CS.LIB`). The enabling work:
  - **DGROUP laid into the single segment.** The C runtime addresses its
    `_DATA`/`CONST`/`_BSS` (its DGROUP) off `DS`; in this model `CS = DS = SS = load
    segment`, so `OmfToPbu` relocates every data/const/BSS segment into the one combined
    segment behind the code, exactly like our own data. The formatter's format-dispatch
    tables (in `_DATA`) and a wrapper's own `char buf[]` (`_BSS`) therefore resolve as
    ordinary `DataOffset` sites.
  - **BSS folded as zero fill.** A real `crt0` clears `_BSS` at entry; we never run
    `crt0` (the BASIC main is the program entry), so `OmfToPbu` materialises each
    module's `_BSS`/`STACK` as **trailing zero bytes right after its initialised data**.
    That gives every BSS cell a fixed intra-unit offset (so a FIXUPP targeting a BSS
    global resolves through `DataOffset`) and satisfies C's zero-initialised-BSS contract
    at link time. (Previously a BSS-targeting fixup threw and BSS was tracked only as an
    unplaceable size.)
  - **Startup-provided, never-executed symbols stubbed.** The integer format path still
    carries a *relocation* to `_REALCVT`'s `__RealCvtVector` (the float-conversion jump
    vector a real `crt0` would patch), even though `%d` never jumps through it.
    `Emit/Omf/CrtSupport.cs` contributes a safe, never-taken stub (a `jmp`-vector pointing
    at a bare `ret`) for exactly that symbol — consulted **lazily and last**, after the
    real units/libraries, so it never shadows a genuine definition; an unknown CRT
    external still surfaces as an honest `unresolved symbol` diagnostic.

  **Boundary (documented & tested).** This hosts CRT routines whose graph does **not**
  require the C startup. MS C 6.0's `sprintf` does (it routes through the buffered-`FILE`
  stdio table and the near-heap allocator, dragging in `crt0`/`crt0dat` and the
  linker-defined DGROUP markers `_edata`/`_end` plus the C entry `_main`), so it is **out
  of scope** and fails cleanly with `unresolved symbol _end/_edata/_main` rather than
  miscompiling. Hosting the full `crt0` contract (running C startup, DGROUP markers, the
  near-heap `__nheap_desc`/`__psp` init that `malloc`/buffered I/O need) is the remaining
  M3 work. Watcom's CRT is its register `watcall` convention and is parsed/trimmed but not
  called via cdecl. `CInteropTests` covers all three faces: a **static** link of the real
  `CS.LIB` sprintf graph + the `CrtSupport` stub (`Link_CRuntimeStartup_*`, runs without
  DOSBox wherever the key is present), an **end-to-end** DOSBox run (`Link_GivenObject…
  Sprintf…`, formats `12345` and checks `buf[3]='4'=52` via RESULT.TXT), and the
  **negative** MS C 6.0 boundary (`Link_GivenMsc6Sprintf…NeedsCrt0`).
- **M4 — PowerBASIC objects.** Map PBC's runtime contract onto ours (most compatible
  ABI); BYREF/string-handle bridging.
- **M5 — QuickBASIC/PDS subset.** Numeric, runtime-free routines; assess the cost of
  hosting the BASIC runtime for the general case.

## Risks

- `FIXUPP` has many frame/target/location combinations; getting `SELF`-relative and
  group-relative fixups right is fiddly. Start from the subset MS C/MASM emit for
  small model.
- `LIDATA` (iterated/repeated data) must be expanded correctly.
- Tiny-model assumption: far data/pointers in a foreign object are hosted in the single
  combined segment **while it fits 64 KiB** (a far reference's segment is the load
  segment); beyond that only `IsFar` segments move out, so a program whose *near* part
  (BASIC code, runtime, DGROUP) exceeds 64 KiB still hits the size diagnostic.
- CRT and BASIC-runtime dependencies are transitive; a single `printf` can pull in a
  large dependency graph.
- Name decoration differs by convention; it is applied automatically (below), and
  `ALIAS` states the exact public whenever the default is not the one the object uses.

## Testing

We hold genuine `LINK.EXE` (in the qb45 and PDS containers) and `MASM`/`BC`/C
toolchains can produce known objects. The differential harness pattern applies: for
a fixture object, link it with both genuine `LINK.EXE` and our linker, run both EXEs
under DOSBox, and byte-compare `RESULT.TXT` — the same oracle discipline used for the
compiler dialects.

### Differential link oracle (`LinkOracleTests`)

`PowerBasic.Compiler.Tests/CodeGen/LinkOracleTests.cs` implements that oracle for the
leaf `_addone` object. A raw image byte-diff is meaningless (our linker links a BASIC
main; MS LINK links an asm main), so equivalence is proven **behaviourally** — both
sides link the *same* hand-built OMF bytes and must write the identical `RESULT.TXT`:

- **reference:** a hand-built asm `MAIN.OBJ` (calls `_addone(41)`, formats the LONG
  exactly as PB's `PRINT #` would — `" 42 \r\n"` — and writes `RESULT.TXT` via INT 21h)
  plus `ADDONE.OBJ`, linked by genuine `tools/qb45/LINK.EXE` under DOSBox into `REF.EXE`;
- **ours:** a BASIC main that `DECLARE`s `addone CDECL ALIAS "_addone"` and
  `PRINT #1, addone(41)`, compiled with the same `ADDONE` object as a linked unit.

The test decrypts `LINK.EXE` from `tools/qb45-toolchain.tar.enc` on demand (key via
`PB_TOOLCHAIN_KEY` or a local `pbkey`) and `Assume`-skips when the key, `LINK.EXE`,
`openssl`/`tar` or DOSBox is unavailable, so key-less CI still passes.

### Cross-compiler OMF interop (`CInteropTests`)

`PowerBasic.Compiler.Tests/CodeGen/CInteropTests.cs` proves our object reader + linker
consume **real foreign objects** from four different vintage DOS C compilers, each
emitting a subtly different flavour of Intel OMF:

| Slot | Compiler | OMF traits | leaf compile |
|------|----------|------------|--------------|
| `bcc31` | Borland C++ 3.1 | THEADR + COMENT(`TC86`) + DGROUP, cdecl `_name` | `BCC -c -ms` |
| `tc20`  | Turbo C 2.0     | THEADR + COMENT(`TC86`), cdecl `_name` | `TCC -c -ms` |
| `wc10`  | Watcom C/C++ 10.0a | THEADR + COMENT(`WAT` 0x9B) + phantom `_small_code_` EXTDEF | `wcc -ms -0 -s` (source spells `__cdecl`) |
| `msc6`  | Microsoft C 6.0 | THEADR + COMENT(`MS C`) + `SLIBCE` default-lib COMENT | `CL /c /AS /Gs` |

Each genuine compiler (decrypted on demand from `tools/<slot>-toolchain.tar.enc`)
compiles the same leaf `int addone(int x){ return x+1; }` to an `.OBJ` under DOSBox; we
read it with `OmfReader`, lower it with `OmfToPbu`, and link it behind a BASIC main that
`PRINT #`s `addone(41)`, requiring the run to write `42`. Notes:

- **cdecl is forced per compiler** so the public matches the BASIC `ALIAS "_addone"`:
  Borland/Turbo C/MS C are cdecl by default; Watcom 10.0a predates OpenWatcom's `-ecc`,
  so its source spells `__cdecl` explicitly (its default is the register `watcall`).
- **stack-probe externals are suppressed** (`-s` for Watcom's `__STK`, `/Gs` for MS C's
  `__aNchkstk`) — those are real referenced externals we have no runtime for.
- **`OmfToPbu` only imports externals a FIXUPP references.** Compilers emit phantom
  memory-model marker EXTDEFs (e.g. Watcom's `_small_code_`) that no relocation targets;
  importing them would manufacture an unsatisfiable dependency.
- MS C **6.0** is staged, not 7.0: 7.0's `CL.EXE` is a DOSX32 image needing a 32-bit DPMI
  host DOSBox does not provide; 6.0 is pure real mode and emits the same MS OMF dialect.

Like the link oracle, these `Assume`-skip without the toolchain key / `openssl` / DOSBox.

### Linking + trimming a real C runtime (`OmfLibrary`)

A real `.LIB` holds hundreds of members, most using OMF features the tiny single-segment
model cannot host — eagerly lowering all of them (the `$LINK` `PblFile` path) would choke
on the first unused incompatible member. `PowerBasic.Compiler/Emit/Omf/OmfLibrary.cs`
instead presents the library for **lazy, dictionary-driven selective extraction**: the
`Linker` (`AddOmfLibrary`) asks it for a symbol only when an import is unresolved, and it
lowers *just* the one member that defines it (cached, at most once), driven by the library
hash dictionary. So a 200-member runtime contributes only the handful of objects actually
referenced — the rest are never even converted. That is both the "trim" and the robustness
fix. `EmitExecutable(units, libraries, omfLibraries)` threads them through; a needed member
that still can't be lowered surfaces as a `link:` diagnostic rather than crashing.

`CInteropTests` exercises this several ways: end-to-end (Borland/Turbo C/MS C compile a
`strlen`-calling object, we link their genuine `CS.LIB`/`SLIBCR.LIB` pulling **≤3 of 20+**
members and the program prints `5`), at the library level across **all four** runtimes
incl. Watcom — extracting one symbol lowers exactly one member — and, for the M3
startup/DGROUP path, linking the genuine `sprintf` formatting graph (Borland/Turbo C),
running it under DOSBox to format an integer, and asserting MS C 6.0's startup-dependent
`sprintf` fails honestly. Watcom's CRT is its register `watcall` convention, so we parse +
trim its lib but do not *call* it via cdecl.

## Semantic link-time optimization (PBU/PBL)

Optimized DOS builds can use the optional PBU3 IR payload to reconstruct a
closed program. Archive selection and signature validation use the native
linker's resolver; the resulting IR graph goes through the normal optimizer
and DOS emitter. Unit-private cells are namespaced, and native copies are not
appended when the merged graph owns their code and storage. Opaque, incompatible
or unsupported inputs retain native linking; mixed links may import independent
leaf bodies without changing exported native entry points. See
[O0277](optimizations/O0277-link-time-optimization.md) and [FORMATS](FORMATS.md).
