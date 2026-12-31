# The DOS-era BASIC family — cross-dialect matrix

The other BASIC dialects of the PB era, cross-compiled through the same
`--dialect` mechanism and held to the same oracle-driven differential harness as
the PowerBASIC lineage. This began as research from period documentation and
folklore; the verification path it proposed - drop the genuine
interpreter/compiler into `tools/<dialect>/`, write `tests/diff/<dialect>/*.BAS`
batteries, make the outputs byte-identical before claiming support - has since
been walked for every dialect in it.

**All twelve are oracle-verified and ACTIVE**: BASICA, GW-BASIC, QuickBASIC 1.0
through 4.5, QBasic, BASIC PDS 7.0 and 7.1, and Turbo Basic 1.0 and 1.1. What is
still research rather than measurement is called out where it appears; the
"Oracles & harness" table below records what each oracle is and what its
batteries proved. Read the feature matrix as the map and that table as the
evidence.

## Lineage

```
BASICA (IBM, ROM-hooked)──┐
                          ├── GW-BASIC 1.0..3.23 (Microsoft, interpreter)
                          │      └── QuickBASIC 1.0..4.5 (compiler + IDE)
                          │             ├── QBasic 1.1 (interpreter subset, DOS 5+)
                          │             └── BASIC PDS 7.0/7.1 ("QB Extended")
                          │                    └── Visual Basic for DOS 1.0
                          └────────────(language conventions)──────────────┐
Turbo Basic 1.0/1.1 (Borland 1987) ── PowerBASIC 2.0/2.1 ── PB 3.0..3.5 ◄──┘
```

PowerBASIC is the direct continuation of Turbo Basic (same author, Bob Zale);
the QB line is its main "compatibility competitor" — most PB statements exist
to compile QB sources unchanged.

## Feature matrix (candidate `--dialect` values in parentheses)

| Area | BASICA / GW-BASIC 3.23 (`gw`) | Turbo Basic 1.1 (`tb11`) | QuickBASIC 4.5 (`qb45`) | QBasic 1.1 (`qbasic`) | BASIC PDS 7.1 (`pds71`) | PowerBASIC 3.5 (`pb35`, reference) |
|---|---|---|---|---|---|---|
| Execution model | interpreter (tokenized lines) | compiler (IDE, in-memory or .EXE) | compiler (BC.EXE + LINK) and IDE interpreter | interpreter only | compiler | compiler (PBC.EXE) |
| Line numbers | **mandatory** on every line | optional | optional (labels allowed) | optional | optional | optional |
| Labels | numeric only | alphanumeric + numeric | alphanumeric + numeric | same as QB | same | same (underscores 3.2+) |
| Line continuation | none | none (statement per line) | `_` | `_` | `_` | trailing `_` |
| Types | INTEGER `%`, SINGLE `!`, DOUBLE `#`, STRING `$` | + LONG `&` (carried into PB 2.0) | + LONG `&` | same as QB45 | + CURRENCY `@` (64-bit scaled; collides with PB's FIX suffix!) | + BYTE/WORD/DWORD/QUAD/EXT/FIX/BCD/FLEX/ASCIIZ (see DIALECTS.md) |
| Default type | SINGLE | SINGLE | SINGLE | SINGLE | SINGLE | SINGLE |
| DEFtype | DEFINT/SNG/DBL/STR | same | same + DEFLNG | same | same | + DEFQUD/DEFFIX/DEFBCD/DEFFLX/DEFEXT |
| Radix literals | `&H`, `&O`, bare `&` octal; 16-bit | `&H`, `&O` | `&H`, `&O`; 16/32-bit by suffix | same | same | + `&B`, 64-bit, signedness rules (QUIRKS.md) |
| Max string length | 255 bytes | 32 KiB | 32 KiB | 32 KiB | 32 KiB | 32 750 bytes |
| Fixed strings / TYPE | none / none | none / none | `STRING * n` inside TYPE; TYPE...END TYPE | same | same + arrays in TYPE | TYPE/UNION, arrays in TYPE (3.5), ASCIIZ |
| SUB/FUNCTION | none (GOSUB/DEF FN only) | SUB...END SUB, multi-line DEF FN | SUB + FUNCTION, DECLARE | same | same + BYVAL | same + CDECL/ALIAS, pointers |
| `DEF FN` | single-line | single + multi-line | single + multi-line | same | same | same |
| SELECT CASE | none | SELECT CASE | SELECT CASE | same | same | same |
| DO/LOOP, EXIT | none (WHILE/WEND only) | DO/LOOP, EXIT | DO/LOOP, EXIT | same | same | same |
| Metacommands | none | `$INCLUDE`, `$INLINE`, `$STACK`, … (real statements) | `REM $INCLUDE: 'f'` / `'$INCLUDE`, `'$STATIC/'$DYNAMIC` (inside comments!) | same | same | `$INCLUDE` etc. as first-class metastatements |
| Conditional compilation | none | none | none | none | `#IF` style? **no** — none | `$IF/$ELSEIF/$ELSE/$ENDIF` |
| Inline asm | none (`CALL`/`USR` to machine code) | `$INLINE` byte lists | none | none | none | `!` statements (3.0+) + `$INLINE` |
| Event trapping | ON KEY/TIMER/COM/PEN/STRIG | same | same | same | same | same + UEVENT |
| Error handling | ON ERROR GOTO / RESUME (line numbers) | + labels | + labels, ERR/ERL | same | same | same + ERRCLEAR (3.5) |
| Graphics | SCREEN 0–9 (BASICA hardware), DRAW, PLAY | same set | SCREEN 0–13 | same | same | same + $-metastatement gated libs |
| PEEK/POKE/DEF SEG | yes (16-bit) | yes | yes | yes | yes | yes + PEEK$/POKE$, VARPTR32 family |
| CHAIN/COMMON | CHAIN (line numbers), COMMON | CHAIN .TBC? (limited) | CHAIN + COMMON (BRUN only) | n/a | CHAIN + COMMON | CHAIN .PBC + COMMON |
| Random files | FIELD/LSET/RSET/MKI$/CVI | same + TYPE-based GET/PUT | TYPE-based GET/PUT preferred | same | same | same |

## Known behavioral quirks to verify per dialect (oracle batteries)

These are the spots where byte-exactness will be won or lost; each needs a
differential battery before the dialect can be claimed:

1. **Number → text formatting.** All family members print numerics as
   `[space|-]digits[space]`, but: GW-BASIC renders DOUBLE exponents with `D`
   (`1D+20`) instead of `E`, SINGLE with `E`; significant-digit counts differ
   (GW: 7/16, QB: 7/15/16, PB: 7/15 with integral-value suppression of the
   decimal point — verified for PB 3.5). `PRINT 2/3` style rounding tails
   differ between interpreters and compilers.
2. **RND sequences.** Different generators per product (QB/QBasic:
   `x = (x*214013+2531011) AND &HFFFFFF`, seeded via RANDOMIZE timer; GW uses
   a different 24-bit LCG; PB another). RND batteries must therefore test
   *properties* (range, RANDOMIZE-with-same-seed reproducibility), or the
   generator must be replicated per dialect for byte-exact streams.
3. **Integer overflow handling.** Interpreters raise `Overflow` (error 6)
   immediately; QB compiled code raises only with debug switches; PB wraps
   silently unless `$ERROR NUMERIC ON` (already replicated for PB).
4. **FOR/NEXT boundary.** GW/QB test *before* increment (a `FOR i% = 1 TO
   32767` terminates); PB increments-then-tests and wraps (QUIRK 2.28,
   replicated). This single difference silently changes loop counts in
   cross-compiled code — it must be dialect-switched in codegen.
5. **String garbage collection pauses** (GW) — observable only via TIMER;
   ignore.
6. **`MOD`/`\` with negative operands** — same truncating semantics family
   wide; verify anyway (cheap battery).
7. **PRINT zones** — 14 columns in all family members; GW pads differently at
   the right screen edge (width 80 wrap). Compare via file output where
   possible; GW PRINT# semantics match.
8. **VAL/STR$ edge cases** — `VAL("1e3")`, `VAL("&HFF")` (GW accepts radix in
   VAL; QB too; PB does as well but verify), leading-space rules in STR$.
9. **Keyword set collisions** — e.g. `LINE INPUT` parsing, `PUT`/`GET`
   graphics vs file forms, reserved words that are valid identifiers in other
   dialects (PB reserves more). The parser's keyword tables must become
   dialect-filtered (the infrastructure exists: `_statementKeywords` lookups
   can consult `DialectFacts`).
10. **Tokenizer differences** — GW allows `?` for PRINT (all do), `'` comments
    (GW: yes), `ELSE` after `THEN` without colon, single-character DEFtype
    ranges. QB45 rejects some GW constructs (e.g. self-modifying line numbers,
    `LIST`-era statements: `AUTO`, `EDIT`, `LLIST` are interpreter commands,
    not language).

## What `--dialect gw|qb45|…` would need in the front end

- **Lexer**: dialect-gated suffix sets (no `?`/`&&`/`@` outside PB; `&` LONG
  suffix only QB45+); `&B` PB-only; mandatory line-number handling for `gw`.
- **Parser**: statement keyword sets per dialect (data-driven, extend
  `DialectFacts` with a family axis: `Family.Microsoft` vs `Family.Borland`);
  QB metacommands inside comments (`'$INCLUDE: 'F.BI'`) need a comment
  scanner; GW requires line numbers and forbids block IF/SUB.
- **Binder**: intrinsic catalogs per dialect - measured against the originals and
  recorded in `DialectFacts` (`HasIntrinsic`, `IntrinsicArity`). GW-BASIC has the
  `INSTR` start argument too; `MIN`/`MAX`/`VERIFY`/`EXTRACT$` and the rest of the
  PB-only names are ordinary identifiers in every Microsoft dialect, and QB 1.0-3.0
  still lack the QB 4.0 additions (`CLNG`, `CVL`, `MKL$`, `SEEK`, `FREEFILE`, `UCASE$`,
  `LCASE$`, `LTRIM$`, `RTRIM$`, `SETMEM`, `FILEATTR`, `VARSEG`). Error-code table
  identical enough to share. An array used without `DIM` is created on its first
  reference in every Microsoft dialect: one dimension per subscript, each from
  `OPTION BASE` to 10 (`A(3) = 5` needs no DIM; tests/diff/*/IMPLARR.BAS). A FUNCTION,
  DEF FN or built-in of that name still wins, and PowerBASIC still refuses the
  reference. The genuine interpreters answer a subscript above 10 with "Subscript out
  of range"; this compiler checks Microsoft-dialect subscripts no more for an implicit
  array than for a DIMmed one.
- **CodeGen/Runtime**: FOR loop test order switch, overflow-check defaults,
  PRINT float formatting per dialect, RND generator per dialect, string
  length limits.

## Oracles & harness

"Byte-identical" below always means the **program's output** — the `RESULT.TXT` the harness diffs
after running both executables. It never means the executable image: `run-diff-tests.sh` compares
output files, and nothing in this repository compares compiled bytes.

| Dialect | Oracle binary | Harness invocation | Status |
|---|---|---|---|
| `pb35` | `PBC.EXE` 3.50 | harness default battery | **ACTIVE** (`tools/pb35/`), 23 batteries byte-identical |
| `pb30` | `PBC.EXE` 3.0c | `tools/pb30/PBC.EXE` + `tests/diff/pb30/` | **ACTIVE** - installed from the WinWorld 3.0c floppy via the scripted DOSBox installer drive (`tools/_downloads/postkeys.ps1` + window capture); QUIRK30 battery byte-identical, quirks 2.1/2.2, 2.26 and 16-bit HEX$/OCT$ oracle-confirmed |
| `pb32` | `PBC.EXE` 3.20 [German] | `tools/pb32/PBC.EXE` + `tests/diff/pb32/` | **staged** - installer driven headlessly (Xvfb + xdotool; it only runs from an interactive prompt, not from autoexec - that was the old "black screen") |
| `pb21` | `PB.EXE` 2.10 | `tests/diff/pb21/oracle.conf`: TP5-style IDE driven headlessly via AUTOTYPE (Esc, F3 load, F10 Compile→Destination→EXE file, Compile, quit) | **ACTIVE** - `--dialect pb21`; 2 batteries byte-identical; PB 3.5 semantics except VAL radix wraps to 16 bits like TB (VAL("&H10000") = 0) - integral FPU promotion, E+n exponents, 15-digit DOUBLE and six-zero fraction cutoff all already match 2.10 |
| `qb45` | `BC.EXE` + `LINK.EXE` | `tests/diff/qb45/oracle.conf`: `BC T.BAS,T.OBJ,NUL/E/X;` + `LINK T.OBJ,T.EXE,,BCOM45.LIB;` | **ACTIVE** - `--dialect qb45` implemented; 2 batteries byte-identical (typing/formatting/VAL, strings/math/control flow) |
| `qb40` | `BC.EXE` 4.00 + `LINK.EXE` | `tests/diff/qb40/oracle.conf`: like qb45 with `BCOM40.LIB` | **ACTIVE** - `--dialect qb40`; the qb45 battery runs byte-identical against genuine BC 4.00 (no observable runtime delta to 4.5 in the covered surface) |
| `qb10` | `BASCOM.EXE` 1.00 + `LINK` | `tests/diff/qb10/oracle.conf`: `BASCOM T.BAS/O/E/X,T.OBJ;` + `LINK ...,BCOM10.LIB;` | **ACTIVE** - `--dialect qb10`; 2 batteries byte-identical; verified quirks: CINT/float-to-int rounds half AWAY from zero (CINT(2.5)=3, CINT(-2.5)=-3), sequential OUTPUT files end with a CP/M-style ^Z, otherwise the QB 4.x runtime model already holds in 1.0 (16-digit DOUBLE, D exponents, E+0n padding) |
| `qb30` | `QB.EXE` 3.00 + `LINK` | `tests/diff/qb30/oracle.conf`: `QB T.BAS/O/E/X,T.OBJ;` + `BCOM30.LIB` (QB.EXE doubles as the command-line compiler) | **ACTIVE** - `--dialect qb30`; the qb10 battery runs byte-identical (full BASCOM runtime heritage incl. ^Z and half-away rounding) |
| `qb20` | `QB.EXE` 2.00 + `LINK` | `tests/diff/qb20/oracle.conf`: like qb30 with `BCOM20.LIB` | **ACTIVE** - `--dialect qb20`; same battery byte-identical - QB 1.0 through 3.0 share one observable runtime model |
| `tb11` | `TB.EXE` 1.1 | `tests/diff/tb11/oracle.conf`: AUTOTYPE menu drive (Options→EXE file, Load, Compile, Quit), fully headless | **ACTIVE** - `--dialect tb11` implemented; 3 batteries byte-identical (formatting/typing, strings/math, control flow) |
| `tb10` | `TB.EXE` 1.0 | same AUTOTYPE drive as tb11 | **ACTIVE** - `--dialect tb10`; the tb11 battery runs byte-identical against the genuine TB 1.0 (1.1 was a bugfix release; no observable language delta in the covered surface) |
| `qbasic` | `QBASIC.EXE` 1.1 | `tests/diff/qbasic/oracle.interpreter`: `QBASIC /RUN T.BAS` (interpreter oracle) | **ACTIVE** - `--dialect qbasic` (reuses the QB 4.5 IEEE runtime); `tools/qbasic-toolchain.tar.enc` staged; `qbasic/DIFF01` byte-identical |
| `pds71` | `BC.EXE` 7.10 + `LINK` | `tests/diff/pds71/oracle.conf`: `BC T.BAS,T.OBJ,NUL/E/X/W;` then `LINK` with an EMPTY library field, `LIB` and `PATH` pointing at `BC7\LIB` | **ACTIVE** - `--dialect pds71`; the qb45 battery runs byte-identical; one verified runtime delta vs QB 4.5: DOUBLE display went back to 15 significant digits (`1D15` shows `1D+15`, QB shows `1000000000000000`) |
| `pds70` | `BC.EXE` 7.00 + `LINK` | same template as `pds71` | **ACTIVE** - `--dialect pds70`; the pds71 battery runs byte-identical (7.0 and 7.1 share the runtime model incl. the 15-digit DOUBLE) |

The PDS templates compile **without** `/O` and name no library, which is the
whole trick: `BC` emits a default-library record for `brt7xenr`, and that runtime
module is not on the distribution media at all - SETUP builds it at install time,
which `scripts/stage-pds.sh` does with `BUILDRTM`. Putting `BC7\LIB` on the PATH
is what lets the linker and then the program find it. See `tools/README.md`; both
batteries also spent a long time skipping for a recorded reason that turned out
to be wrong in both halves.
| `gw` | `GWBASIC.EXE` | `tests/diff/gw/oracle.interpreter` (interpreter oracle) | **ACTIVE** - `--dialect gw` (MBF floats, line numbers); `gw/DIFF01` byte-identical. `basica` likewise ACTIVE (language-identical) |

`scripts/run-diff-tests.sh` discovers `tests/diff/<dialect>/` batteries
generically: PB-family oracles activate on `tools/<dialect>/PBC.EXE`, every
other family on a `tests/diff/<dialect>/oracle.conf` command template (plain
DOS lines that turn `C:\T.BAS` into `C:\T.EXE`; the oracle toolchain is
mounted as `D:`). AUTOTYPE lines inside the template drive IDE-only
compilers without any host-side keystroke tooling.

A program that needs more than the default lane adds a sidecar `<NAME>.diff`
next to its `<NAME>.BAS` instead of editing the harness:

```
# both optimizer modes, raw RESULT.TXT bytes, every dialect battery except GW
modes: off on
compare: bytes
batteries: all !gw
```

`modes` takes `default` (no switch), `off` (`--no-optimize`), `on`
(`--optimize`) and `speed` (`--optimize -OZF`); each mode is its own lane,
reported as `<NAME>.<mode>`, against the same oracle output. `batteries` is for
root `tests/diff/*.BAS` programs, which always run in pb35 and pb36; a named
dialect without a `tests/diff/<dialect>/` directory runs once its oracle is
staged. In interpreter batteries a final `<n> END` runs as `<n> SYSTEM`, so one
source serves compilers and interpreters. `scripts/lib/diff-sidecar.sh` is the
reference; `scripts/tests/diff-sidecar-test.sh` exercises it without DOSBox.

### What every dialect's battery covers

Written once and run against each original (#601). The Microsoft compilers get `/E/X`, without which
they refuse `ON ERROR` and `RESUME NEXT`.

| Program | Batteries | Covers |
|---|---|---|
| `FAMARR` | all | one to three dimensions, an element as a subscript, rounded subscripts, string arrays, `SWAP` |
| `FAMBASE` | all but `qb10` | `OPTION BASE 1`, `ERASE` |
| `FAMSTR` | all | `LEFT$`/`RIGHT$`/`MID$` past either end, `MID$` as a statement, `INSTR`, `STRING$`, comparisons |
| `FAMCONV` | all | `STR$`, `VAL`, `HEX$`, `OCT$`, `MKx$`/`CVx` |
| `FAMDATA` | all | quoted, empty and unquoted items, one item read as text and as a number, `RESTORE` to a line |
| `FAMERR` | all | `ERROR`, a missing file, out of data, an error in a `GOSUB`, all three forms of `RESUME`, a second handler |
| `MSDATA` | Microsoft | a colon ends `DATA`; blanks inside an unquoted item stay |
| `MSERL` | Microsoft | `ERL` is the line of the error, whatever numbered lines the handler runs through |
| `MBFSWAP` | `gw` `basica` `qb10` `qb20` `qb30` | `SWAP` of Microsoft Binary Format cells |
| `INTTRAP` | `gw` `basica` `qbasic` | errors the interpreter raises itself: `\` and `MOD` by zero, a short `CVI`, out of data |

Two questions about the Borland line are open: whether a colon ends `DATA` there, and what `ERL`
says in a handler with line numbers. PB-Compiler keeps the colon in the item and answers with the
last numbered line that ran.

## Oracle-verified TB 1.1 semantics (implemented as `--dialect tb11`)

Everything below was probed against the genuine TB.EXE 1.1 and is replicated
byte-identically (tests/diff/tb11/):

- **One numeric display model**: every float prints with 16 significant
  digits — there is no 7-digit SINGLE display. SINGLE variables still *store*
  single precision (`123456789!` prints `123456792`), but all expression
  evaluation and display happen at double precision: `2/3`, `A!/3`, `E&/3`
  all print `.6666666666666667`; `2 ^ 0.5` prints `1.414213562373095`.
- **Exponent display**: zero-padded three digits (`1E+016`, `1E-007`).
  Integral values expand in fixed notation up to 16 digits (`1E15` prints
  `1000000000000000`); fractions print plainly only down to 0.1 — anything
  smaller switches to exponent notation (`0.01` prints `1E-002`).
- **Literals**: bare FP literals are DOUBLE; integer literals beyond LONG
  become DOUBLE (TB has no QUAD; `PRINT 2147483648` works).
- **VAL**: accepts exponents and radix prefixes like PB, but radix values
  wrap to 16 bits (`VAL("&H10000")` = 0, `VAL("&HFFFF")` = -1).
- **Shared Borland heritage** (already PB behavior): FOR/NEXT
  increments-then-tests and wraps, silent 16-bit overflow wrap
  (`32767 + 1` = -32768), 16-bit `HEX$`/`OCT$`, CINT banker's rounding,
  identical PRINT zones/TAB/SPC.

## Oracle-verified QB 4.5 semantics (implemented as `--dialect qb45`)

Probed against genuine BC.EXE 4.50 (compiled, no /D - debug switches change
overflow behavior) and replicated byte-identically (tests/diff/qb45/):

- **Typing mirrors PB 3.5** (same Zale-compatibility direction, inverted):
  int/int division is SINGLE, LONG operands promote to DOUBLE, float operands
  win at their own precision; bare FP literals type by source digit count.
- **Display**: DOUBLE prints **16** significant digits (PB: 15) and uses a
  **D exponent marker** (`1D+16`); SINGLE uses `E`. Exponents are zero-padded
  to two digits (`1E+07`, PB: `1E+7`). Everything else (zones, TAB/SPC,
  small-value expansion to `.0000001`, 7-digit SINGLE) matches PB.
- **`^` and the FPU math intrinsics return their argument's precision**:
  `SQR(2)` prints `1.414214`, `LOG(e#)` prints the DOUBLE-rounded ` 1 `
  (the 80-bit FPU result must be rounded through the bound type).
- **Compiled FOR/NEXT wraps** exactly like PB (the often-cited
  "tests before increment" applies to the QB IDE interpreter, NOT BC-compiled
  EXEs - a `FOR I% = 32760 TO 32767 STEP 7` loops forever, oracle-proven).
- **VAL and HEX$/OCT$** match PB 3.5 semantics (radix literal rules with the
  16-bit signed window; HEX$ renders 16 bits).
- Silent 16-bit overflow wrap (`F% + 1` = -32768), CINT banker's rounding.

## Suggested order of attack

1. **pb30/pb31/pb32 oracles** (same PBC.EXE command line, harness ready
   today) — verifies the quirk emulation already implemented (QUIRKS.md).
2. **qb45** — compiler-based like PB, large real-world source base, most
   reachable byte-exact target.
3. **qbasic/gw** — interpreters; require the oracle.conf mechanism and a
   `SYSTEM`-terminated battery convention.
4. **tb11** — only if keystroke automation proves practical.
