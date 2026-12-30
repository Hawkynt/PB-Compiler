# The IR middle-end — a retargetable optimizer

`PowerBasic.Compiler.Ir` is an LLVM-style typed SSA intermediate representation
and optimization middle-end. It exists to take the compiler **beyond 16-bit
DOS**: bound PowerBASIC is lowered into a target-independent IR, optimized hard,
and then either emitted as textual LLVM (handed to LLVM's back end for
x86-64/ARM/…) or lowered by the in-house native x86-16 back end.

Production emission uses the shared multi-stage IR pipeline. Missing lowering or
native selection is a routing diagnostic, not a direct bound-AST emitter fallback.
The backend receives verified Low IR; the remaining compatibility work is language
semantics, operation coverage and runtime behavior, not another emitter migration.

`IrModule` retains both the source dialect and the effective runtime dialect (the
latter may come from `$COMPAT`). This is part of the IR contract: optimization
passes preserve it, the x86-16 back end reaches the dialect-configured DOS runtime,
and the BASIC back end emits `$COMPAT` when its pb35 target spelling would otherwise
lose formatting, rounding, file-close or other runtime semantics.

## Type system

A small, target-independent first-class type lattice (`IrType`):

| Kind  | Spelling                        | Notes                                        |
|-------|---------------------------------|----------------------------------------------|
| Void  | `void`                          | stores, void calls, `ret void`               |
| Int   | `i1 i8 i16 i32 i64 i128 i256 i512` / unsigned equivalents | width in bits **and** signedness      |
| Float | `f32 f64 f80` / `mbf32 mbf64`   | IEEE / x87 extended, or Microsoft Binary Format |
| Ptr   | `ptr` / `ptr addrspace(n)`      | opaque; pointee travels on the mem op        |

PB scalar types map directly (`IrTypeMapper`): INTEGER→`i16` and WORD→`u16`,
LONG→`i32` and DWORD→`u32`, QUAD→`i64` and QWORD→`u64`, BYTE→`u8` and SBYTE→`i8`,
SINGLE/DOUBLE/EXT→`f32/f64/f80`. Non-scalars (strings, UDTs, dynamic arrays) are
not yet mapped.
`f80` constants keep their exact x87 bit pattern; see
[exact floating constants in the IR](IR-FLOATING-CONSTANTS.md).

### Wide integers and fixed vectors (#610)

**Must:** given a 64-, 128-, 256- or 512-bit integer SSA value, its type retains
width and signedness. A literal wider than 64 bits retains its complete unsigned
bit pattern (modulo 2^width), not just its low machine word. Existing narrow
constants keep their representation.

**Must:** given a fixed vector with integer lanes of 8/16/32/64 bits or IEEE
binary32/binary64 lanes and total width 64/128/256/512 bits, constructing it
retains the lane type and count. Shape and lane encoding determine storage
compatibility; integer lane signedness is interpretation only. Reject invalid
shapes, nested vectors, pointers and MBF lanes. Vectors are not scalars.

**Must:** given two storage-compatible vectors, a binary instruction performs
the existing opcode independently on each lane, including wrapping integer
arithmetic and bitwise operations. Floating opcodes require IEEE float lanes;
integer opcodes require integer lanes. Scalar comparisons do not accept vector
operands (a lane-mask comparison is a separate operation). Vector types and wide
literals survive printing and IR unit round-trips.

**Should:** LLVM emission renders fixed-length vectors and arbitrary-width
integer literals directly, following the [LLVM Language Reference](https://llvm.org/docs/LangRef.html).
Until a native selector or scalar legalization supports a shape, it must decline
rather than silently narrow it. Existing scalar-only optimization passes must
not transform a function/module carrying unsupported extended values.

**Should:** legalize wide scalar operations to the existing portable word
helpers and vectors to scalar lanes or target-specific SIMD operations at the
backend boundary; select native instructions only when the target permits them.
Preserve existing 64-bit support and unsigned 32-bit divide/remainder.
For x86-16, use the same word-buffer legalization for memory-backed 64-bit
integer operations whose function has no 64-bit ABI or unsupported conversion.
Never route a remaining unsigned 64-bit value through a single dword register:
the selector keeps it in a qword frame cell, adds and subtracts it as a
four-word carry chain, multiplies and divides it in the DOS runtime
(`rt_qmul`, `rt_qudiv`, `rt_qumod`) and compares it with both sign bits flipped.

**Must:** given a wide integer constant expression, constant evaluation uses the
entire fixed-width bit pattern, not a host `long`. Signed division/comparison
and arithmetic right shift interpret the high bit as a sign; unsigned operations
interpret it as magnitude. Decline undefined division or out-of-range shifts.
Integer extension and truncation retain exactly the requested bits.

**Must:** given an extended phi or scalar-conditioned select, portable
legalization preserves the complete chosen value. Phi incoming values are
staged separately from result storage so loop-carried swaps and untaken edges
cannot overwrite a live SSA value. An extended value remains a snapshot even
if the memory it came from is subsequently modified.

**Should:** pb36 binary add/subtract/multiply and bitwise operators use typed
wide SSA operations before target legalization. Keep BASIC's error-raising
division and saturating shift-count semantics explicit in the existing helpers
rather than replacing them with LLVM's undefined cases.

**Could:** add lane extraction/insertion, lane-mask comparisons and shuffle
operations as consumers require them.

**Won't:** introduce new BASIC syntax, external dependencies or change the
existing public ABI in this work.

### Address spaces

A pointer carries an `AddressSpace`, LLVM's `addrspace`, and it is here for the reason
LLVM has it: a 16-bit real-mode target has more than one memory.

- **Space 0** is the program's own — `DS` for a global, `SS` for a frame object — and is
  what every pointer in the IR meant before this existed.
- **Space 1** (`IrType.FarPtr`) is **dynamic array storage**. `rt_arr_alloc` answers in it,
  the descriptor cell is allocated as it, and a GEP inherits it from its base — which is what
  carries the fact through a phi, a load and an index without the back end re-deriving it.

On DOS every dynamic array is a DOS block of its own (#954), so a space-1 pointer is two words
there. The middle end never sees them: it proves what it proves about blocks, and
`FarPointerSplitting` runs once behind it, in both optimizer modes, and turns each such pointer
into a segment and an offset:

- `rt_arr_alloc`/`_nz`/`_realloc`/`_free` become `rt_blk_alloc`/`_nz`/`_resize`/`_free`, which
  answer and take a segment; a block starts at offset 0.
- a descriptor cell becomes the segment word, plus an offset word where it can hold an arena's
  array, which lies inside the one segment at `rt_arrseg`.
- a load, a store or a runtime argument names both halves through an `IrFarPtr`, and the x86-16
  back end loads `ES` from the segment.
- `rt_arr_segment(ptr)` and `rt_arr_block(segment)` name the halves before the pass (`VARSEG`, an
  array descriptor, a closure's environment) and are gone behind it.

A callee's BYREF parameter is a near pointer. An element of a dynamic array is copied to the
caller's frame and back after the call (`IrLowering.FarArguments`), as PBC 3.50 programs observe it.

A back end with one flat memory — `CEmitter`, `LlvmEmitter`, any
32/64-bit target — ignores the number and renders `void *` / `ptr` as before.

`SameStorage` deliberately ignores the space, for the same reason it ignores signedness: it
says which memory an address reaches, not how wide the address is, and on this target both
are one word. That is what lets a null constant seed a far descriptor cell.

A runtime routine that takes a *pointer argument* still declines a space-1 address, because
the `Pointer` argument kind hands the segment over in a register and this one is a cell. Only
loads and stores go through the override so far; a whole-record copy into a dynamic array
therefore does not route yet, and says so.

### Two distinctions LLVM does not make

LLVM's integers are signless and its floats are IEEE. Neither holds for the BASIC
family, and a back end reading *only* the IR has to be able to tell:

- **Signedness.** PB has a signed and an unsigned scalar at every width. Which one
  a value is decides how it widens (`CBW` versus `XOR AH,AH`), which divide it
  uses (`IDIV` versus `DIV`), which condition a comparison takes and how it
  prints. It is an *interpretation* of the same bits, so `IrType.SameStorage`
  deliberately ignores it: `u16` and `i16` mix freely in a phi, a store or a
  binary operand pair, and the instruction carries the reading (`sdiv`/`udiv`,
  `slt`/`ult`, `sext`/`zext`). The verifier checks agreement by storage, not by
  exact type.
- **Microsoft Binary Format.** BASICA and GW-BASIC store SINGLE and DOUBLE in MBF —
  a different exponent bias and layout, with no infinities or NaNs. MBF is *storage
  only*: the x87 cannot compute on it, so a load converts to a compute type and a
  store converts back, through the `MbfToFP`/`FPToMbf` casts. MBF32 crosses that
  boundary as `f32`; MBF64 crosses as `f80`, because its 56 significant bits do not
  fit in binary64's 53. Arithmetic then runs at x87 width. The verifier rejects an
  arithmetic operation or comparison on the MBF storage type itself,
  and `SameStorage` treats `mbf32` and `f32` as different encodings — moving between
  them is a conversion, never a reinterpretation.

The `LlvmEmitter` and `CEmitter` render an unsigned type as the same integer
(correct: the signedness is on the op by the time it reaches them) and **refuse**
an MBF type rather than silently emitting it as IEEE. `IrLowering` emits the
load/store casts and the x86-16 selector implements them with the width-specific
`rt_mbfld`/`rt_mbfst` and `rt_mbfld8`/`rt_mbfst8` routines. Those routines take a
near cell address, so scalar cells and near static-array elements route through globals,
frame allocas and computed element pointers. Dynamic/far-array elements and procedure
ABI crossings still decline rather than lose their format.

### Floating negation

`IrFNeg` changes the sign of an IEEE `f32`, `f64` or `f80` value. It is not
`fsub +0, x`: the two differ at signed zero, and arithmetic can round under the
x87 precision-control setting. MBF storage is decoded before this operation.
Constant folding changes the stored sign bit without projecting EXT through
`double`. Cloning, serialization, SCCP, GVN and all writers retain the operation.

Integer recovery may turn negation into `0 - x` only when a closing integer
conversion makes signed zero unobservable. Counter demotion applies the same
restriction; a floating negation whose result escapes stays floating point.

## Core data model

- `IrValue` — base of constants, arguments, globals and instructions, with an
  intrusive **use-list** and `ReplaceAllUsesWith`.
- `IrInstruction` — operands are values; mutation goes through `SetOperand`, which
  keeps use-lists exact. Instruction set: binary arithmetic/bitwise, floating `fneg`, `icmp`/`fcmp`,
  the LLVM cast set, `alloca`/`load`/`store`/byte-`gep`, `phi`, `call`, and the
  terminators `ret`/`br`/`condbr`/`switch`/`unreachable`.
- `IrCall` — carries source calling-convention identity independently of the callee operand. Back ends
  map BASIC/PASCAL/CDECL/STDCALL/FASTCALL/MSFASTCALL/BCFASTCALL/WATCALL (and the private `WatcallFpc`)
  to target-specific locations and cleanup; cloning
  preserves the identity and the IR printer spells non-default conventions explicitly.
- `IrBasicBlock` — ends in exactly one terminator; predecessors are derived from
  sibling terminators so CFG edges never drift.
- `IrFunction` / `IrModule` — signature + blocks; globals + functions.
- `IrDominators` — immediate dominators (Cooper-Harvey-Kennedy) + dominance
  frontiers (Cytron).
- `IrVerifier` — one terminator per block, phis lead and match the predecessor
  set, operands dominate uses, full type/cast legality, `ret` matches the return
  type. Every pass should leave the IR verifiable.
- `IrPrinter` — deterministic, LLVM-like text for snapshots and debugging.

## Lowering (bound AST → HIR → IR)

`BoundAstToHir` first snapshots the program as an ordered set of high-level functions: `main`, then each unique declared, defined, or lifted procedure. It removes statement-group wrappers and represents assignments, termination, resolved direct calls, dynamic-array resizing and erasure as explicit HIR operations. Other statement families remain bound-node compatibility operations, and the `SemanticModel` side tables remain available while they migrate. `HirVerifier` checks the entry-point, procedure-identity, source-node and external-body contracts.

`HirToMir` consumes those HIR functions and produces explicit CFG plus clang-style alloca/load/store form. `MirVerifier` checks the pre-SSA contract. The middle-end's `Mem2Reg` pass runs before the verified MIR-to-SSA stage transition; `IrVerifier` checks structural validity at that boundary. `TryLowerModule` lowers the whole program; `TryLowerMainBody`
lowers just `@main`. Anything outside the supported subset makes the lowering
**decline** (return `null`) rather than miscompile.

Supported today:

- scalar integer/float arithmetic, bitwise, comparisons (sign-extended to BASIC's
  `-1`/`0`), `Eqv`/`Imp`, unary negate/not — **faithful to PB's `INTEGER+INTEGER → SINGLE`
  promotion**;
- `IF`/`ELSEIF`/`ELSE`, `FOR` (constant **or runtime** step), `DO` (pre/post
  `WHILE`/`UNTIL`, infinite), `EXIT`/`ITERATE`, `END`, `SWAP`;
- `SELECT CASE` (numeric **and string** subjects - string arms/ranges compare via
  `rt_str_compare`), **`GOTO`/labels**, **`ON … GOTO`** (lowered to a `switch`),
  **`GOSUB`/`RETURN`** (a fixed-depth return-id stack + a shared dispatch `switch`, so
  nested GOSUBs return LIFO; `RETURN <label>` pops then jumps to the explicit label);
- static arrays (1-D and multi-dimensional, PowerBASIC first-subscript-fastest byte GEP); **string arrays**
  (a buffer of pointer handles addressed by a typed, element-indexed GEP so the index
  scales by the target pointer size rather than the DOS 2-byte handle width);
- **dynamic (`REDIM`'d) arrays** (1-D and multi-dimensional): a runtime-allocated buffer
  behind a descriptor (data pointer + per-dimension lower bound and size). The data pointer
  is typed `ptr addrspace(1)` — see *address spaces* below — and the whole allocation family
  takes **byte counts**: `REDIM` calls `rt_arr_alloc(bytes)`, `REDIM PRESERVE` calls
  `rt_arr_realloc(p, oldBytes, newBytes)` and `ERASE` calls `rt_arr_free(p, bytes)`, with the
  lowering forming `count * elementSize` itself at 32 bits (`IrLowering.ArrayBytes`). The
  `_ptr` variants — `rt_arr_alloc_ptr`, `rt_arr_realloc_ptr`, `rt_arr_free_ptr` — take element
  **counts** instead, because their element is a target pointer whose width only the runtime
  knows. A procedure's own `DIM DYNAMIC`/`REDIM` arrays (local, not `STATIC` or `SHARED`) carry a
  live flag that is cleared at entry, set by the allocation and cleared by `ERASE`; the common return
  path frees every live one in reverse declaration order, as genuine PBC 3.50 does (#979). The heap is a
  bump allocator, so a block that a newer one buries stays until the heap can release below its top
  (#954). An error or `EXIT FAR` that leaves the procedure skips the return path; on DOS the runtime
  releases the frame from its unwind record instead (#984, see X86-BACKEND.md, "Unwinding").
  A string array's strings are released before its block, element by element, by `ERASE`, `REDIM` and
  the return path alike (#974, #975); `ERASE` also zeroes the element count.
  Element access uses PowerBASIC's first-subscript-fastest flattening relative to the bounds;
  `LBOUND`/`UBOUND` fold to constants for static arrays and read the descriptor for dynamic; a first
  extent of zero means no storage - before a `DIM` or after an `ERASE` - and raises error 5 (#995);
- **strings** via a runtime-handle ABI (`rt_str_*`): assignment, `&` concat, all
  comparisons, `LEN`, `LEFT$`/`RIGHT$`/`MID$`, `CHR$`/`ASC`, `STR$`/`VAL`,
  `SPACE$`/`STRING$`, `HEX$`/`OCT$`, `UCASE$`/`LCASE$`/`LTRIM$`/`RTRIM$`, `INSTR`
  (2- and 3-arg), the binary-record encoders/decoders `MKI$`/`MKL$`/`MKS$`/`MKD$`/`MKDWD$`
  and `CVI`/`CVL`/`CVS`/`CVD`/`CVDWD`, and the `MID$()=` in-place-replacement statement;
  identical literals are interned to one global;
- **fixed-length strings** (`STRING * n`): an inline n-byte buffer; assignment pads/truncates
  into it (`rt_str_to_fixed`) and any string use reads it back as a handle (`rt_str_from_fixed`);
- **console and file I/O** (`PRINT` incl. `TAB`/`SPC` and `,` print-zone advance,
  `INPUT`/`LINE INPUT`, `OPEN`/`CLOSE`/`PRINT #`/`INPUT #`)
  via `rt_print_*` / `rt_input_*` / `rt_file_*` declarations; **random/binary record I/O**
  (`OPEN … FOR RANDOM/BINARY … LEN=`, `GET`/`PUT #n, rec, var`) of a fixed-size scalar
  variable via `rt_file_get`/`rt_file_put`; the **FIELD-buffer form** as well - `FIELD #n, w AS a$`
  registers a window at its offset in the record buffer (`rt_field_add`), `LSET`/`RSET` justify inside that
  window without replacing the handle (`rt_str_justify`), and a bare `GET`/`PUT #n [, rec]`
  positions (`rt_file_setpos`) and then scatters/gathers the whole record through the
  registered names (`rt_field_get`/`rt_field_put`). A FIELD variable is forced into module
  storage: the runtime keeps the ADDRESS of its handle cell and dereferences it later
  through DS, so a frame slot could not be registered;
- **`CHAIN`/`RUN`**: the `COMMON` block streams into the handoff file in declaration order
  (`rt_chain_open_write`, then `rt_chain_write`/`rt_chain_write_str` per variable,
  `rt_chain_close`) and control passes to the named image (`rt_chain_exec`, which does not
  return). The other half is emitted at the head of every module body that declares `COMMON`:
  whatever the previous image left is absorbed back into those cells
  (`rt_chain_open_read` guarding `rt_chain_read`/`rt_chain_read_str`). `RUN` is the same
  transfer with no handoff. `COMMON` variables become module globals for the same
  DS-addressability reason FIELD variables do;
- **`DATA`/`READ`/`RESTORE`**: all DATA items pack into one length-prefixed module blob
  (`@.data`) walked by a module-global i32 cursor (`@.data_cursor`); numeric reads parse
  via `rt_str_val`, string reads store the `rt_str_const` handle, `RESTORE [<label>]`
  rewinds the cursor to 0 or to the label's blob offset;
- **user-defined `TYPE` records**: a UDT variable is a packed i8 buffer; member access
  (`v.field`) reads/writes the field's scalar type at its byte offset via a byte GEP
  (QB-style flat dotted variables resolve to a plain scalar); whole-record assignment
  (`rt_mem_copy`), `=`/`<>` comparison (`rt_mem_compare`), and whole-record `GET`/`PUT`
  all operate on the buffer; **arrays of records** (`a(i).field`, static or dynamic)
  index the element then offset the field; **fixed-string record fields** (`name AS STRING * n`)
  convert at the field boundary (`rt_str_to_fixed`/`rt_str_from_fixed`); composes with SWAP
  and field-level GET/PUT;
- intrinsics: `ABS`/`SGN`/`FIX`/`INT`/`CDBL`/`CSNG` (branchless/bitcast, no runtime) and
  the math functions `SQR`/`SIN`/`COS`/`EXP`/`LOG`/`TAN`/`ATN` and the `^` power operator
  lowered to the matching **LLVM intrinsics** (`llvm.sqrt.fN`, `llvm.pow.fN`, …) so `llc`
  optimizes them natively;
- whole modules: user `SUB`/`FUNCTION` with scalar **BYVAL and BYREF** parameters,
  **`TYPE` record** parameters (passed as a pointer; BYREF accesses the caller's storage,
  BYVAL `llvm.memcpy`s a private copy on entry) and **string** parameters and results
  (a string is its runtime handle - BYVAL passes the handle, BYREF a pointer to the
  caller's handle slot). Ownership is explicit at procedure boundaries: every return
  releases local and BYVAL strings, the caller releases copy-in temporaries and ignored
  string results, and a returned handle transfers to its consumer; direct calls, and a
  parameterless FUNCTION called by naming it
  (`PRINT Counter%`). A procedure with an unsupported body is kept as a declaration.
- **storage that outlives a frame**: a `STATIC` local and any module-level variable a
  procedure touches become module globals, so every function reaches the same cell. A
  module variable only the main body uses deliberately stays an alloca, which mem2reg
  promotes to an SSA register - precision here is what keeps correctness from costing
  the optimizer its best case.

The computation in a program is fully optimized; runtime-ABI calls (I/O, strings) stay
opaque but their inputs are optimized. Hello world, numeric/string compute-and-report,
and sequential file-processing programs lower, optimize and compile to a native x86-64
object via `pbc --emit-llvm | llc` (linked against a runtime providing the `rt_*`
functions; the `llvm.*` math intrinsics need no runtime). `runtime/pbc_rt.c` is one: it has a `main`
of its own that calls `pb_main`, so the module's `main` is renamed to that first.

`DIM a(…) AT segment` lowers. An `ABSOLUTE` array is a VIEW of memory the program does not
own - the text screen at `&HB800`, a BIOS area - so its elements are not at a near address,
and `IrFarPtr` is the instruction that says so: a pointer carrying its own segment beside its
offset. The machine operand carries the segment too, and the emitter writes `MOV ES, reg`
immediately in front of the access rather than as an instruction of its own, so nothing
between selection and emission can separate the pair.

A far pointer is deliberately not interchangeable with a near one. Only a load or a store
DIRECTLY through it lowers; taking VARPTR of an element, passing one BYREF, reaching a record
field inside one or handing one to a runtime routine would each drop the segment and address
the program's own data instead, so each declines. So do `ERASE` and `REDIM` of an `AT` array
(one unmaps it, the other would allocate over the view), an `AT` segment that is not a
compile-time constant, and a dynamic-string element type.

The memory-model classes `HUGE`, `VIRTUAL`, `EMS` and `XMS` use the same instruction, and they
are what shows that its segment was never required to be a constant: `HUGE` computes
`base + (byteOffset >> 4)` per element and the paged classes address the EMS page frame after
mapping the right page pair into it, both through `rt_*` entries the direct emitter already
calls (`IrLowering.PagedArrays.cs`). Each dimension has its own bounds and the existing descriptor
index fold computes a 32-bit byte offset before mapping. An array a procedure also reaches keeps its descriptor in module cells (#949). Remaining
restrictions, among them `REDIM PRESERVE` above rank one, are listed in [BACKENDS.md](BACKENDS.md).

Not yet: `GET`/`PUT` of UDT/string records (only fixed-size scalar records are modeled).

## Optimization passes (`Ir/Passes/`)

Per-function (`IrPassManager.Standard()`, run to a verified fixpoint):

1. **mem2reg** — promote allocas to SSA registers + phis (iterated dominance
   frontier; PB zero-init seeds reads, never `undef`).
2. **instcombine** — constant folding (incl. bitcast); algebraic identities (x+0,
   x*1, x*0, x^x, absorption, x+x→shl, x*-1→-x, double negate, add/sub cancellation);
   strength reduction (`x*2^k→shl`, unsigned `x/2^k→lshr`, `x MOD 2^k→and`);
   canonicalization (double-complement, constant reassociation through op chains,
   sub→add-of-negation, constant-to-RHS comparison swap, widened-bool collapse,
   `gep p,0→p`).
3. **sccp** — Wegman-Zadeck conditional constant propagation; deletes dead arms
   and unreachable blocks.
4. **correlate** — correlated value propagation (facts from `if (x==C)` into the
   guarded region).
5. **gvn** — dominator-scoped global value numbering (commutative-aware).
6. **memopt** — intra-block load/store forwarding (sound alias test).
7. **dse** — intra-block dead-store elimination.
8. **store-sink** — defer proven ordinary RAM stores past independent work, merge incoming
   stores at unconditional joins and sink unobserved frame stores to dominated dedicated loop exits.
9. **licm** — hoist loop-invariant, non-trapping computations into the preheader.
10. **dce** — remove unused side-effect-free instructions.
11. **ifconv** — if-conversion: collapse a simple diamond into `select`.
12. **simplifycfg** — trivial-phi elimination, single-predecessor merging, constant/
    identical-target branch folding, unreachable-block removal.

Module-level: **inliner** — inline direct calls to non-recursive single-block
callees (run between per-function rounds).

`IrConstFold` underpins folding: two's-complement wrap to the result width,
opcode signedness, and it **declines** anything undefined (division by zero,
`INT_MIN/-1`, out-of-range shifts, `x/0.0`, out-of-range float→int) so runtime
semantics and traps are never silently changed.

## LLVM emission (targeting beyond DOS)

`LlvmEmitter` renders the optimized IR as strictly-valid textual LLVM
(`float`/`double`/`x86_fp80`, `getelementptr i8` byte GEPs for scalar arrays and
`getelementptr <elem>` typed GEPs for pointer-element arrays, exact hex float
literals, optional target triple). The test suite feeds it to the real toolchain:
`llvm-as` accepts it and `llc` lowers it to native x86-64. That is the working
path off 16-bit DOS.

## Rendering the IR back to BASIC

`Emit/IrBasicWriter.cs` renders an `IrModule` as PowerBASIC source. The older `Emit/PowerBasic35Emitter.cs`
renders the bound **AST**, so it can only ever show a program as it was *written*; this one renders
the **IR**, so it shows a program as it will be *compiled* — after lowering, and after whatever the
optimizer did to it.

Control flow is emitted as labels and `GOTO`s rather than recovered into `IF`/`FOR` blocks: a basic
block **is** a label and a branch **is** a `GOTO`, so the translation is exact and needs no
structuring analysis that could be subtly wrong. SSA is destroyed the standard way, with each phi
copied on its incoming edges. An alloca whose address never escapes is recognised as the variable it
is; one holding several elements is an array, its subscript recovered by undoing the byte-offset
multiply the lowering built (which the optimizer may have turned into a shift). Anything it cannot
render **exactly** throws by name — approximate BASIC would make a round-trip failure ambiguous
between a bad pass and a bad rendering.

### What it is for: the observable contract

Byte-identity is the direct emitter's contract and always will be. Once the IR optimizer rewrites a
program, the only statement left worth making is that the rewritten program still *does* the same
thing — and rendering the IR back to BASIC is what makes that checkable, because it gives a pass a
before and an after that are both runnable programs.

`IrPassObservableEquivalenceTests` is that check: every pass in the standard pipeline is run **on its
own** (on top of mem2reg, without which most see nothing to do) over a set of ordinary programs, each
rendered and executed, and its output compared against the program compiled directly. A failure names
the pass rather than the pipeline. The whole pipeline and its idempotence are checked as well.

### Checking the OTHER four hundred optimizations

`IrPassObservableEquivalenceTests` covers the IR passes. `DirectOptimizerOnRenderedBasicTests` covers
the ones in `CodeGen/CodeGenerator.Optimize*.cs` — the optimizations that rewrite the program on its
way to machine code, and the ones the user's phrase "weave the BASIC code" names.

The lever is that the writer produces BASIC no person would write: every value in its own variable,
control flow as a mesh of labels and `GOTO`s, loops unrolled into straight lines, subscripts rebuilt
from byte offsets. Feeding that back through the front end and out through the direct emitter — once
with the optimizer **off**, once **on** — exercises those optimizations on shapes the hand-written
corpus never produces.

Three outputs must agree per program: the original compiled, the rendered BASIC unoptimized, and the
rendered BASIC optimized. The first pair catches a bad *rendering*; the second a bad *optimization*.
Keeping them apart is what makes a failure diagnosable. Currently **73 programs compared, 0
optimization disagreements**; the nine rendering disagreements are the writer's own gaps and are
listed by name with a diagnosis, so the list cannot grow unnoticed.

This found a real miscompile the first time it ran — not in a pass, but in the *direct* emitter: an
`ELSEIF` condition was being folded against the value lattice of the `THEN` arm it followed. The direct
emitter has since been retired; `PowerBasic.Compiler.Tests/CodeGen/ElseIfProgramPointTests.cs` keeps the
regression.

### The bar for retiring `PowerBasic35Emitter`

`PowerBasic35Emitter` is not a pretty-printer — it is a **pb36 → pb35 down-translator**, and its contract is
that the rendered text is a program *the pb35 front end accepts*. That is the bar the IR writer has
to clear, and it is now measured: `Write_GivenTheCorpus_ThenWhatItRendersRebindsUnderPb35` renders
every corpus module, re-parses and re-binds the output under pb35, and requires zero errors.
Currently **94 modules re-bind, 0 rejected** — and each program is lowered in the dialect it was
*written* in, not all as pb36. That is the IR earning its keep as more than a code generator: a
GW-BASIC, QuickBASIC, PDS or Turbo Basic program goes in, and PowerBASIC 3.5 the front end accepts
comes out. Compiling a qb45 program *as* pb36 would compare two different languages; lowering it as
qb45 and rendering pb35 is a translation.

Rendering and re-binding are counted apart on purpose: a module the writer *refuses* is a known gap,
while one it renders into text pb35 *rejects* is a bug, and one number would let the second hide
behind the first.

A `TYPE` variable needs no `TYPE` declaration to be rendered. It lowers to one byte blob written and
read at constant offsets with each field's own width, and the writer gives **each field its own
variable** — scalar replacement, exact as long as the fields do not overlap and the blob's address
never leaves it. What a reader of the rendered program needs is a program that computes the same
thing, not the record layout it came from.

What `PowerBasic35Emitter` still does that the IR writer cannot: reproduce *runtime* dialect quirks that pb35
source has no way to express — the CP/M `^Z` QuickBASIC 1.0–3.0 write at the end of a sequential
`OUTPUT` file is the clearest one. Those are not lost in lowering; they are simply not expressible in
the target language.

`IrBasicWriterCensusTests` reports how much of the corpus renders (currently **173 of 218**
functions) and ranks what does not, which is the distance still to go before `PowerBasic35Emitter` can be
retired. It cannot be retired yet: it also renders declarations, `TYPE`s and procedure signatures
from the original `CompilationUnit`, and carries the binder's pb36→pb35 desugaring, none of which the
IR writer has.

## Roadmap

- the constructs that still decline: `PRINT USING`/`LPRINT`, `LSET`/`RSET`,
  `HEX$` with a digit count, parts of the `CommandStmt` family, and inline
  assembly (target-specific by definition - it will never lower).
  `ARRAY SORT` / `ARRAY SCAN` lower over a STATIC one-dimensional array; a dynamic
  one still declines, because its elements live in the far array heap whose segment
  is a runtime cell rather than the DS or SS an IR pointer carries, so there is no
  descriptor to build for it. `COLLATE` declines with it: the table is an owned
  handle the parameter block would have to hold across the call and release after;
- the constructs that still decline: `ArraySortStmt`, `PUT$`,
  `IrFarPtr` (a `DIM … AT` element - a far pointer has no BASIC spelling other than the
  declaration it came from), `HEX$` with a digit count, parts of the `CommandStmt` family,
  and inline assembly (target-specific by definition - it will never lower).
  `PRINT USING` lowers both literal and runtime format expressions, cycling the mask
  when more values remain. The existing `rt_usefmt` renders `#` digit runs, an optional `.`
  fraction and commas inside the run; see [runtime masks](PRINT-USING.md). `$$`, `**`, `+`, `^^^^` and the `&` / `\ \` string
  fields are literal text on the direct path too, so both emitters print them verbatim;
  `TryLowerModule(model, out var reason)` reports which one a program hit, and
  `pbc --emit-c` / `--emit-llvm` print it;
- a native IR → x86-16 back end that reproduces byte-identical output for a
  subset (the fidelity proof that would let the IR augment the direct emitter);
- wire the IR into the production pipeline behind the byte-identical harness.

## Metastatements

A metastatement is a compile-time directive, and most carry no runtime semantics for a
target-independent IR — they steer the *direct* emitter's policy or its target, which each IR back
end decides for itself. `$OPTIMIZE` and `$CPU` are therefore ignored by the lowering. Declining on
them was costing the IR path most of the corpus for no reason: they are the majority of every
metastatement in the battery, and accepting the two of them took the corpus from **40 to 78 of 162
programs** lowering.

`$ERROR <kind> ON` is the one that is not policy: it arms real traps, and the lowering emits them.
Anything unrecognized still declines, so a directive that gains semantics later is refused by default
rather than ignored by accident — silently dropping a trap is a miscompile, not a missing
optimization.

| arm | what it raises | where |
|---|---|---|
| `BOUNDS` | Error 9 on a subscript outside its dimension | every array index, static or dynamic |
| `OVERFLOW` | Error 6 when integer `+`, `-` or `*` wraps | every checked arithmetic node |
| `NUMERIC` | Error 6 when a `FOR` counter wraps past its own range | the counter increment, and nowhere else |

The direct emitter reads the overflow flag straight off the `ADD`/`SUB`/`IMUL` it has just written —
a `JNO` over a call to `rt_raise`. A target-independent IR has no flags register, so the same question
is asked in arithmetic every back end already has:

- `+` and `-` use the textbook sign rule, which is **exact in the operand's own width**: an addition
  overflows exactly when both operands share a sign the sum does not (`~(l^r) & (s^l) < 0`), and a
  subtraction exactly when they differ in sign and the difference takes the subtrahend's
  (`(l^r) & (s^l) < 0`);
- an unsigned type has no overflow flag either — its wrap is a *carry*, which is one unsigned compare
  (`s < l` for `+`, `l < r` for `-`);
- a multiply has no such rule, so it is computed one width up, where the product is exact, and
  range-checked before being truncated back.

A dynamic array's bounds are not in its type — a `REDIM` decides them at run time — so the check reads
the same descriptor slots the address arithmetic reads: the lower bound directly, the upper one
reconstructed as `lo + size - 1`.

## Error handling: the edge the CFG cannot show

`ON ERROR GOTO` writes a code address into a runtime cell, and a fault **anywhere** afterwards — deep
inside a runtime routine, where this compiler emitted no instruction at all — restores the armed frame
and lands on that address. The edge is real at run time and has no representation as a CFG edge,
because its source is "any point in the armed region".

Two things follow, and they are the whole design.

**The handler is named by `IrBlockAddress`** — LLVM's `blockaddress`. Arming is a call to an `rt_`
intrinsic the back end expands *in place* rather than a real call, because it captures the current
`BP` and `SP`; a call would capture its own.

**The function is marked `IrFunction.HasErrorHandler`, and the optimizer does not touch it.** Every
pass in the pipeline reasons from the CFG, and on such a function the CFG is missing its most
important edge: the handler looks unreachable and gets deleted, or a variable the handler reads looks
like it can only hold the value arriving on the fall-through. Both conclusions are wrong and both are
silent. `IrPassManager.Run` and `IntegerRecovery.Run` carry the guard themselves, so no individual
pass has to remember it — one place to be right instead of a dozen. It is the identical trade the
direct emitter makes, where `_trackResume` switches its optimizations off wholesale.

`RESUME <label>` names its destination and is an ordinary branch. `RESUME` and `RESUME NEXT` go back
to a statement the *fault* chose, so each statement publishes its own start and successor addresses
(`rt_resume_mark`, a pair of block addresses) exactly as `_trackResume` does — which is also why they
cannot be IR branches: the destination is a value in a runtime cell, so the runtime performs the jump
and the call never returns.

The statement can be in another procedure than the handler (#965), and then its addresses are of no use
without the frame it ran in. In a program with a `RESUME`, `RESUME NEXT` or `ON ERROR RESUME NEXT`
(`IrModule.ResumesInProcedures`) every procedure of the main segment therefore publishes its statements,
and `rt_resume_frame` publishes its `BP` and `SP` with them; it keeps its caller's four cells and puts
them back on return (`IrLowering.ResumableFrames.cs`). `rt_raise` latches statement and frame together,
and `RESUME` goes back to both. Three things follow:

- **The handler runs below the frame that failed.** Restoring the armed `SP` would let the handler
  overwrite the procedure it is about to resume, so a handler armed in a body that says `RESUME` or
  `RESUME NEXT` stores 0 in `rt_onerr_sp`, which means "keep the stack as the fault left it". `TRY` and
  a body that only ever resumes at a label keep their armed `SP`.
- **`RESUME <label>` and a return from the handler's body give the frames up**: only then do the
  procedures in between release what they own (`rt_unwind_to`), and the stack goes back.
- **Every publishing function leaves the optimizer** (`IrFunction.PublishesStatements`), since each of
  its statements is a way in. A LONG that the optimizer would have proved to fit a word argument is
  narrowed by `WordArgumentSaturation` instead: a value outside the word becomes the nearest word.

A procedure in a far `$SEGMENT`, or in a unit compiled without a `RESUME`, publishes nothing, and its
caller's call is then the statement that failed.

`EXIT FAR` is the same design under another name, and reuses it rather than inventing a second one.
It is **not** a far return: `EXIT FAR AT label` records an unwind point (`rt_efar_arm`, taking the
landing block's `IrBlockAddress`) and a bare `EXIT FAR` anywhere afterwards, at any call depth, puts
that frame back and jumps there (`rt_efar_go`, a call that never returns, followed by `unreachable`).
Every frame in between is abandoned rather than unwound. Arming is an in-place intrinsic for the
reason arming a handler is — it captures the *current* `BP` and `SP` — and the function that arms is
marked `HasErrorHandler` for the reason a handler's is: its landing block has an incoming edge the CFG
does not show. The function that only *fires* one needs no mark, because it never lands anywhere.

`ERR`, `ERL` and `ERADR` bind to no variable, so a handler naming one arrives at the lowering as an
unbound name; they read `rt_err` / `rt_erl` / `rt_eresume`, named exactly as the runtime labels them
so the back end's data-cell bridge resolves them to the very storage the direct emitter uses.

## Float to integer: two conversions, not one

BASIC **rounds** a real on its way into an integer variable — `n% = 2.7` is 3 — while a C cast and
LLVM's `fptosi` both truncate. The IR therefore has to say which it means, and
`IrCastOp.FPToSIRound` is a separate operation from `FPToSI`:

| operation | meaning | emitted by | native | C | LLVM |
|---|---|---|---|---|---|
| `FPToSI` | truncate toward zero | `FIX`, `INT` | (declines) | `(int)x` | `fptosi` |
| `FPToSIRound` | round to nearest, ties to even | assignment to a signed integer variable, `CINT`/`CLNG` | `FISTP` through a dword cell | `(int)llrint(x)` | `llvm.rint` then `fptosi` |
| `FPToUI` | truncate toward zero, unsigned | (nothing today) | (declines) | `(unsigned)x` | `fptoui` |
| `FPToUIRound` | round to nearest, ties to even, unsigned | assignment to a `BYTE`/`WORD`/`DWORD` variable, `CWRD`/`CDWD` (`CBYT` is a `CINT`, QUIRKS.md) | `FISTP` through a cell one size larger | `(unsigned)llrint(x)` | `llvm.rint` then `fptoui` |

The two disagree on every value with a fraction, which is the kind of difference that shows up as a
wrong number in program output rather than as a crash — the IR path used to emit the truncating one
for both. Nothing names a rounding *mode*: nearest-ties-to-even is where the runtime leaves the x87
control word, and it is what `llvm.rint` follows under the default mode, so the paths agree without
having to be told.

**The unsigned row is the same lesson, learned twice.** Splitting the signed pair left the unsigned
one unsplit, so an assignment to a `BYTE` lowered to the *truncating* `FPToUI` — and the three back
ends then disagreed about what that meant. The x86-16 selector answered it with `FISTP`, which
rounds, so it was right by accident; a C cast and `fptoui` did what the opcode said and answered 3
where PowerBASIC answers 4. Genuine PBC 3.5 rounds a real into a `BYTE`, a `WORD` and a `DWORD`
exactly as it rounds one into an `INTEGER` — nearest with ties to even, oracle-verified across the
boundaries in `tests/diff/DIFF117.BAS` (0.5 → 0, 1.5 → 2, 2.5 → 2, 3.5 → 4, 100001.5 → 100002).

It hid because **no routed-vs-direct comparison in this repository could see it**: both sides of one
are x86-16, and both round. `tests/UNSIGN.BAS` is the program that can — it has a golden output, so
`CBackendTests` builds it through the C back end and diffs it against the DOS one, and it reports
` 1 1 1 2` against ` 2 2 2 2` the moment the rounding is taken back out. There was no such program
before, in a corpus of 22 battery programs and 114 differential ones.

`IntegerRecovery` accepts both spellings as the closing conversion of a float-shaped integer tree.
Whether it rounds or truncates cannot matter there — the recovered tree is integer-valued either way.

## FOR over a float counter

`FOR x! = a TO b STEP c` lowers to the integer loop's block structure with float operations in place
of the integer ones: an ordered compare (`Fole` ascending, `Foge` descending, both when the step's
sign is only known at run time) and `FAdd` for the step.

Two things are deliberately not done. The loop is **not** rewritten into an integer one when the
bounds look whole — a float counter *accumulates* its step, which is why `FOR x! = 0 TO 1 STEP .1`
runs nine times rather than ten, and reproducing that is the point of a fidelity compiler. And the
predicates are the *ordered* ones, so a NaN bound exits the loop instead of spinning — which is what
comparing on the x87 does.
