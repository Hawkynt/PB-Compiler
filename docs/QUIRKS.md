# PowerBASIC quirks and bug-compatibility notes

Documented oddities of the real compilers (PowerBASIC.GER FAQ, pbhq.de,
sections 2.x), and what PB-Compiler does about each.

**Policy (since the dialect wave): quirks are a function of `--dialect`.**
Under the default `pb35` the compiler behaves like genuine PBC 3.50
(byte-exact, oracle-verified). Under an older `--dialect` it additionally
**replicates that compiler's documented bugs**, so old sources behave exactly
as they did — version-specific bugs are *features* of the selected dialect.
Quirks whose precise wrong behavior is not documented well enough to clone
safely are listed as **pending oracle**: they activate once a genuine binary
of that version lands in `tools/<dialect>/` and a `tests/diff/<dialect>/`
battery pins the behavior (the harness picks both up automatically;
`tests/diff/pb30/QUIRK30.BAS` runs against a genuine PBC 3.0c in
tools/pb30/ - byte-identical as of the first oracle run).

| # | Quirk (versions) | Our behavior |
|---|------------------|--------------|
| 2.1/2.2 | `w?? = &HA000` overflowed in 3.0 (radix read as signed); 3.1+ honors a leading zero (`&H0A000`) as unsigned | **Dialect-emulated, oracle-verified vs genuine PBC 3.0c**: `--dialect pb30` and older read every radix literal signed (`&H0A000` = −24576, `&H0FFFF` = −1); pb31+ honor the leading zero (`&H0A000` = 40960 LONG) |
| 2.3 | DWORD never gets an overflow test, any version | Same: no overflow checks on DWORD arithmetic (all dialects) |
| 2.8 | "Fixup Overflow" when >64 KiB code from units in one segment | Same diagnostic at link time (64 KiB guard on the main segment); foreign far segments beyond it link in their own paragraphs (LINKER.md "Multi-segment images"); multi-segment BASIC code planned (PB36-OPTIMIZER.md C4) |
| 2.9 | ASCII-154 after a remark inside inline asm breaks the parser (3.0) | **Pending oracle** (currently parses fine in all dialects) |
| 2.21 | Inline-asm operand semantics changed 3.0→3.1 (variable references) | 3.1+ semantics in all dialects (variable = memory cell, BYREF param = pointer slot); `--dialect pb30` emits a once-per-program warning that 3.0 semantics are not replicated — **pending oracle** |
| 2.24 | PRINT bug in 3.2 | **Pending oracle** (wrong behavior not specified precisely enough); 3.5 behavior in all dialects |
| 2.26 | Constant folding of `%k = -20-4` wrong in 3.0–3.2 | **Dialect-emulated, oracle-verified vs genuine PBC 3.0c**: a leading unary minus binds the whole additive chain, `%k = -20-4` = −16 (= −(20−4)); pb35/pb2x fold correctly (−24) |
| 2.27 | ROTATE on QUAD wrong in 3.0/3.1 (fixed 3.2) | Fixed (3.2+) behavior generated for all dialects (DIFF15); the 3.0/3.1 wrong rotation is **pending oracle** |
| 2.28 | FOR/NEXT increments **then** tests: a loop `FOR b? = 1 TO 255` wraps and never exits unless $ERROR NUMERIC is on | Replicated faithfully (DIFF18): counter arithmetic runs at the counter's own width, so BYTE/WORD counters wrap; with `$ERROR NUMERIC ON` the wrap raises error 6 (DIFF19) |
| 2.29 | `STEP -1` with unsigned counters underflows the same way | Oracle-corrected (DIFF18): an unsigned counter reads `STEP -1` as its unsigned bit pattern (65535), making the loop ascending - `FOR w?? = 2 TO 0 STEP -1` never enters the body |
| 2.30 | `VARPTR32(x) + n` miscomputed in 3.2 (fixed 3.5) | Fixed behavior; **pending oracle** for pb32 emulation (wrong result undocumented) |
| 2.31 | KEY ON line-25 protection missing since 3.x | Row 25 not specially protected (matches 3.x) |
| 2.34 | SWAP of UDT array elements with variable index swaps wrong cells (3.0–3.2) | Fixed behavior; **pending oracle** for pb30–pb32 emulation (which wrong cells is undocumented) |
| 3.1 | BIN$/HEX$/OCT$ accept 32-bit LONG values only since 3.1 | **Dialect-emulated, oracle-verified vs genuine PBC 3.0c**: pb30 and older render 16 bits (`HEX$(-1)` = `FFFF`, `OCT$(-1)` = `177777`); pb31+ render 32 |
| — | PRINT goes directly to video memory; only STDOUT/PRINT# redirect | Our PRINT currently writes via DOS (redirectable, like QB). Divergence documented; STDOUT/STDIN provided for the portable path. Differential tests compare via files. |
| — | `TAB(n)` with the column already past `n` starts a new line and pads to `n`; `n` outside 1 to 256 counts as 1 | Same, on the screen, in files and on every target. PBC also takes a screen column modulo the 80-column width; ours isn't, so `TAB(100)` on the screen differs |
| — | BINARY files count `GET`, `PUT` and `SEEK` positions from 0, RANDOM files their records from 1; a position in front of the file is error 63. `LOC` is the last record of a RANDOM file, the byte of a BINARY one and the 128-byte block of a sequential one; `SEEK(n)` is where the next `GET` or `PUT` goes | Same on every target (#1005). On the C64 a sequential file has no position |
| — | A statement that does not go with the file's mode is error 54: `INPUT$`, `LINE INPUT #`, `INPUT #`, `PRINT #` and `WRITE #` on BINARY, `GET$` and `PUT$` on anything else, `GET` and `PUT` on a sequential file, reading an OUTPUT file or its `EOF`, writing an INPUT file | Same. `LINE INPUT #` and `INPUT #` on BINARY are 208 in some programs under PBC, 54 always here |
| — | A RANDOM file moves on by whole records however short the variable; a variable longer than the record is error 59. A `GET` past the end fills with zeros, and `EOF` of a RANDOM or BINARY file is true only after such a `GET` | Same |
| — | `INPUT$(n, #f)` reads all `n` characters or raises error 62 with the file where it was; a negative `n` is error 5 | Same. Across a 128-byte block of the file PBC stays at the block instead of going back; ours always goes back |
| — | `FIELD` past the record is error 50 and leaves the variable; every `FIELD` statement starts at the front of the record, so two of them overlay each other in one buffer | Same offsets and error, but each variable has a buffer of its own: an `LSET` shows in an overlaid variable only after a `PUT` and `GET` |
| — | `MKE$` is 10 bytes; `ERR = n` sets the error code to the low byte of `n` | Same |
| — | Compiled EXEs embed environment-dependent bytes at 0x9C/0xA0 (3.x) | Not replicated; our images are deterministic |
| — | *PTR/*SEG functions return unsigned 0–64k unless `$OPTION SIGNED` | Same |

Unit coverage for the emulated rows: `PowerBasic.Compiler.Tests/Syntax/QuirkEmulationTests.cs`.

## Discoveries from the differential harness (verified against genuine PBC 3.50)

- **LONG `+`/`-` overflow wraps; LONG `*` overflow traps.** PB's float-promotion of
  integer `+ - *` is NOT uniform across widths. A 2-byte sum promotes to SINGLE (`32767+1`
  prints `32768`, not `-32768`), and a 4-byte *product* uses the FPU because it can exceed
  32 bits — but a 4-byte **add or subtract runs in the native 32-bit ALU and wraps**:
  genuine PBC prints `2147483000 + 1000` as `-2147483296` (mod 2³²), not the x87
  integer-indefinite sentinel a promoted `FISTP` store would give. (Fixed in
  `Binder.ArithmeticResultType`: Double-wide `+`/`-` stays integral; only `*` promotes.
  Battery `DIFF113`, now byte-identical.) A LONG **multiply** whose product is narrowed into
  a LONG store, by contrast, **raises Error 6** — it goes to the handler under
  `ON ERROR`, and halts the program without one; a *wide use* of the same product
  (`PRINT a& * b&`) shows the full value with no trap, and a DWORD multiply wraps silently.
  PB-Compiler matches this (`DIFF105`, byte-identical). The narrowing store RANGE-CHECKS the
  value against the LONG limits before FISTP rather than reading the x87 Invalid-Operation
  flag afterwards: FISTP does store `8000_0000h` for an out-of-range value, but the IE bit it
  should set alongside does not survive to a `FSTSW` under emulation, so the flag-based form
  stored the sentinel and trapped nothing. Comparing first also keeps `8000_0000h` a legal
  value a program may store. DWORD multiply matches too (wraps, never traps).
- **`CBYT` does not narrow to a byte.** Genuine PBC prints `CBYT(300)` as 300 and `CBYT(-1)`
  as -1, for a literal and a variable, with or without `$ERROR NUMERIC ON`: the result is an
  INTEGER rounded from the argument (`CBYT` of the WORD 65535 is -1, of the LONG 40000 is
  -25536), and only storing it in a `BYTE` narrows it. PB-Compiler does the same in every
  dialect (#958).
- **Radix sizing is by value bit length, not digit count**: `&O177777` (6 octal
  digits, but a 16-bit value) is `-1` INTEGER, exactly like `&HFFFF`. A leading
  zero *digit* switches to unsigned interpretation and widens as needed
  (`&H0FFFF` = 65535 LONG, `&O0177777` = 65535 LONG). Typed suffixes
  reinterpret the raw bits at the suffix size (`&HFFFF??` = 65535 WORD).
- **QUAD prints through the 15-digit float formatter**: `PRINT q&&` and
  `STR$(q&&)` of large values appear in E notation
  (`-9223372036854775807` prints as `-9.22337203685478E+18`); values of up to
  15 digits print as plain integers. PB-Compiler replicates this byte-for-byte
  (QUAD values ride the x87 stack). pb36 prints every digit of a QUAD.
- **The ASC statement requires the position argument**: `ASC(s$) = code` is
  rejected by PBC 3.50 with `Error 411: "," expected`; only
  `ASC(s$, n) = code` compiles. Replicated.
- **$IF/$ELSEIF take only a bare equate**: PBC 3.50 rejects expressions
  (`$IF %X = 1` → `Error 477: Syntax error`); the condition is one equate,
  true when nonzero. PB-Compiler additionally accepts constant expressions
  (a superset) — programs valid for the real compiler behave identically.
- **DECLARE SUB requires an explicit parameter list**: PBC 3.50 rejects
  `DECLARE SUB Name` without parentheses (`Error 426: Variable expected`);
  parameterless prototypes must read `DECLARE SUB Name ()`. PB-Compiler
  accepts both (superset); batteries use the strict form.
- **Narrowing QUAD/DWORD stores wrap silently** (e.g. `d??? = 3000000000`
  keeps 3000000000; a saturating FISTP would yield 2147483648) — matching the
  documented "no overflow checking" rule; PB-Compiler stores through a 64-bit
  scratch and takes the low bits.
- **BIT() needs an integer variable**: `BIT(8, 3)` is rejected by PBC 3.50
  with `Error 430: Integer variable expected`; only variables work.
- **$ERROR must precede executable statements**: a mid-module `$ERROR NUMERIC
  ON` raises `Error 506: Declaration must precede statements`. PB-Compiler is
  a superset here (it toggles the check state lexically); programs valid for
  the real compiler behave identically (DIFF18/DIFF19).
- **Error codes**: string-too-long is **15** (not 14); the `$ERROR STACK ON`
  probe raises **201** (verified via runaway recursion, DIFF19/DIFF20).
- **`DIM x(0 TO 7) AT seg` needs a dynamic array**: with constant bounds PBC
  3.50 raises `Error 489: Array is already static`; `DIM DYNAMIC x(...) AT seg`
  works (DIFF17 uses the B800 text page for the round trip).
- **FIX (@) facts** (DIFF16): `pbvFixDigits` defaults to 2; literal stores
  round decimally (`f@ = 2.555` gives 2.56 even though the binary value is
  below .555); arithmetic on FIX/BCD operands runs as EXT (`g@/h@` prints
  3.33333333333333); CBCD of an unsuffixed literal carries the SINGLE noise
  (`CBCD(2.7)` prints 2.70000004768372). Unsuffixed float literals are SINGLE -
  PB-Compiler quantizes them so the noise propagates identically.
- **CHAIN accepts .EXE targets** and carries COMMON across the transfer; the
  parent never resumes (DIFF21). PB-Compiler moves the COMMON blob through a
  `PBCHAIN.$$$` temp file - observably identical.
- **GetStrLoc ABI**: the handle is pushed on the stack (callee cleans, RET 2);
  returns DX:AX = far data pointer, CX = length (DIFF20 exercises it from
  inline assembly).
- **`CASE IS` is not PowerBASIC**: PBC 3.0 and 3.50 take `CASE > 15` as the relation
  and read `CASE IS > 15` as the case value `(IS > 15)`, where `IS` is an ordinary,
  unassigned variable - so the case is 0 and never matches 16. `CASE IS > 15, 12`
  matches only 12. Replicated for every PowerBASIC dialect, pb36 included; QuickBASIC
  and its relatives keep `IS` (DIFF138).
- **A bare float literal is typed by its magnitude as well as its digits**: `1E50` is a
  DOUBLE, since a SINGLE cannot hold it (DIFF134).
- **A `D` exponent does not make a literal DOUBLE** (#899, DLITSNG): PBC 3.50 types `.1D0`
  exactly as it types `.1E0` - seven or fewer significant digits are SINGLE - so
  `Y# = .1D0 : PRINT Y#` prints `.100000001490116`, the SINGLE widened. Only a `#` suffix,
  more than seven digits or a magnitude outside SINGLE's range make it DOUBLE. Replicated for
  pb35 and pb36. The Microsoft dialects read `D` as DOUBLE, as their manuals say; pb20-pb32
  keep that reading too until an oracle run says where the PB rule starts.
- **An array parameter's rank is whatever the body indexes it with**: `SUB s(m#())`
  using `m#(i, j)` takes a two-dimensional array (DIFF132). A record's array field
  `v(1 TO 3)` is subscripted from its own lower bound (DIFF133).
- **File errors are numbered by their cause** (DIFF136, DIFF137): file not found 53,
  path not found 76, access denied or a directory that exists 75, a closed or
  out-of-range file number 52, a number already open 55, too many files 67, and reading
  past the end 62 - for `LINE INPUT #` and `INPUT #` alike. `KILL` of a missing file is
  53 and `RMDIR`/`CHDIR` of a missing directory 76; `CLOSE` of a closed number is no
  error. `ERRCLEAR` answers ERR and clears it, and `ON ERROR GOTO 0` clears it too.
  Under `ON ERROR RESUME NEXT` a statement that succeeds leaves ERR as it was.
- **Some names PB-Compiler accepts are reserved in PBC 3.50**: `KEY`, `VIEW` and `POINT`
  as a variable or TYPE name are syntax errors there. PB-Compiler accepts them (a
  superset); the batteries avoid them.
- **`RESUME` retries the `ERROR`, not the `IF` in front of it** (#989). In `IF tries < 1 THEN ERROR 5`
  the statement that failed is the `ERROR`, so a handler that changes `tries` and says `RESUME` raises
  the same error again, for ever: the condition is never tested again. The same holds in a block `IF`.
  `RESUME NEXT` goes on after the `ERROR`, with the rest of the same line if there is one:
  `IF c THEN ERROR 5: PRINT "same line"` prints. A statement that can succeed the second time
  (`x = n \ d` after the handler changed `d`) is retried as expected. To have the condition tested
  again, `RESUME` to a label in front of the `IF`. PB-Compiler matches this byte for byte.
- **`RESUME` and `RESUME NEXT` go back into the procedure that raised the error** (#965), even when the
  handler is in the module body: after `RESUME NEXT` the rest of the SUB runs, with its parameters and
  locals as they were. PB-Compiler does the same on every target (`RESUMSUB`). To leave the SUB, `RESUME`
  to a label of the module body. Three limits: an error in a procedure of another `$SEGMENT`, or of a
  unit that was compiled without any `RESUME`, resumes after the call of that procedure; and on the 6502
  a handler must not call the procedure it interrupted, because both would use the same frame.
- **An upper bound below the lower one is error 9.** `REDIM a%(1 TO 0)` and a `DIM` with such run-time or
  constant bounds raise it for every array class and dimension. A plain `REDIM` has given the old array up
  by then, so `UBOUND` raises error 5 afterwards; `REDIM PRESERVE` keeps the array and its elements.
  PB-Compiler matches (#999).
- **`LINE INPUT #` and `INPUT #` read to a CR, not to an LF.** A CR ends a line, and an LF right behind it
  goes with it. An LF on its own stays in a line and is dropped from a field. Byte 26 ends the file. A
  line or field may be as long as a string; one of 40000 bytes is error 15 after 32640 of them, and the
  next read gets the rest. A field skips the blanks and tabs in front of it. A string keeps the blanks
  behind it (`z , y` is `z ` and `y`), a number ends at a blank (`1 2 3` are three numbers), and an
  empty line is an empty field. A quoted string runs to its closing quote, across lines, and what
  follows the quote is the next field; a number does not know quotes, so `"5"` reads as 0. PB-Compiler
  matches this (#996). Its flat targets also take an LF on its own for the end of a line, because that
  is what they write.
- **`ERASE` leaves nothing to ask about.** `LBOUND` and `UBOUND` of an erased dynamic array raise error 5,
  whichever dimension is asked about, and so do those of an array that was never dimensioned and of an
  erased `HUGE` or `ABSOLUTE` one. A second `ERASE` does nothing, and `REDIM PRESERVE` starts afresh.
  `ERASE` of an array parameter erases the caller's array. A static array keeps its bounds. PB-Compiler
  matches (#995).

### Implementation divergences (documented, observably benign)

- FIX (@) is stored as a scaled 64-bit integer and BCD (@@) as an 80-bit x87
  EXT in their 8/10-byte cells - not as packed BCD nibbles. PRINT/STR$ run
  through the 15-significant-digit formatter, so results are byte-identical
  (DIFF16); only PEEKing the raw cell bytes could tell the difference.
  Runtime (non-literal) FIX stores round binary-to-nearest where genuine PBC
  rounds the value's decimal text; values within 14 significant digits agree.
- `REDIM PRESERVE` copies into a fresh block; the old block stays in the bump
  allocator until the program ends (the heap is reclaimed wholesale at exit).
- FIELD records are capped at 512 bytes and 32 field entries per program.
- Source nesting has no depth limit: expressions and statements nest as deep as memory
  allows (genuine PBC refuses far earlier). The parser takes operators, parentheses, signs
  and call arguments apart without recursion; statements and the passes after the parser
  still recurse, but move on to a fresh thread stack whenever the current one runs low, so
  even a 1 MiB thread compiles ten thousand nested levels. Very deep nesting is slow to
  optimize, though: some optimizer passes grow faster than linearly with it.
- VIRTUAL (EMS) arrays allocate one spare 16 KiB page so elements straddling a
  page boundary always map; `FRE(-11)` reflects that allocation.
- ARRAY SORT/SCAN cover dynamic-string arrays (the vendor corpus's usage);
  numeric element sorting and TAGARRAY are diagnosed as unsupported.
- `--dialect pb35` takes some source PBC 3.50 rejects or reads differently (#896). `--emit-basic`
  writes only the genuine form, and `scripts/run-diff-tests.sh` builds the lifted showcase with PBC:
  - `BYREF` in a parameter list (error 414), and a `TYPE` parameter passed `BYVAL` (error 480).
  - `LOCAL x AS type`, `STATIC x AS type`, `SHARED x AS type` (error 527); PBC writes
    `DIM x AS LOCAL type`.
  - The same label in two procedures (error 466).
  - A keyword such as `POINT` or `WINDOW` as a variable, `TYPE` or field name.
  - `CALL DWORD (p)(args)` (error 426); PBC wants the convention, `CALL DWORD p BDECL (args)`.
  - A function name read in its own body: PBC calls the function again, PB-Compiler reads the result.
  - `SHARED x` in a procedure after a module-level `DIM x AS LONG`: PBC does not connect the two
    unless the declaration says `DIM x AS SHARED LONG`.
  - `ON ERROR GOTO` in a procedure: PBC runs the handler in the frame of whichever procedure failed.
    `ON LOCAL ERROR GOTO` returns to the procedure that set it; PB-Compiler does that for both.

### Documented deviation: FRE reports pbc's own memory (#973)

`FRE` answers from PB-Compiler's runtime, not from PBC 3.50's, because a program reads it to
decide whether an allocation will fit - a figure copied from PBC would describe memory the program
does not have. A program that PRINTs FRE therefore prints different numbers under the two
compilers; that is expected, not a defect, and the differential batteries use only `FRE(-11)`. Programs
that never call FRE are byte-identical with or without this routine (it is emitted only when
referenced, `FreTests`).

| call | PB-Compiler answers | PBC 3.50 (default `$STRING`, probe in #954) |
|---|---|---|
| `FRE(-1)` | bytes of the largest DOS block a dynamic array can still get | 534112 - conventional memory left for arrays |
| `FRE(-2)` | stack bytes left above the `$STACK` probe threshold | 1926 |
| `FRE(0)`, `FRE(s$)`, bare `FRE`, any other number | free bytes in the 64 KiB string segment after compaction; a string argument is released first | 32750 - free bytes in the current string segment |
| `FRE(-11)` | free EMS bytes from the EMM (unchanged) | free EMS bytes |

Matching PBC's figures is not a goal unless PB-Compiler's memory layout ever matches PBC's.

## Number formatting facts (verified against real PBC 3.5 in DOSBox)

- `PRINT n` for numerics: leading space (or `-`), digits, **trailing space**.
- `STR$(n)`: leading space/sign, **no** trailing space.
- `7 \ 2` → ` 3 `, `10 / 4` → ` 2.5 `, `2 ^ 10` → ` 1024 ` (integral powers
  print without decimal point), `HEX$(255)` → `FF`.
- Differential batteries `tests/diff/DIFF01–21.BAS` (numerics, radix rules,
  suffixes, `&` concat, QUAD incl. \/MOD/bitwise/SHIFT/ROTATE, ASCIIZ, PB 3.5
  surface, data pointers, UDT comparison/$ELSEIF, code pointers, the vendor
  string surface (INSTR ANY/VERIFY/EXTRACT$/TALLY/REPLACE/BIT/dotted names),
  ARRAY SORT/SCAN + LSET/RSET + USING$, FIX/BCD arithmetic, memory models
  (HUGE/VIRTUAL/ABSOLUTE/REDIM PRESERVE), $ERROR defaults and traps,
  $OPTIMIZE SPEED, FIELD/ERL/$STRING/GetStrLoc, and CHAIN with COMMON) produce
  byte-identical RESULT.TXT between PB-Compiler and genuine PBC 3.50
  (`scripts/run-diff-tests.sh`).

## Known unreplicated edge

- `MININT& \ -1` displays `2147483648` on genuine PBC 3.50 (the true quotient,
  unrepresentable in LONG) while PB-Compiler's long divide wraps to
  `-2147483648` - the genuine runtime appears to carry the quotient wide into
  PRINT. Everything else about `\`/`MOD` (truncation, signs, DWORD unsigned
  forms, error 11 on zero divisors) is oracle-verified; this single edge is
  excluded from the batteries and recorded here.
