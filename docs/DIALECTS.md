# PowerBASIC/DOS dialect matrix

Sources: PowerBASIC.GER FAQ (pbhq.de, sections 1.6–1.8), the PB 3.5 README
("What's New in PowerBASIC 3.5"), the PB statement reference (manmrk pbs.htm),
and the original PB 3.5 Reference/User guides. The compiler selects a dialect
via `--dialect tb10|tb11|pb20|pb21|pb30|pb31|pb32|pb35|pb36` (default `pb35`; `pb36` is
the language-extension superset that adds new syntax and presets the optimizer on
- the optimizer itself is a separate, dialect-agnostic axis, see docs/PB36-OPTIMIZER.md);
features below
are rejected with a diagnostic when used under an older dialect, and the
selected dialect also **re-enables that version's documented bugs**
(docs/QUIRKS.md - bug compatibility is part of dialect fidelity).

Related documents: docs/BASIC-FAMILY.md (cross-dialect matrix for GW-BASIC,
QuickBASIC, QBasic, Turbo Basic & friends - groundwork for cross-compiling
those dialects), docs/PB36.md (an envisioned `pb36` successor dialect - new
language features, with the dialect-agnostic optimizer preset on), and
docs/CONFORMANCE.md (positive, negative, genuine-syntax-oracle and runtime-oracle
coverage requirements).

## Baseline (PB 2.0/2.1, Turbo Basic lineage)

Core BASIC: suffixes `% & ! # $`, control flow, GOSUB, DEF FN, static/dynamic
arrays, sequential/random/binary files, inline `$INLINE` byte lists, units
(.PBU) and chains (.PBC), EXT (80-bit) floats, FLEX strings, BCD types
(`@`/`@@` — FIX/BCD), event trapping, $-metastatements (COM, COMPILE, CPU
8086/286, DEBUG, DIM, DYNAMIC/STATIC, ERROR, EVENT, FLOAT, IF/ELSE/ENDIF,
INCLUDE, LIB, LINK, OPTIMIZE, OPTION, SEGMENT, SOUND, STACK, STRING).
PB 2.x has **no** inline `!` assembler statements ($INLINE bytes only), no
unsigned types, no QUAD, no pointers, no UNION, no 80386 codegen.

## PB 3.0 (1993)

- Inline assembler (`!` statements), 80386 codegen ($CPU 80386)
- Unsigned types BYTE `?`, WORD `??`, DWORD `???`; QUAD `&&` (8-byte signed)
- TYPE/UNION user-defined types, arrays as fields
- HUGE arrays (dynamic, > 64 KiB conventional memory)
- DECLARE with parameter lists; SHARED/LOCAL/STATIC discipline; $DIM ALL/ARRAY
- VARPTR/VARSEG/STRPTR/STRSEG/CODEPTR/CODESEG (unsigned results; see $OPTION SIGNED)
- REG/CALL INTERRUPT, SHIFT/ROTATE, BIT manipulation, MIN/MAX, VERIFY etc.

## PB 3.1

- TYPE/UNION variables comparable directly (`IF a = b THEN` on whole UDTs;
  memcmp semantics, only `=` and `<>`)
- Typed radix literals: suffix on the literal (`&HFFFF??` = 65535, `&HFFFF%` = −1)
- **Radix signedness rule** (verified against PBC 3.50, see QUIRKS): without a
  suffix the value's *bit length* selects the size (16/32/64) and the bits read
  SIGNED at that size — `&HFFFF` = −1 INTEGER, `&O177777` = −1 INTEGER,
  `&HFFFFFFFF` = −1 LONG; a leading zero digit reads unsigned and widens as
  needed (`&H0FFFF` = 65535 LONG); radixes carry up to 64 bits
- Equates (%CONST) widened to signed 64-bit range
- BIN$/HEX$/OCT$ accept 32-bit LONG values
- `ALIAS "external_name"` on SUB/FUNCTION (for .OBJ interop)
- `ANY` parameter type
- Inline-asm operand semantics tightened (see QUIRKS: 3.0 vs 3.1 asm difference)

## PB 3.2

- Data pointers: `DIM p AS INTEGER PTR`, dereference `@p`, pointer targets of
  any type incl. TYPE structures; `BYVAL p` override passes the target
- A TYPE field can point at the TYPE being declared or an earlier one (`nx AS Node PTR` inside
  `TYPE Node`); one declared later is Error 524. `rec.@field` dereferences a pointer field and takes
  no index. Pointers compare as their 32-bit values, with each other, a DWORD or 0, the null pointer
- Code pointers: `CALL DWORD`, `GOTO DWORD`, `GOSUB DWORD`
- STRPTR32 / VARPTR32 / CODEPTR32 (32-bit seg:offset results)
- LEN() of user-defined TYPE variables
- Underscores allowed in labels and variable names
- 16550 UART support ($COM buffers)

## PB 3.5 (12/1997)

- ASCIIZ strings: `DIM s AS ASCIIZ * n` (NUL-terminated fixed buffer)
- Arrays as UDT fields may have 1–2 static dimensions
- `&` as string concatenation operator
- `STRING PTR` legal inside TYPE/UNION
- `$ELSEIF` metastatement (note: real PBC accepts only a bare equate as the
  $IF/$ELSEIF condition — expressions raise Error 477)
- ASC statement (`ASC(s$, n) = code` — the position is mandatory, Error 411
  without it) and ASC/ASCII function start position
- REDIM PRESERVE (outermost bound only; original PBC does not support VIRTUAL arrays).
  This compiler additionally supports rank-one VIRTUAL preservation; see
  [PB36-LANGUAGE.md](PB36-LANGUAGE.md#memory-model-arrays-huge-virtual-ems-xms) for the extension.
- RND() and RND(a, z) → LONG in [a, z]
- TRIM$()
- Indexed pointers: `@p[i]` (zero-based, ignores OPTION BASE)
- **VIRTUAL arrays**: `DIM VIRTUAL x(…)` stored in **EMS**; LONG bounds; no
  dynamic/flex strings inside; `FRE(-11)` = free EMS bytes
- HUGE/VIRTUAL arrays take LONG indexes
- ERRCLEAR statement/function (synonym of old ERRTEST)
- CVI/CVL/CVS/CVD/CVE… optional start offset: `CVL(x$, 3)`; fewer bytes than the type needs from there on are error 5
- SIZEOF(var) (storage size; 2 for dynamic strings = the handle)
- STDIN n, s$ / STDIN LINE, s$ / STDOUT s$ [;] (redirectable standard I/O)
- CONSIN / CONSOUT (redirection status, −1/0)
- SETEOF #n (truncate at current position)

## PB 3.6 (envisioned superset)

`pb36` is a strict superset of `pb35`: every `pb35` program compiles unchanged
with byte-identical observable behavior, plus opt-in modern syntax (each construct
is rejected below 3.6 with a `requires PowerBASIC 3.6` diagnostic). Optimization is
a separate axis (`--optimize`, on by default for `pb36`). Overview in
[PB36.md](PB36.md), full detail in the [language reference](PB36-LANGUAGE.md). Language highlights
beyond 3.5:

- Declarations: `DIM x = v` / `DIM x AS T = v`, array-initializer literals
  (`{…}`, `lo TO hi`, `..arr`), object initializers (`NEW Udt { .f = v }`), `ENUM` blocks.
- Operators: compound assignment (`+= -= *= /= \= ^= &=`), short-circuit `IF()`
  ternary, `ANDALSO`/`ORELSE`, shift/rotate (`<< >> >>> <<> <>>`),
  scaled pointer arithmetic (`+*`/`-*`), from-end index `arr(^1)`.
- Procedures: expression-bodied `FUNCTION F() AS T = expr`, overloading, default &
  named parameters, nested local SUB/FUNCTION, lambdas/closures (`FUNCTION(a, b) = a + b`; `=>` stays `>=`),
  typed procedure pointers / named delegate types (`TYPE Cmp AS FUNCTION(...) AS T`).
- **Object model** (compile-time, no inheritance/vtables): `SUB`/`FUNCTION`/`PROPERTY
  GET`/`PROPERTY SET` members declared inside the `TYPE` block with the **`THIS`**
  receiver, lifted to procedures that take the instance BYREF. Auto-implemented
  properties (`PROPERTY GET/SET Name AS T`, no body → hidden backing field; `FIELD`/`VALUE`
  keywords; `= expr` one-liners). **Anonymous full properties** `PROPERTY Count AS LONG` →
  trivial getter + setter over one field. The optimizer **inlines any trivial method
  body** (accessor or hand-written) through the BYREF `THIS` receiver, purging it when
  every call inlines — no property-specific path. **Constructors**: a `SUB` named like the `TYPE`,
  invoked `p = Point(3, 4)`. **`READONLY` types** (`TYPE Point READONLY …`): fields
  settable only inside the constructor. **`OPERATOR` overloading** (`OPERATOR + (o AS Vec)
  AS Vec` with `THIS` the left operand and `FUNCTION = …` the result; resolved at compile time).
  **Bit-field members** (`Mode AS BIT * 3`, 1..64 bits): consecutive bit-fields pack densely
  into hidden containers (the smallest BYTE/WORD for fields of up to 16 bits, a DWORD or QUAD for
  wider ones, never straddling); reads desugar to shift-and-mask, writes to a neighbour-preserving
  read-modify-write, an out-of-range constant is a bind error — no new codegen. **Layout control**: `TYPE T PACKED` / `ALIGN n` /
  `SIZE n` and per-field `field AS T AT offset` (explicit field alignment, total size and
  byte-offset placement, with gaps/overlap) — pure binder layout, pb36-only.
- **Nullable types** (pb36): `DIM x AS T?` is a synthesized value + INTEGER `HasValue` flag;
  `x = v` / `x = NOTHING` / `x ?? d` (null-coalescing), with auto-unwrap to `.Value` in value
  contexts. `??` coalesces only with whitespace before it; glued (`w??`) it is the WORD suffix.
- **Compile-time generics** (monomorphized): generic types `TYPE Stack OF T …` and
  generic procedures `FUNCTION Max OF T (…) AS T` (type argument inferred from the
  call); each instantiation is vivified into concrete code at compile time (no runtime
  type info), so the object model and inliner apply per instantiation. See
  [generics](PB36-LANGUAGE.md#compile-time-generics).
- **Generators**: any module-level `FUNCTION` with `YIELD` becomes a first-class generator
  whose call returns an enumerator UDT (`.MoveNext`/`.Current`/`.Reset`, or `FOR
  EACH`); parameters and locals persist across suspensions. `YIELD` is supported in
  `FOR`/`WHILE`/`DO`/`IF`/`SELECT CASE`, a `FOR EACH` over another generator, and
  `TRY`/`CATCH`/`FINALLY` (the handler is saved in enumerator fields and re-armed per
  resume) — all flattened to a resumable state machine, including nested yielding `TRY`
  blocks with the innermost active handler restored on resume.
- Exceptions: `TRY` / `CATCH` / `FINALLY` (FINALLY on every path), with **filtered
  CATCH** — `CATCH <errnum>`, `CATCH WHEN <cond>`, `CATCH <errnum> WHEN <cond>` tried
  in order (the WHEN guard short-circuits on the number), an unfiltered `CATCH` as the
  catch-all, and re-raise to the outer handler (after FINALLY) when none match; plus
  **`DEFER`** (scope guards, LIFO, run on the fault path too).
- Functions: a `FUNCTION` may **return a TYPE by value** (`AS Point`) — struct return,
  written straight into the assignment target. **Tuples / multiple return**: `AS (LONG,
  LONG)` returns an anonymous tuple (fields `Item1`…`ItemN`); `q, r = f()` destructures it.
- Memory/control flow: `WITH … END WITH`, `FOR EACH v IN source` (array, slice
  or generator), XMS/EMS array storage classes (`XMS` currently uses the EMS-paged allocator).

## Family gates: what the Microsoft lineage never had

The two lineages share the `Dialect` value space without sharing an order, so availability is gated
per family (`DialectFacts._gates` for Borland, `_microsoftGates` for Microsoft; a feature listed in the
first and absent from the second is unavailable in *every* Microsoft dialect). These are the
statement-level ones, all of them found by `StatementSurfaceCensusTests` compiling every form under
every dialect and comparing against the researched matrix:

| Feature | Borland from | Microsoft |
|---|---|---|
| `INCR` / `DECR` | TB 1.0 | never |
| `DELAY` | TB 1.0 | never (Microsoft has only `SLEEP`) |
| `SHARED` / `STATIC` / `LOCAL` in a DIM type clause (`DIM x AS SHARED t`), each for its own variable only | TB 1.0 | never - Microsoft spells it `DIM SHARED x` |
| `DIM SHARED x` (the Microsoft spelling) | **never** - PBC 3.0 and 3.5 answer "Variable expected" at the `SHARED` | QB 1.0 |
| `PUBLIC` / `EXT` storage | TB 1.0 | never |
| the extended numeric DEFtypes (`DEFEXT`/`DEFFIX`/`DEFBCD`/`DEFFLX`) | TB 1.0 | never - EXT/FIX/BCD/FLEX are PowerBASIC's alone |
| `REG` | PB 3.0 | never |
| `SHIFT` / `ROTATE` **statements** | PB 3.0 | never |
| `UNION` | PB 3.0 | never - QB 4.0 brought `TYPE` but not the overlapping variant |
| `ERRCLEAR` | PB 3.5 | never |
| `QUAD` (`DEFQUD`) | PB 3.0 | never |
| `LONG` (`DEFLNG`, `AS LONG`, the `&` suffix) | TB 1.0 | **QB 4.0**, with `CLNG`/`CVL`/`MKL$` - BASCOM 1.00, QB 2.00 and QB 3.00 take those three as plain variable names, and BASICA and GW-BASIC have only INTEGER/SINGLE/DOUBLE/STRING |
| `REDIM PRESERVE` | PB 3.5 | **PDS 7.0** - plain QuickBASIC `REDIM` never preserved |
| `TYPE ... END TYPE` | PB 3.0 | **QB 4.0** |

`DIM SHARED x` (the Microsoft spelling) is refused in every PowerBASIC / Turbo Basic dialect,
pb36 included: genuine PBC 3.0 and 3.5 stop at the `SHARED` with "Variable expected", while QB 4.5
and PDS take it. Write PowerBASIC's `DIM x AS SHARED t`, or compile the QuickBASIC program with
`--dialect qb45` (#961).

Note that the `SHIFT`/`ROTATE` **statements** (PB 3.0) and the `<<` / `>>` **operators** (PB 3.6) are
different features that spell the same idea fifteen years apart.

## Data types (PB 3.5 full set)

| Type | Keyword | Suffix | Size | Notes |
|------|---------|--------|------|-------|
| Byte | BYTE | `?` | 1 | unsigned |
| Word | WORD | `??` | 2 | unsigned |
| Integer | INTEGER | `%` | 2 | |
| Double word | DWORD | `???` | 4 | unsigned, **no overflow checking ever** |
| Long | LONG | `&` | 4 | |
| Quad | QUAD | `&&` | 8 | signed 64-bit |
| Single | SINGLE | `!` | 4 | |
| Double | DOUBLE | `#` | 8 | |
| Extended | EXT | `##` | 10 | x87 native |
| BCD fixed | FIX | `@` | 8 | ±9.99e±63, `pbvFixDigits` fraction digits |
| BCD float | BCD | `@@` | 10 | |
| Pointer | <type> PTR | | 4 | seg:off, `@p` deref, `@p[i]` index |
| Dynamic string | STRING | `$` | 2 (handle) | ≤ 32750 bytes, see $STRING |
| Flex string | FLEX | `$$` | | dynamic structure |
| Fixed string | STRING * n | | n | |
| ASCIIZ | ASCIIZ * n | | n | NUL-terminated (3.5) |

DEFtype forms: DEFINT, DEFLNG, DEFQUD, DEFSNG, DEFDBL, DEFEXT, DEFFIX,
DEFBCD, DEFSTR, DEFFLX. Conversions: CINT, CLNG, CQUD, CSNG, CDBL, CEXT,
CFIX, CBCD, CBYT, CWRD, CDWD.

PB-Compiler implementation notes: QUAD values ride the x87 stack; `\`, MOD,
AND/OR/XOR/NOT/EQV/IMP and SHIFT/ROTATE run through memory-based 4-word
routines (DIFF15). FIX stores as a scaled int64, BCD as x87 EXT; both compute
as EXT and print byte-identically to genuine PBC (DIFF16, divergences in
QUIRKS.md). HUGE arrays allocate conventional memory via DOS 48h with
segment-stepping element access, VIRTUAL arrays live in EMS (int 67h, page
pair mapped around each access), ABSOLUTE arrays map `AT segment`, and REDIM
PRESERVE keeps the contents prefix (all DIFF17). HUGE/VIRTUAL and pb36 EMS/XMS support
multiple dimensions in first-subscript-fastest order; dynamic strings inside them remain unsupported.

## Array allocation classes (DIM [class] a(bounds) [AS type] [AT seg])

- **STATIC** — compile-time, ≤ 64 KiB, constant bounds
- **DYNAMIC** — run-time, ≤ 64 KiB; implied by non-constant bounds, COMMON,
  LOCAL, flex element type, REDIM, or multiple DIMs
- **HUGE** — dynamic, any amount of conventional memory, LONG bounds
- **VIRTUAL** — dynamic, stored in **EMS**, LONG bounds (3.5)
- **ABSOLUTE** — mapped at a fixed address (`AT segment`), e.g. video memory; an explicit
  `DIM ABSOLUTE` without `AT segment` is a compile-time error, not an implicit
  mapping at segment zero. An explicit `AT 0` is distinct and remains valid.

Bounds: 1–8 dimensions, `lower TO upper` (or `lower:upper`), INTEGER range
except HUGE/VIRTUAL (LONG).

## Whole-record values and absolute-array edge cases (#598)

**Must:** Within the existing addressable, fixed-size TYPE/UNION subset, copy
the complete packed record, and compare equal-sized instances of the same
declared type byte-for-byte (`=` and `<>`, returning -1 or 0). A record's
storage may be a variable, an array element, a nested record field, an element
of a record's array field, or a supported typed pointer dereference. The
storage form must not change the result. Preserve the existing address-space
and pointer restrictions.

Probe programs (see `BackendUdtEdgeCaseTests`):

- Given two records with distinct fields and a containing record with sentinel
  fields, when a whole nested record is assigned and compared, then all of its
  bytes are copied, the sentinels are unchanged, and changing a copied field
  makes the records unequal.
- Given a record containing a record array, when its indexed elements are used
  as copy sources, destinations and equality operands, then the selected
  element is used, not the containing record or a neighbouring element.
- Given a typed pointer formed from `VARPTR32` of a record or near record array,
  when `@p` or `@p[i]` is copied or compared, then the operation uses the
  addressed whole record, with indexing scaled by record size.
- Given an explicit ABSOLUTE declaration with no AT clause, when it is bound
  at module or procedure scope, then the compiler diagnoses the missing
  segment even if the array is never accessed. An explicit AT clause is
  accepted as before.

**Should:** Verify raw and optimized IR and the DOS backend against constructed
expected values; retain separate oracle validation against PBC 3.50 when
available. **Won't:** Introduce new pointer representations, change the
existing comparison operators, or infer a missing segment.

Basis: the existing packed-record and array-view contracts in this document
and [IR.md](IR.md); the historical
[PowerBASIC FAQ](https://www.pbhq.com/pbfaq/english/pbfaq01.html) documents TYPE
array members and typed pointers. No external implementation code is reused.
The exact legacy diagnostic for an omitted AT clause is not yet oracle-verified.

## PBC.EXE switches (3.5)

```
-CE *compile to .EXE   -CU .PBU   -CC .PBC(chain)
-ODA declare arrays    -ODV declare vars/arrays
-OD attach PBD info    -OG gosub preserve  -OM map file
-OP path in unit dbg   -OU unit full debug -OZF *optimize faster
-RExxx find rt error   -ES stack test  -EB bounds  -EO overflow  -EN numeric
-FEMU *emulated float  -FNPX 87 float  -FP procedural float
-G86 *8086  -G286  -G386
-LS *serial  -LP *printer  -LB *ctrl-break  -LG *graphics  -LC *CGA
-LE *EGA  -LV *VGA  -LH *Hercules  -LA all  -LI interpreted print
-LF full float emulate
-DExxx exe dir  -DUxxx unit dir  -DSxxx source dirs  -DLxxx link dirs
```

## Notable runtime architecture facts (from the reference)

- PRINT writes **directly to video memory**, not DOS handles; only STDOUT/
  STDIN/PRINT# are redirectable (differential tests must compare via files).
- $STRING n selects string-segment granularity: 1006/2030/4078/8174/16366/
  32750 usable bytes per allocated segment (default 32750).
- Internal procedures callable from inline asm (string manager ABI):
  GetStrAlloc/GET$ALLOC, GetStrLen/GET$LEN, GetStrLoc/GET$LOC,
  RlsStrAlloc/RLS$ALLOC, ArrayCalc, ArrayInfo, SetOnExit, SetUevent.
  String variables hold 16-bit handles (`! mov AX, x$` loads the handle).
- Internal variables (read via name): pbvScrnCols, pbvScrnRows?, pbvHost,
  pbvBinBase, pbvDefSeg, pbvScrnBuff, pbvSwitch, pbvVTxtX1/Y1/X2/Y2,
  pbvRestore, pbvFixDigits.
- $OPTION SIGNED makes the *PTR/*SEG functions return signed ints
  (implemented in the binder; CODEPTR/CODESEG included).
- $ERROR BOUNDS/NUMERIC/OVERFLOW/STACK insert runtime checks (PBC switches
  -EB/-EN/-EO/-ES preset them for every back end, through
  SemanticModel.DefaultRuntimeChecks; a $ERROR metastatement in the source
  overrides the preset either way - not yet oracle-verified against PBC.EXE):
  BOUNDS -> error 9 on out-of-range indexes,
  OVERFLOW -> error 6 after signed INTEGER/LONG add/sub/mul, NUMERIC ->
  error 6 when a FOR counter wraps at its type boundary, STACK -> error 201
  from the SP headroom probe at procedure entry ($STACK n sets the probe
  base). Default state is all OFF: overflow wraps silently and FOR loops at
  the type maximum loop forever - see QUIRKS (DIFF18/DIFF19). Genuine PBC
  requires the $ERROR metastatements before executable code (Error 506);
  PB-Compiler additionally allows lexical mid-module toggling (a superset).
- $OPTION CNTLBREAK ON|OFF installs an int 23h handler (OFF ignores
  Ctrl-Break, ON terminates through the runtime exit); $OPTION GOSUB is
  accepted and recorded (the GOSUB stack survives ON ERROR unwinding by
  construction - the handler restores the SP captured at ON ERROR time).
- $OPTIMIZE SIZE|SPEED (-OZF selects SPEED; one per module, duplicates are
  diagnosed). SPEED changes two code shapes: INTEGER multiplies by powers of
  two inline as shifts, and `v = v +/- const` on a direct cell folds into one
  ALU instruction. Both modes are oracle-verified observably identical
  (DIFF18 runs under $OPTIMIZE SPEED; the other batteries under SIZE).
- $STRING n caps the length of one dynamic string at the documented usable
  bytes (1006/2030/4078/8174/16366/32750); exceeding it raises error 15
  (oracle-verified, DIFF20). The storage stays our single far heap - only the
  observable limit follows the segment granularity. A string literal, the
  literal text of an interpolated string or a DATA item longer than 32750
  characters can never become a value, so the front end rejects it at its
  source position; a compile-time concatenation that would pass the limit
  stays a runtime join and raises error 15 there.
- CHAIN file$ transfers control via DOS EXEC and carries COMMON scalars and
  dynamic strings through a `PBCHAIN.$$$` temp-file handoff in declaration
  order (the stable cross-image layout); RUN file$ transfers without COMMON.
  `$COMPILE CHAIN` emits the same MZ image with a .PBC extension. Targets
  without an extension default to .PBC; genuine PBC also chains to .EXE
  (DIFF21). COMMON arrays across CHAIN are diagnosed as unsupported.
- The MZ header caps MAXALLOC at the actually used paragraphs, so DOS 48h
  allocations (HUGE), EMS handles and SHELL/EXECUTE/CHAIN child processes
  have the rest of conventional memory available.
- FRE reports PB-Compiler's own memory, not PBC 3.50's: `FRE(-1)` the largest
  DOS block a dynamic array can still get, `FRE(-2)` the stack above the `$STACK` threshold, `FRE(0)`/`FRE(s$)`
  the compacted string segment, `FRE(-11)` free EMS. Output that prints FRE
  differs from PBC by design (QUIRKS.md, #973).
- Every dynamic array is a DOS block of its own (`rt_blk_alloc`/`_free`/`_resize`
  over INT 21h 48h/49h/4Ah, zero-filled): up to 65535 bytes each, as many as
  conventional memory holds. Past one segment is error 9, out of memory error 7.
  Arrays of an ARENA stay in the arena's heap (#954).
- FIELD #n binds dynamic-string windows onto RANDOM records: bare GET/PUT
  move the record through them (512-byte record cap, 32 entries); LSET/RSET
  justify into both dynamic and fixed strings (DIFF20/DIFF14).
- ERL returns the most recently executed numeric line label (tracked inside
  error-handling scopes; alphanumeric labels do not count). In a Microsoft
  dialect it is the line of the last error and the handler's own lines leave it
  alone (MSERL). ERDEV/ERDEV$ are stubs (0 / "").
