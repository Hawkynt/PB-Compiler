# PB 3.6 language reference

`--dialect pb36` is a what-if successor to PowerBASIC 3.5. This file describes the language it adds,
one entry per feature. Each entry gives the syntax, the rules (including the surprising ones), the
`LanguageFeature` gate that admits it, and a link to its example in the
[decompilation reference](PB36-DECOMPILATION.md), which shows what the feature lowers to in PB 3.5
terms. The overview is [PB36.md](PB36.md); the optimizer, which pb36 merely turns on by default, is
described in [PB36-OPTIMIZER.md](PB36-OPTIMIZER.md); open requirements and ideas are in
[PB36-REQUIREMENTS.md](PB36-REQUIREMENTS.md). Tested programs for every feature group are in the
[showcase](PB36-SHOWCASE.md).

Every gate below is pb36-only: the same source under an older dialect reports
`<feature> requires PowerBASIC 3.6`. Most features are sugar that the parser or binder lowers onto
constructs the back end already handles, so they reuse its verified paths. Genuine PBC 3.50 knows none
of them, so they are verified by execution tests (compile, run under DOSBox, compare with a
hand-computed result) and binder/parser unit tests, not by the differential oracle.

Code blocks marked `basic` compile as written under `pbc --dialect pb36`; blocks marked `text` are
syntax outlines or deliberately wrong code.

## Contents

- [pb35 compatibility exceptions](#pb35-compatibility-exceptions)
- [Declarations and types](#declarations-and-types):
  [DIM with initializer](#dim-with-initializer) ·
  [sized type names](#sized-type-names) ·
  [ENUM](#enum-blocks) ·
  [type aliases](#type-aliases) ·
  [object initializers and anonymous types](#object-initializers-and-anonymous-types) ·
  [TYPE methods](#type-methods) ·
  [properties](#properties) ·
  [constructors](#constructors) ·
  [OPERATOR overloading](#operator-overloading) ·
  [READONLY types](#readonly-types) ·
  [layout control](#layout-control) ·
  [bit-fields](#bit-field-members) ·
  [nullable types](#nullable-types) ·
  [wide integers](#wide-integers-int128--uint512) ·
  [discriminated unions](#discriminated-unions) ·
  [tuples](#tuples-and-multiple-return-values) ·
  [generics](#compile-time-generics)
- [Expressions](#expressions):
  [exact integer arithmetic](#exact-integer-arithmetic) ·
  [compound assignment](#compound-assignment) ·
  [ternary IF()](#ternary-if) ·
  [ANDALSO / ORELSE](#andalso--orelse) ·
  [shift and rotate](#shift-and-rotate-operators) ·
  [bit intrinsics](#bit-intrinsics) ·
  [scaled pointer arithmetic](#scaled-pointer-arithmetic) ·
  [IN](#in-membership-test) ·
  [interpolated strings](#interpolated-strings) ·
  [collection literals](#collection-literals) ·
  [from-end index](#from-end-index) ·
  [array slices](#array-slices) ·
  [null-conditional access](#null-conditional-access)
- [Procedures](#procedures):
  [expression-bodied FUNCTION](#expression-bodied-function) ·
  [TYPE results and parameters](#type-results-and-byval-type-parameters) ·
  [overloading](#overloading) ·
  [default parameters](#default-parameters) ·
  [named arguments](#named-arguments) ·
  [nested procedures](#nested-procedures) ·
  [lambdas](#lambdas) ·
  [delegates](#delegates-typed-procedure-pointers) ·
  [first-class functions](#first-class-functions) ·
  [events](#events)
- [Control flow](#control-flow):
  [WITH](#with-blocks) ·
  [FOR EACH](#for-each) ·
  [labelled ITERATE / EXIT](#labelled-iterate-and-exit) ·
  [generators](#generators-yield) ·
  [lazy sequences](#lazy-sequences-map-filter-take-reduce) ·
  [TRY / CATCH / FINALLY](#try--catch--finally) ·
  [DEFER](#defer) ·
  [USING](#using) ·
  [Outcome and PROPAGATE](#outcome-and-propagate) ·
  [contracts](#contracts)
- [Memory](#memory):
  [memory-model arrays](#memory-model-arrays-huge-virtual-ems-xms) ·
  [stack arrays](#stack-arrays) ·
  [ARENA](#arena-regions) ·
  [segmented PEEK / POKE](#segmented-peek-and-poke) ·
  [$RESOURCE](#resource)
- [Compile time](#compile-time):
  [$ASSERT](#static-assertions) ·
  [reflection](#compile-time-reflection) ·
  [NOINLINE / FORCEINLINE](#noinline-and-forceinline) ·
  [other pb36-only directives](#other-pb36-only-directives)
- [Implementation notes](#implementation-notes)

## pb35 compatibility exceptions

> pb36 is meant to be a strict superset of pb35: a program that compiles under pb35 compiles under
> pb36 and behaves the same. These are the known exceptions.
>
> - **New reserved words.** `PROPAGATE` and `NOTHING` are reserved in pb36 (like `NEW` before `{`).
>   A pb35 array, variable or procedure with either name must be renamed.
> - **A lone `ARENA` statement** opens a region in pb36 (see [ARENA](#arena-regions)). A pb35 program
>   that calls a SUB named `ARENA` with no arguments must write `CALL ARENA`.
> - **`REQUIRE` at the start of a statement** is the contract statement in pb36 (see
>   [contracts](#contracts)), even when the program defines a SUB named `REQUIRE`: `REQUIRE 4`
>   compiles to a check instead of the call, with no diagnostic. Write `CALL REQUIRE(4)`.
> - **Integer `+ - *` and unary `-` are exact integers** (see
>   [exact integer arithmetic](#exact-integer-arithmetic)). pb35 computes them in SINGLE/DOUBLE:
>   `PRINT a% * b%` shows `9E+8` there and `900000000` in pb36, and an out-of-range result stored
>   into a narrower integer wraps in pb36 where pb35 may raise error 6 or round a 32-bit product.
> - **An integer `FOR` loop ends at its counter's range edge** (see [sized type names](#sized-type-names)).
>   pb35 wraps the counter: `FOR b? = 1 TO 255` never ends there, `FOR i% = -32000 TO 32000 STEP 8000`
>   runs on through the negatives until a wrapped value happens to pass the limit, and an unsigned
>   counter with a negative `STEP` counts up by its two's complement, so `FOR w?? = 2 TO 0 STEP -1`
>   runs no pass where pb36 runs three. `$ERROR NUMERIC ON` keeps the pb35 loop and its error 6.
>
> Earlier exceptions are gone: `=>` means `>=` again (there is no lambda arrow), `lo <= x <= hi`
> keeps its pb35 meaning (there is no chained comparison), `??` glued to a name is always the
> WORD suffix, and a parameterless FUNCTION assigned to a DWORD is called, not taken as its address.

## Declarations and types

### DIM with initializer

```text
DIM name = value
DIM name AS type = value
```

`DIM x = value` declares `x` with the type of the initializer; `DIM x AS type = value` uses the stated
type. It works for procedure locals and module variables. Inference picks a type wide enough for the
value: `DIM n = 42` is INTEGER, `DIM n = 100000` LONG, `DIM r = 1.5` SINGLE.

The binder declares the variable and records an ordinary assignment, which a post-bind pass places
right after the `DIM`. Code generation and every optimizer pass therefore see a declaration followed
by an assignment and nothing hidden; a fractional initializer, for example, correctly blocks float
demotion. `DIM p = T(args)` runs a constructor (see [constructors](#constructors)), and
`DIM a() = { ... }` is a [collection literal](#collection-literals).

Gate: `DimInitializer`. Example: [DIM with initializer](PB36-DECOMPILATION.md#dim-with-initializer).

### Sized type names

Explicit-width spellings of the scalar types, accepted only in type position, so they never clash
with identifiers. The classic widths stay: `INTEGER` is 16-bit and `LONG` 32-bit, and the pb35
batteries run through pb36 unchanged. Each type has its classic name (where one exists) and its
`INTn`/`UINTn` name, nothing else.

| bits | signed              | unsigned            | underlying type |
|------|---------------------|---------------------|-----------------|
| 8    | `INT8`              | `BYTE` / `UINT8`    | `SByte` (int8) / `Byte` (uint8) |
| 16   | `INTEGER` / `INT16` | `WORD` / `UINT16`   | `Integer` (int16) / `Word` (uint16) |
| 32   | `LONG` / `INT32`    | `DWORD` / `UINT32`  | `Long` (int32) / `Dword` (uint32) |
| 64   | `QUAD` / `INT64`    | `QWORD` / `UINT64`  | `Quad` (int64) / `QWord` (uint64) |
| 128  | `INT128`            | `UINT128`           | see [wide integers](#wide-integers-int128--uint512) |
| 256  | `INT256`            | `UINT256`           | |
| 512  | `INT512`            | `UINT512`           | |

`INT8` and `QWORD` are the two scalars classic PowerBASIC lacked. A signed byte sign-extends (`CBW`)
where `BYTE` zero-extends, the constant folder wraps it as a signed byte, and `QWORD` ranks as a
64-bit type, so it dominates a narrower signed operand (`4000000000 + 290000000` stays 4290000000).
A `QWORD` covers its whole 0..2^64−1 range on every native back end: `PRINT`, `PRINT #` and `STR$`
write every digit (`18446744073709551615`), `\` and `MOD` divide unsigned, add, subtract and multiply
wrap modulo 2^64, conversions to and from a float are exact above 2^63, and any comparison with a
`QWORD` operand runs unsigned at 64 bits (no signed type holds a QWORD, so `q > -1` reads the −1
unsigned and is false). An `INT8` prints signed on every back end.

A `QUAD` / `INT64` add, subtract and multiply wrap modulo 2^64 as well, on every back end: the
minimum minus one is the maximum, and the maximum squared is 1. The 8086 used to run them on the
FPU, whose integer store gives the minimum for any result outside the QUAD range; under pb36 it adds
and subtracts with a carry chain and multiplies through the runtime's word-by-word routine, as it
does for a `QWORD`. The earlier dialects keep the FPU form. Gate: `WrappingQuadArithmetic`.

A `QUAD` is exact in pb36 too: `PRINT`, `PRINT #`, `STR$` and `WRITE` write every digit
(`-9223372036854775808`) where pb35 keeps PB 3.5's DOUBLE text (`-9.22337203685478E+18`), and `VAL`,
`INPUT #` and `READ` into a `QUAD` or `QWORD` parse the digits exactly (text with a fraction or an
exponent still goes through the real parser). `VAL` also reads `&H`, `&O` and `&B` text at the
target's width, so `VAL("&HFFFFFFFFFFFFFFFF")` into a QUAD is −1. `HEX$`, `OCT$` and `BIN$` write a
value at its own width: an `INT8` −128 is `80` and a `QUAD` −1 sixteen `F`s. A `LONG` or `DWORD` keeps
PB 3.5's text, which cuts a value whose top 17 bits are all set to 16 bits (`HEX$(-1&)` is `FFFF`),
and so does exact arithmetic over 32-bit operands (`HEX$(a& + b&)` takes a LONG, as PB 3.5's float
result did). `PRINT USING` of a `DWORD`, `QUAD` or `QWORD` writes the
exact digits (with commas when the field asks for them) instead of rounding through a DOUBLE, and
`BIT(q, n)`, `BIT SET`, `BIT RESET` and `BIT TOGGLE` reach all 64 bits of a QUAD or QWORD, bit 63
included. Gate: `ExactIntegerText`.

A pb36 integer `FOR` loop ends at its counter's range edge: `FOR b = 253 TO 255` over a `BYTE` runs
three times and stops (pb35 wraps the counter back to 0 and loops forever, as PB 3.5 does), so does
`FOR q = max - 2 TO max` for every width up to 64 bits, an unsigned counter with a negative `STEP`
counts down (`FOR w = 3 TO 0 STEP -1` over a `WORD` runs four times), and a run-time `STEP` picks the
direction from its sign on unsigned counters too. A loop whose constant `STEP` cannot carry the
counter past the edge is lowered exactly as before. Any other loop keeps the classic loop, which
the loop optimizations work on, behind a test made once on entry - whether the limit plus the step
wraps - and only a limit within one step of the range end runs a copy of the loop that ends on the
wrap. Under `$ERROR NUMERIC ON` (or `-EN`) every loop keeps PB's classic form, so the wrap raises
error 6 as in pb35. Gate: `EdgeSafeForLoops`.

`--emit-basic` lifts both into pb35 types and keeps their behaviour. An `INT8` is stored as its `BYTE`
pattern, so a TYPE field, an array element or a BYREF parameter keeps its size and layout; a read is
`pbS8(x)` (the signed value) and a store is `x = pbU8(value)` (wrapped to 8 bits). Its `>>` keeps the
sign and its rotates turn at 8 bits. A `QWORD` is carried in a `QUAD`, which already wraps at 64 bits;
what differs for an unsigned value goes through generated helpers: comparisons (`pbU64C(a, b) > 0`),
`\` and `MOD` (`pbU64Q`, `pbU64R`), conversion to a float (`pbU64F`), and `PRINT` / `STR$` (`pbU64S`,
every digit). `*` is `pbU64M`, because the 8086 multiplies a QUAD through the FPU, which does not
wrap. The helpers are written only when the program uses them. A rotate by a run-time count, which
pb35 has no statement for, becomes a pair of `SHIFT`s ORed together (through a word helper for a
64-bit value, as is a QUAD `>>`, which keeps the sign).

The friendly duplicates pb36 once accepted were removed: `SBYTE`, `SHORT`, `DQUAD`, `QQUAD`, `OQUAD`,
`DQWORD`, `QQWORD` and `OWORD`. Each is an error that names its replacement (`SHORT was removed in
pb36: write INT16 (or INTEGER)`); a user TYPE of the same name still wins.

Gate: `SizedTypeNames`. Example: [Sized type names](PB36-DECOMPILATION.md#sized-type-names).

### ENUM blocks

```basic
ENUM Color AS INTEGER
  Red
  Green = 5
  Blue
END ENUM
DIM c AS Color
c = Blue
PRINT c        ' 6
```

Members are compile-time integer constants, counting up from 0 or from the previous value plus one,
or set with `= value`. They live in their own namespace, and a real variable of the same name wins.
The enum name is an alias of its underlying integer type (`DIM c AS Color`). Members fold to literals
wherever they are used, including `CASE` labels, bounds and `DIM` initializers. There is no runtime
part.

Gate: `EnumType`. Example: [ENUM blocks](PB36-DECOMPILATION.md#enum-blocks).

### Type aliases

```basic
TYPE Handle AS DWORD
DIM h AS Handle
h = 7
PRINT h
```

`TYPE Name AS type` on one line (no `END TYPE`) names an existing type: a scalar, a TYPE, a pointer, a
fixed string or another alias. Chains resolve transitively; a cycle is an error, and so is reusing an
existing type name. The alias disappears at bind time, so it costs nothing and the decompilation shows
only the underlying type. The same syntax names a delegate type: `TYPE Cmp AS FUNCTION(...) AS T`
(see [delegates](#delegates-typed-procedure-pointers)).

Gate: `TypeAlias`. Example: [Type alias](PB36-DECOMPILATION.md#type-alias).

### Object initializers and anonymous types

```basic
TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
DIM p = NEW Point { .x = 3, .y = 4 }
DIM q AS Point = NEW Point { .y = 9 }
DIM a = NEW { .W = 3, .H = 4& }
PRINT p.x; p.y; q.x; q.y; a.W * a.H
```

`NEW Type { .field = value, ... }` declares the variable as that TYPE and assigns the listed fields;
fields left out stay zero. It never runs the TYPE's constructor (`DIM p = Type(args)` does). It is
valid only as a `DIM` initializer. With no type name, `NEW { ... }` synthesizes a TYPE from the field
names and value types; two literals with the same shape share it. Both lower to a `DIM` plus one field
assignment per listed field.

Gate: `ObjectInitializer` (both forms). Examples: [Object initializer](PB36-DECOMPILATION.md#object-initializer),
[Anonymous types](PB36-DECOMPILATION.md#anonymous-types).

### TYPE methods

```basic
TYPE Stack
  Count AS INTEGER
  Items(1 TO 100) AS LONG
  SUB Push(BYVAL v AS LONG)
    INCR THIS.Count
    THIS.Items(THIS.Count) = v
  END SUB
  FUNCTION Pop() AS LONG
    Pop = THIS.Items(THIS.Count)
    DECR THIS.Count
  END FUNCTION
END TYPE
DIM s AS Stack
s.Push 10
s.Push 20
PRINT s.Pop(); s.Pop()
```

`SUB`, `FUNCTION` and `PROPERTY` members are declared inside the `TYPE` block; the receiver is `THIS`.
There is no inheritance, no virtual dispatch and no late binding: every member call is resolved from
the static type of the receiver.

Each member becomes an ordinary procedure whose hidden first parameter is `THIS`, passed BYREF:

| member                 | lifted procedure                                    | call site |
|------------------------|-----------------------------------------------------|-----------|
| `SUB M(p…)`            | `SUB Stack.M(THIS AS Stack, p…)`                     | `o.M(a)` → `Stack.M(o, a)` |
| `FUNCTION M(p…) AS T`  | `FUNCTION Stack.M(THIS AS Stack, p…) AS T`           | `o.M(a)` → `Stack.M(o, a)` |
| `PROPERTY GET P AS T`  | `FUNCTION Stack.get_P(THIS AS Stack) AS T`           | `o.P` → `Stack.get_P(o)` |
| `PROPERTY SET P AS T`  | `SUB Stack.set_P(THIS AS Stack, BYVAL VALUE AS T)`   | `o.P = x` → `Stack.set_P(o, x)` |

The `.` in the lifted name cannot appear in a user identifier, so the names never collide (the
decompilation writes `Stack_Push`). `THIS.field` is an ordinary field access through a BYREF TYPE
parameter, and `THIS.Items(i) = v` assigns an array field element. The optimizer inlines trivial
members like any small procedure, treating `THIS` as the BYREF argument it is; a member inlined at
every call is dropped. `YIELD` is not allowed in a member (see [generators](#generators-yield)).

Gate: `TypeMethods`. Example: [TYPE method](PB36-DECOMPILATION.md#type-method).

### Properties

```basic
TYPE Rect
  PROPERTY Width AS LONG
  PROPERTY Height AS LONG
  PROPERTY GET Area AS LONG = THIS.Width * THIS.Height
  PROPERTY GET Size AS LONG
  PROPERTY SET Size AS LONG = 2 * VALUE
  PROPERTY SET Limit AS LONG
    FIELD = IF(VALUE > 100, 100, VALUE)
  END PROPERTY
  PROPERTY GET Limit AS LONG
END TYPE
DIM r AS Rect
r.Width = 3 : r.Height = 4 : r.Size = 5 : r.Limit = 250
PRINT r.Area; r.Size; r.Limit     ' 12  10  100
```

An accessor is `PROPERTY GET Name AS T` or `PROPERTY SET Name AS T`, with no parentheses (they are
reserved for indexed properties). A SET takes its type from its own `AS T`, else from its GET; a SET
with no type at all is an error. The incoming value is always `VALUE`. There are three shapes, told
apart from the header line alone:

- **Block**: header, statements, `END PROPERTY`. A GET sets its result with `Name = …`.
- **One-liner**: `PROPERTY GET Area AS LONG = expr` (the expression is the result) and
  `PROPERTY SET Size AS LONG = expr` (the expression is what is stored in the backing field).
- **Bodiless**: just the header; an automatic accessor over a hidden backing field `$Name`.

`PROPERTY Name AS T` without `GET`/`SET` declares both automatic accessors over one backing field.
Inside a block, `FIELD` names the backing field; that is how a validating block SET reaches the field
an automatic GET reads. A property that has no bodiless accessor and never names `FIELD` gets no
backing field. `FIELD` in a property without a type is an error, so it can never become an implicit
variable.

Removed forms, each an error that names the canonical one: `PROPERTY GET P() AS T`,
`PROPERTY SET P(BYVAL v AS T)` (read `VALUE`), the `=>` one-liners, and `FIELD =` in a SET one-liner.

Gate: `TypeMethods`. Example: [TYPE property](PB36-DECOMPILATION.md#type-property).

### Constructors

```basic
TYPE Point
  x AS LONG
  y AS LONG
  SUB Point(BYVAL px AS LONG, BYVAL py AS LONG)
    THIS.x = px
    THIS.y = py
  END SUB
END TYPE
DIM p = Point(3, 4)        ' declares p AS Point, then runs the constructor
p = Point(5, 6)            ' runs it again with p as THIS
PRINT p.x; p.y
```

A member SUB named like its TYPE is the constructor. `p = Type(args)` calls it with the assignment
target as the BYREF `THIS`; `DIM p = Type(args)` declares `p AS Type` first, and
`USING r = Type(args)` does the same (see [USING](#using)). `DIM p = Type(args)` for a TYPE without a
constructor is an error that suggests `DIM p AS Type`. `NEW Type { ... }` never runs the constructor.

Gate: `TypeMethods`. Example: [TYPE constructor](PB36-DECOMPILATION.md#type-constructor).

### OPERATOR overloading

```basic
TYPE Vec
  x AS LONG
  y AS LONG
  OPERATOR + (other AS Vec) AS Vec
    FUNCTION.x = THIS.x + other.x
    FUNCTION.y = THIS.y + other.y
  END OPERATOR
  OPERATOR = (other AS Vec) AS INTEGER
    FUNCTION = (THIS.x = other.x) AND (THIS.y = other.y)
  END OPERATOR
END TYPE
DIM a AS Vec, b AS Vec, c AS Vec
a.x = 1 : a.y = 2 : b.x = 10 : b.y = 20
c = a + b
PRINT c.x; c.y; c = a
```

`OPERATOR op (other AS T) AS R` inside a TYPE overloads a binary operator (`+`, `-`, `*`, `=`, `<`,
`MOD`, …). `THIS` is the left operand. The body sets its result like any FUNCTION: `FUNCTION = …`, or
`FUNCTION.field = …` for a TYPE result. `a + b` resolves to the overload at compile time. A
TYPE-returning operator writes straight into the assignment target (struct return), so it is used as
`c = a + b`; a scalar-returning one works in any expression.

Gate: `OperatorOverloading`. Example: [TYPE operator overload](PB36-DECOMPILATION.md#type-operator-overload).

### READONLY types

```text
TYPE Vec2 READONLY
  x AS LONG
  y AS LONG
  SUB Vec2(BYVAL ax AS LONG, BYVAL ay AS LONG)
    THIS.x = ax : THIS.y = ay      ' allowed: inside the constructor
  END SUB
END TYPE
DIM v = Vec2(1, 2)
v.x = 9                            ' compile error: field x of READONLY TYPE Vec2
```

Every field of a `READONLY` TYPE is write-once: a store is allowed only inside the TYPE's own
constructor. Automatic property setters go through the same check, so `obj.Count = x` outside the
constructor is a compile error too.

Gate: `TypeMethods`. Example: [READONLY TYPE](PB36-DECOMPILATION.md#readonly-type) (the decompilation is
the TYPE without the check).

### Layout control

```basic
TYPE Header ALIGN 4
  tag    AS BYTE        ' offset 0
  length AS LONG        ' offset 4
  flags  AS INTEGER     ' offset 8
END TYPE
TYPE Sector SIZE 512
  used AS INTEGER
END TYPE
TYPE RegView
  whole AS LONG
  lo    AS INTEGER AT 0
  hi    AS INTEGER AT 2
END TYPE
DIM h AS Header, s AS Sector, r AS RegView
PRINT LEN(h); LEN(s); LEN(r)     ' 12  512  4
```

A TYPE is byte-packed by default, as in genuine PBC.

- `PACKED` states that default.
- `ALIGN n` (1, 2, 4, 8 or 16) puts each field on an n-byte boundary, but never past its own natural
  alignment (a BYTE stays contiguous under `ALIGN 4`), and rounds the size up to a multiple of n.
- `SIZE n` pads the TYPE to exactly n bytes (n must be at least its natural size).
- `field AS T AT offset` places a field at an explicit offset; gaps and overlaps are allowed and the
  size runs to the highest field end.

The binder computes the offsets, so field access, array strides and whole-TYPE copies follow them
without any change in code generation.

Gate: `TypeLayout`. Examples: [TYPE layout ALIGN](PB36-DECOMPILATION.md#type-layout-align),
[TYPE explicit AT overlay](PB36-DECOMPILATION.md#type-explicit-at-overlay).

### Bit-field members

```basic
TYPE StatusReg
  Mode    AS BIT * 3      ' bits 0..2
  Enabled AS BIT          ' bit 3
  Level   AS BIT * 4      ' bits 4..7
END TYPE
DIM r AS StatusReg
r.Mode = 5 : r.Level = 12
PRINT r.Mode; r.Enabled; r.Level; LEN(r)    ' 5  0  12  1
```

`Name AS BIT * width` (width 1..64; `AS BIT` alone is width 1) occupies `width` bits. Consecutive
bit-fields pack densely into hidden `$bits` containers in declaration order, and a field never
straddles two containers:

- A container opens with the field that does not fit the open one and takes the capacity that field
  needs: 16 bits for a width of 1..16, 32 bits for 17..32, 64 bits for 33..64.
- Later fields join the open container while they fit; the first that does not opens the next one.
  Any non-bit field ends the run.
- A 16-bit container is a BYTE when its fields use at most 8 bits, otherwise a WORD. A 32-bit
  container is a DWORD, a 64-bit one a QWORD: every container is unsigned, as the fields are.

So a flag costs one byte, not a word, and `a AS BIT * 3`, `big AS BIT * 33`, `b AS BIT * 5`,
`mid AS BIT * 20`, `c AS BIT * 12` is a BYTE (`a`), a QWORD (`big`, `b`, `mid`: 58 of 64 bits) and a
WORD (`c`, which does not fit the 6 bits left): `LEN` 11.

A read has a type that holds the whole range 0..2^width−1: a field in a BYTE or WORD reads as before,
one in a DWORD as a DWORD and one in a QWORD as a QWORD, so a `BIT * 33` holding 2^32 + 5 prints
`4294967301` and a `BIT * 64` holds 0..2^64−1. The 33..63-bit fields read as a QWORD too, although a
QUAD would hold them: one rule for every wide field, and like a DWORD field's their reads compare and
divide unsigned. The PB 3.5 decompilation spells a QWORD container `QUAD` (PB 3.5 has no unsigned
64-bit type) and carries the value there with the QWORD helpers, so every field round-trips exactly,
`BIT * 64` included.

A compile-time constant outside the field's range is an error (`value 8 is out of range for bit-field
StatusReg.Mode (BIT * 3 holds 0..7)`); so is a negative constant, a float constant that rounds out of
range, and the same constant in a `NEW StatusReg { .Mode = 8 }`. A value computed at run time,
including `r.Mode += 1`, is masked to the width instead (`7 + 1` stores 0).

Lowering is pure binder arithmetic: a read is `(r.$bits0 >>> offset) AND mask`, a write is the
read-modify-write `r.$bits0 = (r.$bits0 AND clearMask) OR ((v AND mask) << offset)`. In a DWORD or
QWORD container the masks carry the `???` / `&&` suffix (a QWORD has no suffix of its own; the QWORD
operand dominates) and a computed value is masked as `CQUD(v)`, so
nothing narrows to a LONG. The optimizer then shortens the common cases: a constant write folds to one
literal (`s = s AND 248 OR 5`; writing 0 drops the OR), a field that fills its container reads and
writes the container directly, and a field that reaches the container's top bit reads with a shift
alone.

Gate: `BitFields`. Example: [TYPE bit-field members](PB36-DECOMPILATION.md#type-bit-field-members).

### Nullable types

```basic
DIM age AS INTEGER?
DIM k AS INTEGER
k = -1
age = 30
PRINT age ?? k        ' 30
age = NOTHING
PRINT age ?? k        ' -1
IF age.HasValue THEN PRINT age.Value
age = 7
DIM n%
n% = age + 5          ' 12; reading an empty nullable here is error 5
PRINT n%
```

`DIM x AS T?` is a value-type TYPE with a `Value` field of type T and an INTEGER `HasValue` flag
(internally `$nul@Integer`, `S_nul_Integer` in the decompilation). `x = value` sets both, `x = NOTHING`
clears the flag, and `x = otherNullable` copies both.

- `x ?? d` is `IF(x.HasValue, x.Value, d)`; `d` is evaluated only when `x` is empty. The result type
  is the [IF()](#ternary-if) common type of the value and the fallback.
- A nullable used as a value (an arithmetic or comparison operand, or assigned to a plain variable)
  reads `.Value`, but first checks `HasValue`: an empty nullable raises error 5, the number `REQUIRE`
  uses, instead of silently reading 0 or "". The decompilation writes the check as
  `IF NOT (x.HasValue) THEN ERROR 5`. `x.Value` and `x.HasValue` written out are plain field accesses
  without a check.
- `??` is the coalescing operator only with whitespace before it: `a ?? 15`, or `a?? ?? 5` for a WORD
  `a??`. Glued to a name it is always the WORD suffix (`a??`, `w??(i)`); the glued forms `a??15`,
  `a????5` and `f(x)??5` are an error that asks for the space. In type position a type keyword with a
  single `?` (`LONG?`) is the nullable marker.
- Nullable variables are supported with integer, float and string values. A TYPE field or array
  element cannot be nullable directly; use a TYPE with explicit `Value`/`HasValue` fields.
- The parts of a `STRING?` are two ordinary variables, a STRING and an INTEGER (`S_val_s` and `S_has_s`
  in the decompilation), because a TYPE holds no dynamic string. An intrinsic reads its value too:
  `LEN(s)` is the length of the string, and error 5 when `s` is empty. A `STRING?` cannot be a
  parameter; pass `s.Value` and `s.HasValue`.

Gate: `NullableTypes`. Example: [Nullable type](PB36-DECOMPILATION.md#nullable-type). See also
[null-conditional access](#null-conditional-access).

### Wide integers (INT128 … UINT512)

```basic
DIM a AS INT512, b AS INT512
a = 1
a = a << 500
a = a + 12345              ' 2^500 + 12345
b = -987654321
PRINT a \ b; a MOD b       ' every digit
IF a * b < 0 THEN PRINT "negative"
DIM lo&
lo& = b                    ' truncates to the low 32 bits
PRINT lo&
```

`INT128`, `INT256`, `INT512` and unsigned `UINT128`, `UINT256`, `UINT512` are fixed-size integers
stored as little-endian 16-bit words (8, 16 or 32 of them), so they run on any 8086.

- **Conversions.** A constant stores its sign-extended words directly; a narrow runtime value is
  extended by its own signedness; `wide = wideVar` copies the low words and extends; `narrow = wide`
  truncates to the low word(s).
- **String counts.** A count or position given to `STRING$`, `SPACE$`, `LEFT$`, `RIGHT$`, `MID$` or
  `INSTR` may be a QWORD or a wide integer. Such a count is not truncated to its low word. It is
  *saturated* to the INTEGER range, so `STRING$(n, 65)` with `n` a UINT512 holding 65537 (or 2^100)
  raises Error 15 "String too long", the error any count above the `$STRING` limit raises. It never
  returns a short string. `LEFT$` and `RIGHT$` take the whole string, `MID$` and `INSTR` start past
  its end, and a hugely negative count behaves like any negative one. Free string memory is still
  the runtime's own limit (Error 14). A constant count saturates at compile time. The types pb35
  already has (WORD, LONG, DWORD, QUAD) keep pb35's low-word truncation, so a pb35 program behaves
  the same under pb36. Where the optimizer's value facts prove a QWORD count small (`x AND 255`,
  `y MOD 100`, a widened BYTE, a `FOR` counter with small constant bounds), no check is left: the
  count compiles exactly as an INTEGER count does. A wide (INT128 … UINT512) count lives in words
  those facts cannot read, so the check is a call to `pb_wide_count`. The exceptions are a direct
  mask by a constant up to 32767 (`x AND 255`), taken from the low word alone, and a direct
  remainder by a constant up to 32768 (`y MOD 100`). STRING$'s character code keeps only its low
  byte at any width (300 is 44, −1 is 255), exactly as an INTEGER or LONG code does. Gate:
  `SaturatingStringCounts`.
- **Operators.** `+ - * \ MOD AND OR XOR NOT`, unary `-`, the comparisons, and `<<`, `>>` (keeps the
  sign) and `>>>` (fills with zeros), all at the wider operand's width. `\` truncates toward zero and
  `MOD` takes the dividend's sign; a zero divisor is error 11. `EQV`, `IMP` and the rotates `<<>` /
  `<>>` take the wider operand's type. `/`, `^` and any operator with a SINGLE/DOUBLE/EXT operand
  compute in EXT, whose 64-bit mantissa is the closest a float comes (comparisons stay INTEGER);
  a wide value converts to and from the floating types.
- **Equates** beyond QUAD hold their exact value: `%E = 170141183460469231731687303715884105727`
  is an INT128 constant, and constant arithmetic past QUAD's range stays exact.
- **PRINT / STR$** write the full decimal value, up to all 155 digits of an INT512. So do `PRINT #`
  and `WRITE` / `WRITE #` (without the leading blank); `INPUT` / `INPUT #`, `READ` and `VAL` parse a
  decimal item exactly, digits past the width wrapping as any store does. `PUT` / `GET` move the raw words,
  low word first (16, 32 or 64 bytes).
- **Statements.** `SELECT CASE` takes a wide subject (values, ranges and `CASE > x` comparisons,
  each at the wider of subject and value), and a native subject meets a wide CASE value at the wide
  width. `IF(c, a, b)` evaluates only its taken arm; `x IN lo TO hi` compares at the wide width.
  `BIT(w, n)` reads one bit (0 outside the value). `SWAP`, `INCR` / `DECR [, amount]`,
  `SHIFT LEFT|RIGHT` (logical), `ROTATE LEFT|RIGHT` (any count, modulo the width) and
  `BIT SET|RESET|TOGGLE` work in place on wide variables and array elements, and a wide variable can
  count a `FOR` loop.
- **Radix and USING text.** `HEX$`, `OCT$` and `BIN$` write every digit of the value at its width
  (an INT128 −1 is 32 `F`s), with the optional digit count padding or keeping the low digits as for a
  narrow value; `PRINT USING` writes the exact digits; `VAL` reads `&H`, `&O` and `&B` text.
- **FUNCTION results.** A FUNCTION may return a wide type and be called anywhere a wide value is
  allowed, including as an argument of itself; the result travels through a cell of the caller's, so a
  BYREF argument that is also the destination is not overwritten early. `CALL` discards it.
- **Literals.** An unsuffixed decimal literal beyond the QUAD range is exact and takes the smallest
  signed wide type that holds it (128, 256, 512), or UINT512 if only that does. Radix literals beyond
  64 bits follow the signed-at-width rule; a leading zero asks for an unsigned magnitude. A magnitude
  beyond 512 bits is an error. Suffixed literals, fractions and exponents keep their usual meaning.
- **Storage.** Arrays and TYPE fields of a wide type have the declared byte width and behave like wide
  variables. A BYREF wide parameter aliases an addressable argument of the same type, otherwise it
  receives a converted temporary; BYVAL receives a private copy.

The middle end treats wide arithmetic and bitwise operations as first-class IR instructions; scalar
targets legalize them with `Ir/WideIntegerHelpers.cs`, while division (with error 11), shifts,
conversions and decimal formatting keep their word-buffer helpers. One copy of each helper serves all
three widths and loops over the words, constants are data words copied in by one call, and the frame
cells intermediate values pass through are reused from statement to statement, so an unoptimized
INT512 program needs no `$STACK` on the 8086 and an INT512 program fits the C64's memory. `WideIntegerArithmeticTests` checks
every operator on the 8086 (optimized and not), x86-32, x64 and the 6502 against `BigInteger`.

`--emit-basic` lifts a wide integer faithfully. Each width becomes a `UNION pbW128` (`pbW256`,
`pbW512`) of 16-bit words, `w(0)` lowest, overlaid with `q`, `l`, `d`, `i` and `b` views of the low
bits, so storage, TYPE layouts and narrowing (`lo& = b` is `lo& = b.l`) match the native build. Each
operation is a generated SUB or FUNCTION on the words, its name ending in the width and written only
when used: `pbWAdd`, `pbWSub`, `pbWMul`, `pbWDM` (`\` and `MOD`, error 11 on a zero divisor),
`pbWC` (a comparison is `pbWC128(a, b, signed) < 0`), `pbWSh`, `pbWBit`, `pbWNeg`, `pbWNot`, `pbWX`
(between widths), and `pbWS` for `PRINT` / `STR$`. An expression is computed into `pbtmp` temporaries, the last operation
straight into the assigned variable. A FUNCTION returning a wide value becomes a SUB with a trailing
`pbres` parameter passed by reference, and a BYVAL wide parameter becomes BYREF to a copy the caller makes.
`SizedIntegerLiftTests` recompiles the lifted programs as pb35 and checks them against `BigInteger` on
the 8086.

Gate: `WideIntegers`. Example: [Wide integer (INT128)](PB36-DECOMPILATION.md#wide-integer-int128).

### Discriminated unions

```basic
UNION Shape
  CASE Circle
    Radius AS SINGLE
  CASE Rect
    W AS INTEGER
    H AS INTEGER
  CASE Dot
END UNION
DIM s AS Shape
s = Rect(3, 4)
IF s IS Rect r THEN PRINT r.W * r.H
SELECT CASE s
  CASE Circle c
    PRINT c.Radius
  CASE Rect r2
    PRINT r2.W + r2.H
  CASE Dot
    PRINT "dot"
END SELECT
```

A `UNION` whose members are `CASE` tags with per-case fields. The parser lowers it to a TYPE with a
hidden `$tag` INTEGER and one view TYPE per case (`Shape_Circle`, …), all overlapping at offset 2.
Case names are module-wide constructors: `s = Rect(3, 4)` stores the tag and the fields, `s = Dot`
only the tag.

`s IS Rect r` tests the tag and binds `r` to a **copy** of the payload, taken before the enclosing
statement (an unconditional byte copy, harmless when the tag does not match). Writing to `r` does not
change `s`. The test works in `IF`/`ELSEIF`, in an `IF()` condition and as a `SELECT CASE` selector
(`CASE Tag [binding]`). A binding in a loop test is an error, because the copy would be taken once
instead of per pass. Mixing pattern selectors and ordinary selectors in one SELECT is an error.

A SELECT over union tags must cover every tag, payloadless ones included, or end with `CASE ELSE`;
a missing tag is an error that lists the uncovered cases. Comma-separated tags count one by one and
names are case-insensitive. Duplicate tags, tags of another union, a subject of the wrong type, and
more than one or a non-final `CASE ELSE` are errors even when an ELSE would cover the gap. Nested
SELECTs are checked independently.

Gate: `DiscriminatedUnions`. Example: [Discriminated unions + IS pattern tests](PB36-DECOMPILATION.md#discriminated-unions--is-pattern-tests).

### Tuples and multiple return values

```basic
FUNCTION DivMod(BYVAL a AS LONG, BYVAL b AS LONG) AS (LONG, LONG)
  DivMod.Item1 = a \ b
  DivMod.Item2 = a MOD b
END FUNCTION
DIM q&, r&, x&, y&
q&, r& = DivMod(17, 5)
PRINT q&; r&
x& = 1 : y& = 2
x&, y& = (y&, x&)          ' swap
PRINT x&; y&
```

`AS (T1, T2, …)` is a tuple type: a synthesized value TYPE with fields `Item1` … `ItemN`. A FUNCTION
returning one uses struct return; `a, b = F()` destructures it. A tuple literal `(a, b)` builds a value
(`t = (99, "x")`), and `a, b = (b, a)` is a parallel assignment: every right-hand value is read into a
temporary first, so swaps and longer rotations are simultaneous.

Gate: `Tuples`. Examples: [Tuple return + destructuring](PB36-DECOMPILATION.md#tuple-return--destructuring),
[Tuple literal parallel assignment (swap)](PB36-DECOMPILATION.md#tuple-literal-parallel-assignment-swap).

### Compile-time generics

```basic
TYPE Stack OF T
  Count AS INTEGER
  Items(1 TO 10) AS T
  SUB Push(BYVAL v AS T)
    INCR THIS.Count
    THIS.Items(THIS.Count) = v
  END SUB
  FUNCTION Pop() AS T
    Pop = THIS.Items(THIS.Count)
    DECR THIS.Count
  END FUNCTION
END TYPE
FUNCTION Max OF T (BYVAL a AS T, BYVAL b AS T) AS T
  Max = IF(a > b, a, b)
END FUNCTION
DIM s AS Stack OF LONG
s.Push 10
PRINT s.Pop(); Max(3, 4); Max OF LONG (5, 2)
```

`TYPE Name OF T` and `SUB`/`FUNCTION Name OF T` declare templates; several parameters are written
`OF (K, V)` (parentheses are required for more than one, so `DIM a AS T OF X, b AS U` stays
unambiguous). `AS Name OF type` instantiates a TYPE; a generic procedure is called with its type
arguments inferred from the arguments (`Max(3, 4)`), or explicitly (`Max OF LONG (3, 4)`). A type
parameter that appears only in the result type must be given explicitly.

Generics are monomorphized before binding: each distinct instantiation becomes an ordinary TYPE or
procedure, so methods, properties, constructors, generators and `READONLY` all work per instance, and
there is no runtime type information, boxing or dispatch. A program without templates is unchanged.

- **Constraints.** `OF T AS NUMERIC` restricts T to numeric scalars (including wide integers and the
  fixed/decimal types; strings, pointers and aggregates are not numeric); `AS ANY` or no constraint
  accepts any type. Each parameter in a list may have its own. Aliases are resolved before checking.
  A violation names the parameter and the constraint; an unknown constraint or a duplicate parameter
  name is a syntax error.
- **Recursion.** A TYPE containing itself by value is a `recursive TYPE` error; a pointer to itself is
  fine. `Node OF T PTR` is a pointer to `Node OF T`; `Node OF (T PTR)` passes a pointer type as the
  argument.
- **Inference** matches nested constructed types recursively; repeated occurrences of a parameter must
  agree, and conflicting or missing evidence is an error.
- **Names.** An instance is named with `@` separators, `Box@Long`, `Pair@Integer@String`, which no user
  identifier can contain; nested arguments and pointer shapes are delimited so different argument
  trees never share a name. The decompilation writes `Box_Long`, `Max_Integer`.

Gate: `Generics`. Examples: [Generic TYPE](PB36-DECOMPILATION.md#generic-type),
[Generic procedure](PB36-DECOMPILATION.md#generic-procedure-type-inferred-from-arguments).

## Expressions

### Exact integer arithmetic

```basic
DIM a AS DWORD, w AS WORD, l AS LONG
a = 4294967295 : a = a * a : PRINT a      ' 1 (wraps at the store)
w = 65535 : w = w * w : PRINT w           ' 1
l = 2147483000
PRINT l + 1000                            ' 2147484000: the whole sum, as an integer
PRINT 30000 * 30000                       ' 900000000, not 9E+8
```

PB 2.0 to 3.5 compute integer `+`, `-` and `*` in floating point (SINGLE for 16-bit operands,
DOUBLE for 32-bit ones) and narrow only at the store. pb36 computes them as integers, exactly, at a
width that holds every result the operands allow, and wraps two's-complement only where a narrower
store takes the value. No float is involved, so a 32-bit product is never rounded, and a store that
wraps never raises error 6.

- **Result type.** The narrowest of INTEGER, LONG and QUAD that holds the exact result: `INT8 *
  INT8` and `BYTE + 1` are INTEGER, `INTEGER + INTEGER` and `WORD + WORD` LONG, `LONG + LONG`,
  `LONG * INTEGER` and `DWORD - DWORD` QUAD, and `DWORD * DWORD`, which only an unsigned 64-bit type
  holds, QWORD. A literal operand counts with its own value, so `b? + 1` stays INTEGER. An operand
  that is already 64-bit (or wide) keeps the old rule: the result has the wider operand's type and
  wraps at its width.
- **Unary minus** follows the same rule: `-n%` is a LONG, `-n&` a QUAD. A negative literal has the
  type of its value: `-1` is INTEGER (so `IF(c, 1, -1)` and `x ?? -1` stay INTEGER),
  `-2147483648` LONG, and `-9223372036854775808` is the QUAD minimum, so INT64 compares and
  `CASE` values against it stay scalar.
- **Stores.** Assigned straight to an integer, the expression is computed at the store's width
  (at least 16 bits): `c& = a& + b&` is a 32-bit addition. The low bits of `+ - *` and of the
  bitwise operators do not depend on the width, so the stored value is the same. Arguments passed to a
  parameter take the parameter's width the same way. Array subscripts, and the address, position,
  count and channel arguments of intrinsics (`PEEK`, `MID$`, `LEFT$`, `INSTR`, `SEEK`, ...), take
  LONG width, and a `CHR$` code INTEGER width.
- **Unchanged.** `/` and `^` are floating-point as before. `$ERROR OVERFLOW ON` keeps PB's typing,
  so the error 6 traps still fire at the operand's own width. Pointer arithmetic keeps its typing.
- **Equates** are exact too: a constant expression whose value leaves QUAD's range becomes a wide
  constant (`%BIG = 4294967296 * 4294967296 * 4294967296` is an INT128), up to 512 bits.

`$COMPAT pb35` (or any older dialect) restores the float promotion. Gate: `ExactIntegerArithmetic`.
`ExactIntegerArithmeticTests` checks wrapping stores and exact unstored results on the 8086
(optimized and not), x86-32, x64 and the 6502 against `BigInteger`.

### Compound assignment

```basic
n% = 5 : s$ = "a"
n% += 1 : n% *= 3 : n% <<= 1
s$ &= "b"
PRINT n%; s$
```

`target OP= value` for `+= -= *= /= \= ^= &=` and the shift/rotate forms `<<= >>= >>>= <<>= <>>=`.
The parser rewrites it to `target = target OP value`, reusing the target node on both sides. A bare
procedure name after `+=`/`-=` is an error unless the target is an [event](#events): on a DWORD it
would be arithmetic on a silent call (`write Ticks() to use its result, or CODEPTR32(Ticks) for its
address`).

Gate: `CompoundAssignment`. Example: [Compound assignment operators](PB36-DECOMPILATION.md#compound-assignment-operators).

### Ternary IF()

```basic
x% = 0
PRINT IF(x% = 0, 42, 100 \ x%)    ' 42, and no division by zero
```

`IF(condition, whenTrue, whenFalse)` is an expression that evaluates only the selected branch; code
generation emits a real branch. The result type is the common type of the branches: the wider of two
numeric types, STRING for two strings, and an error when they are mixed. A constant condition folds
to its branch at compile time. `IF` is a reserved statement keyword, so `IF(` in an expression shadows
nothing. There is no `IIF`.

A negative literal arm has the type of its value, so `IF(c, 1, -1)` (and `x ?? -1`) is an INTEGER
(see [exact integer arithmetic](#exact-integer-arithmetic)).

Gate: `TernaryIf`. Example: [Short-circuit ternary IF()](PB36-DECOMPILATION.md#short-circuit-ternary-if).

### ANDALSO / ORELSE

`a ANDALSO b` and `a ORELSE b` stop as soon as the result is known, unlike PB's bitwise `AND`/`OR`.
The parser lowers them to the ternary, `a ANDALSO b` → `IF(a, b <> 0, 0)` and `a ORELSE b` →
`IF(a, -1, b <> 0)`, so the result is the PB truth value -1 or 0. `ANDALSO` has `AND` precedence,
`ORELSE` that of `OR`.

Gate: `ShortCircuitOps`. Example: [Short-circuit ANDALSO / ORELSE](PB36-DECOMPILATION.md#short-circuit-andalso--orelse).

### Shift and rotate operators

| operator | meaning |
|----------|---------|
| `<<`  | shift left |
| `>>`  | shift right, arithmetic for a signed operand (fills with zeros for BYTE/WORD/DWORD) |
| `>>>` | shift right, logical |
| `<<>` | rotate left |
| `<>>` | rotate right |

The width is the left operand's integral type. Every count is defined, constant or run-time: a
rotate turns by the count modulo the width, `<<` and `>>>` by a count at or past the width give 0,
and `>>` gives 0 or −1 by the sign (a negative count reads as a large unsigned one). The `SHIFT` and
`ROTATE` statements follow the same rules in pb36. The 8086 shifts a LONG or QUAD by a run-time
count one bit per pass, the count capped at the width. They bind looser than `+`/`-` and tighter than the
comparisons, and each has a compound form. The older PB 3.0 statements `SHIFT LEFT/RIGHT` and
`ROTATE LEFT/RIGHT` are still accepted; note that `SHIFT RIGHT n%, 1` is logical, i.e. `n% >>>= 1`.
The aliases `<<<` (for `<<`) and `|` (for `OR`), with `<<<=` and `|=`, were removed; each is an error
that names the replacement. These character sequences were never valid pb35, so no program changes
meaning.

Gate: `ShiftRotateOps`. Example: [Shift / rotate operators](PB36-DECOMPILATION.md#shift--rotate-operators).

### Bit intrinsics

Built-in functions over the bits of any integer type, INT8 to UINT512 and the classic names. **The
width W is the argument's own static type**, and a signed argument is read as its two's-complement
pattern: `POPCNT(b)` of an INT8 holding -1 is 8, of an INT32 holding -1 it is 32. An unsuffixed
literal has its usual type, so `&HFF00` is the INTEGER -256; write `&HFF00&` or a converter
(`LZCNT(CDWD(x))`) to choose another width. A float, string or TYPE argument is a compile error.

| function | result | at width W |
|----------|--------|------------|
| `POPCNT(x)` | INTEGER | number of 1 bits |
| `ZEROCNT(x)` | INTEGER | number of 0 bits, W - POPCNT(x) |
| `LZCNT(x)` | INTEGER | leading zeros from bit W-1 down; `LZCNT(0)` = W |
| `TZCNT(x)` | INTEGER | trailing zeros from bit 0 up; `TZCNT(0)` = W |
| `LOCNT(x)` | INTEGER | leading ones, `LZCNT(NOT x)`; W for all ones |
| `TOCNT(x)` | INTEGER | trailing ones, `TZCNT(NOT x)`; W for all ones |
| `PDEP(src, mask)` | mask's type | "stuffing": the low bits of src, in order, placed at the 1 bits of mask from the lowest up; all other bits 0. src is first converted to mask's type |
| `PEXT(src, mask)` | src's type | "selecting": the bits of src at the 1 bits of mask, lowest first, packed into the low bits; mask is first converted to src's type |
| `BSWAP(x)` | x's type | the W/8 bytes reversed; an 8-bit value is unchanged |
| `BITREV(x)` | x's type | the W bits reversed (bit i to bit W-1-i) |
| `SHUFFLE(x, sel)` | x's type | byte shuffle by the PSHUFB rule: result byte i is 0 when bit 7 of byte i of sel is set, else byte `(sel.byte(i) AND (W/8 - 1))` of x. sel is converted to x's type. For a DWORD `d`, `SHUFFLE(d, &H00010203&)` = `BSWAP(d)` |

The counts never raise an error. The conversions of a second operand (PDEP's src, PEXT's mask,
SHUFFLE's selector) are a store's: truncated to the width, or extended by the operand's own sign.

**Sized converters.** `CINT8`, `CQWD` (QWORD), `CINT128`, `CINT256`, `CINT512`, `CUINT128`,
`CUINT256`, `CUINT512` convert any numeric value to their type the way a store does: an integer wraps
to the width (two's complement, never an overflow error), a wide value keeps its low bits, and a real
is rounded half to even first (`CINT8(2.5)` = 2, `CINT8(-129.5)` = -130 wrapped to 126). A real
outside the 64-bit range converted to INT8 or QWORD is unspecified; the wide converters take any real.
The 16-, 32- and 64-bit types keep their classic converters (`CINT`, `CWRD`, `CLNG`, `CDWD`, `CQUD`).

**Binary string forms.** `MKQWD$(q)`/`CVQWD(s$)` (QWORD) go with PowerBASIC's own `MKQ$`/`CVQ` (QUAD)
as eight-byte members of the `MKL$`/`CVL` family. `MKBITS$(x)` writes the W/8 bytes of any integer, low
byte first, and `CVBITS(type, s$)` reads them back as the named integer type
(`CVBITS(INT128, s$)`). `CVQWD` and `CVBITS` read a string shorter than W/8 bytes as if
padded with zero bytes, where `CVQ` and the rest of the classic family raise error 5; extra bytes are
ignored.

**Names a program already uses.** The names are pb36 built-ins only. A program's own SUB or FUNCTION
of the same name keeps its meaning in every dialect, pb36 included, and an array or variable of that
name is unaffected. In pb35 and older dialects a call of one with no such procedure is the error
"bit intrinsics ... requires PowerBASIC 3.6".

**Code.** Every target computes the functions over the value's 16-bit words with one helper per
function (the 8086 and the 6502 never see a 64-bit operation for them). On x86-32 and x64 a count,
BSWAP, PDEP or PEXT of a 16-, 32- or (x64) 64-bit value becomes the instruction itself when `$CPU`
grants the feature and `$ISA` does not say `EMULATE`: POPCNT needs `POPCNT`, LZCNT and TZCNT need
`BMI` (on an older CPU their encodings decode as BSR and BSF), PDEP and PEXT need `BMI2`, BSWAP a
486. `$ISA POPCNT ERROR` on a target without the feature refuses the build instead of falling back.
The x86-16 target never uses them. `--emit-basic` lifts each call to a generated PB 3.5 helper over a
word UNION (`pbW64` for the types up to 64 bits).

Gate: `BitIntrinsics`. Example: [Bit intrinsics](PB36-DECOMPILATION.md#bit-intrinsics-popcnt-lzcnt-pdep-bswap-).

### Scaled pointer arithmetic

`ptr +* index` and `ptr -* index` move a typed pointer by `index * SIZEOF(target)`, the scaling
`@p[index]` uses: `p +* 1` advances an `INTEGER PTR` by 2 bytes and a `LONG PTR` by 4. The result has
the pointer's type, so it chains and assigns. The arithmetic is offset-only real-mode arithmetic (the
segment stays, the offset wraps at 64 KiB), like `@p[i]`. Raw `ptr + n` keeps its unscaled DWORD
meaning.

Gate: `PointerArithmetic`. Example: [Scaled pointer arithmetic](PB36-DECOMPILATION.md#scaled-pointer-arithmetic).

### IN membership test

```basic
x% = 7
IF x% IN 1 TO 10 THEN PRINT "in range"
IF x% IN {2, 3, 5, 7 TO 9} THEN PRINT "listed"
```

`x IN lo TO hi` lowers to `(x >= lo) AND (x <= hi)`; `x IN {a, b, lo TO hi}` to an OR chain of
per-element tests. The tested value is evaluated once per element, so it should have no side
effects. `IN` is how pb36 tests a range: there is no chained comparison, so `lo <= x <= hi` keeps its
pb35 meaning `(lo <= x) <= hi`.

Gate: `InOperator`. Example: [IN membership test](PB36-DECOMPILATION.md#in-membership-test).

### Interpolated strings

```basic
n% = 42 : x! = 3.14159
PRINT $"n = {n%}, x = {x!:##.##}, braces {{}}"   ' n = 42, x =  3.14, braces {}
```

`$"text {expr} {expr:fmt}"` is a string literal with holes; the `$` sits directly before the quote.
It lowers to an ordinary string concatenation (written with `+` in the decompilation):

- a literal run is a string literal;
- a STRING hole is used as it is;
- a numeric hole becomes `LTRIM$(STR$(expr))`, so there is no leading sign space: `$"[{n}]"` is
  `[42]`, or `[-42]` for a negative value;
- `{expr:fmt}` becomes `USING$(fmt, expr)`, the PRINT USING formatter, so `{x:###.##}` prints exactly
  like `PRINT USING "###.##"; x`.

`{{` and `}}` are literal braces. A `"` inside a hole opens a nested string. A hole of any other type
(a TYPE, an array) is an error. `$""` is the empty string. The lexer only treats `$` as an
interpolation when a `"` follows immediately, so pb35 source, where `$` is a suffix or metacommand
start, is untouched.

Gate: `StringInterpolation`. Example: [Interpolated strings](PB36-DECOMPILATION.md#interpolated-strings).

### Collection literals

```basic
DIM a%() = {10, 20, 30}
DIM b%(5) = {1, 2}
DIM c = {1, ..a%(), 5 TO 7}
DIM d = {..c(1 TO 2), ..c(^2 TO)}
PRINT UBOUND(a%); b%(5); UBOUND(c); c(4); d(0)
```

`{ ... }` initializes an array in a `DIM`. Without a size the array is sized to fit; with one,
elements not listed stay zero. An element is a value, an inclusive integer range `lo TO hi`
(expanded), a spread `..arr()` of a one-dimensional **static** array, or a slice spread `..arr(lo TO
hi)` whose bounds may be omitted or from-end (`^n`). Slice-spread bounds must be compile-time
constants, because the array is sized at compile time. The literal lowers to one element assignment
per value.

Without `AS` or a suffix the element type is inferred from the values by the same rule as
`DIM x = value`, and the array takes the widest: `{1, 2, 3}` is INTEGER, `{1, 100000}` LONG,
`{1.5, 2.5}` SINGLE, `{1, 2.5}` DOUBLE, `{"x", "y"}` STRING. Mixing strings and numbers is an error that
asks for a type.

`{ }` is the only collection literal; the same braces list the set of an [IN](#in-membership-test)
test. The square-bracket form `[v1, lo TO hi]` was removed and is an error that asks for braces (`[ ]`
keeps its other meanings, `@p[i]` and `?[`). Ranges are written `lo TO hi`; there is no `lo..hi`. Not
supported: spreading a dynamic array and the `{^3}` count-from-end form.

Gate: `ArrayInitializer`. Examples: [Array initializer literals](PB36-DECOMPILATION.md#array-initializer-literals),
[Array construction with slice spreads](PB36-DECOMPILATION.md#array-construction-with-slice-spreads).

### From-end index

`arr(^n)` is the n-th element from the end; `arr(^1)` is the last. The binder rewrites it to
`arr(UBOUND(arr) - n + 1)` (a constant for a static array, a descriptor read for a dynamic one), so it
works for reading and writing and for every array class. It is valid only as a subscript.

Gate: `FromEndIndex`. Example: [From-end array index](PB36-DECOMPILATION.md#from-end-array-index).

### Array slices

```basic
DIM a(1 TO 6) AS INTEGER, b() AS INTEGER, v AS INTEGER
FOR v = 1 TO 6 : a(v) = v * 10 : NEXT
b() = a(2 TO ^2)              ' copies 20, 30, 40, 50 into b(0 TO 3)
FOR EACH v IN a(TO 2)
  PRINT v;
NEXT
PRINT UBOUND(b); b(0)
```

`a(lo TO hi)` is a slice of a one-dimensional array. Either bound may be omitted (meaning LBOUND or
UBOUND) or written from the end (`^n`). A slice is a **copy, never a view**, and it appears in exactly
two places:

- `b() = a(lo TO hi)` copies into the dynamic array `b`, redimensioned 0-based; the bounds are runtime
  expressions, evaluated once into temporaries;
- `FOR EACH v IN a(lo TO hi)` iterates the elements.

Anywhere else a slice is an error. A slice spread inside a [collection literal](#collection-literals)
is the one form that needs constant bounds.

Gate: `ArraySlices`. Example: [Array slices](PB36-DECOMPILATION.md#array-slices).

### Null-conditional access

`obj?.member` and `obj?[index]` on a [nullable](#nullable-types) lower to
`IF(obj.HasValue, obj.Value.member, fallback)`, where the fallback is the `??` default
(`obj?.m ?? d`), or a zero (or "") of the member's type when there is none. A single `?` glued before
`.` or `[` is this operator, not a BYTE suffix; a scalar has no members, so no pb35 meaning is lost.

Gate: `NullConditional`. Example: [Null-conditional access ?. and ??](PB36-DECOMPILATION.md#null-conditional-access--and-).

## Procedures

### Expression-bodied FUNCTION

```basic
FUNCTION Square&(BYVAL n AS LONG) = n * n
PRINT Square&(7)
```

`FUNCTION F(...) [AS T] = expression` declares a function whose whole body is one result expression,
like `DEF FN`'s `= expr`. The parser turns it into `FUNCTION = expression`. `=` is the only spelling;
`FUNCTION F() => expression` is an error that names it, for methods as well.

Gate: `ExpressionBodiedProc`. Example: [Expression-bodied FUNCTION](PB36-DECOMPILATION.md#expression-bodied-function).

### TYPE results and BYVAL TYPE parameters

A FUNCTION may return a TYPE by value (`FUNCTION MakeP(...) AS Point`); the result is written straight
into the assignment target (struct return, no copy). An internal BASIC/PASCAL procedure with a
`BYVAL` TYPE parameter receives a private copy, so member writes do not reach the caller; this says
nothing about foreign aggregate ABIs. Both are also accepted by this compiler's pb35 dialect, so they
have no pb36 gate. Struct return is what [tuples](#tuples-and-multiple-return-values),
TYPE-returning [operators](#operator-overloading) and [Outcome](#outcome-and-propagate) build on.

### Overloading

Several SUBs/FUNCTIONs may share a name when their parameter signatures differ. A call resolves to the
unique arity match, then, among candidates of the same arity, to the one with the most exact
argument-type matches. A second definition with an identical signature is the usual
"already defined" error; a `DECLARE` is matched to its definition by signature. Each overload gets
its own label, and the first keeps the plain name, so a program without overloads is unchanged.

Gate: `SubFunctionOverloading`. Example: [SUB/FUNCTION overloading](PB36-DECOMPILATION.md#subfunction-overloading).

### Default parameters

```basic
SUB Foo(x AS INTEGER, y AS INTEGER = 10)
  PRINT x; y
END SUB
Foo 1
Foo 1, 2
```

A parameter with `= value` is optional, and trailing ones may be omitted at the call; the default is
evaluated at the call site. The definition holds the default (a `DECLARE` may leave it out). It
combines with overloading through the same optional-parameter rules.

Gate: `DefaultParameters`. Example: [Default parameter values](PB36-DECOMPILATION.md#default-parameter-values).

### Named arguments

`Foo(y := 5, x := 1)` passes arguments by parameter name. The binder puts them into positional order
(positional arguments first) and fills omitted parameters with their defaults. An unknown or
duplicate name, a positional argument after a named one, or a missing argument is an error.

Gate: `NamedArguments`. Example: [Named arguments](PB36-DECOMPILATION.md#named-arguments).

### Nested procedures

```basic
SUB Outer()
  DIM total AS LONG
  SUB AddIt(BYVAL v AS LONG)
    total = total + v
  END SUB
  AddIt 3
  AddIt 4
  PRINT total
END SUB
Outer
```

A SUB or FUNCTION defined inside another procedure may use the outer procedure's scalar locals. It is
lifted to its own procedure (`Outer$AddIt`), and each outer local it uses becomes a hidden BYREF
parameter that every call passes, so the capture is true stack capture with no heap. A nested
procedure can be called only from its enclosing procedure. Limits: one level of nesting, and scalar
captures only (an outer array is not visible).

Gate: `NestedProcedures`. Example: [Nested local SUB/FUNCTION (stack capture)](PB36-DECOMPILATION.md#nested-local-subfunction-stack-capture).

### Lambdas

```basic
TYPE BinOp AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
SUB Demo()
  DIM base AS LONG
  base = 100
  DIM add AS BinOp
  add = FUNCTION(a, b) = a + b + base        ' types inferred from BinOp; captures base
  PRINT add(1, 2)
  DIM show = SUB(y AS INTEGER) PRINT y * 2
  show 21
END SUB
Demo
```

`FUNCTION(params) [AS type] = expr` is an anonymous function and `SUB(params) statement` an anonymous
SUB with a one-statement body. Both start with a keyword and use the `=` of `DEF FN`; **there is no
lambda arrow**. `=>` means `>=`, as in pb35, so `x => e` is a comparison. Where `=>` can only be an
old arrow (after a lambda or FUNCTION header, after `()` or a tuple), the error names the `=` form:
`'=>' was removed from lambdas in pb36: write FUNCTION(<params>) [AS <type>] = <expression>`.

- **Types.** Parameter types, their BYVAL and the result type may be omitted when the lambda is
  assigned to a [delegate](#delegates-typed-procedure-pointers) (an assignment or `DIM` target); they
  are taken from its signature. `DIM x = SUB(...) ...` infers a full delegate type from the lambda.
  Lambda parameters are BYVAL by default. With no delegate to infer from, an omitted result type is
  LONG, so `DIM f = FUNCTION(x AS LONG) = x * 1.5` truncates.
- **Value.** A lambda lifts to an anonymous procedure; its value is a delegate. A non-capturing lambda
  may also go into a DWORD and be called with `CALL DWORD`, but to pass arguments and get a result
  assign it to a typed delegate.
- **Capture.** A lambda may use the enclosing procedure's locals and BYVAL parameters (both live in the
  frame); BYREF parameters and STATIC/SHARED variables are reached directly, not captured. Escape
  analysis picks the environment:
  - **Stack closure** (the closure does not outlive the frame): the environment is the enclosing
    frame, captured **by reference**. The closure sees later changes and its writes are visible to
    the defining scope. It may be passed to and called from other procedures while the frame is live.
  - **Heap closure** (returned as the FUNCTION result, stored in a SHARED/STATIC variable, or not
    provably local): the captured values are copied into a heap record when the closure is created,
    **by value**. Later changes are not shared, and each closure gets its own copy. The record is
    never freed (PB has no GC), so heap closures created in a long loop leak. There is no diagnostic
    that tells a heap closure from a stack closure. Assigning a delegate returned by a FUNCTION to a
    module-level variable does not compile on the x86-16 back end yet (`llvm.memcpy … cannot derive
    the segment of pointer`); inside a procedure it works.
  - A **capturing** lambda stored in a DWORD is an error: a DWORD has no room for the environment.

`BIND` and `COMPOSE` were removed; a capturing lambda says the same with no restrictions:
`BIND(Add, n)` is `FUNCTION(BYVAL x AS LONG) AS LONG = Add(n, x)` (with a runtime `n`), and
`COMPOSE(f, g)` is `FUNCTION(BYVAL x AS LONG) AS LONG = g(f(x))`. Both old forms are errors that name
the lambda.

Gate: `Lambdas`. Examples: [Inline lambda bound to a typed procedure pointer](PB36-DECOMPILATION.md#inline-lambda-bound-to-a-typed-procedure-pointer),
[Capturing lambda (stack closure)](PB36-DECOMPILATION.md#capturing-lambda-stack-closure),
[Partial application + composition (lambdas)](PB36-DECOMPILATION.md#partial-application--composition-lambdas).

### Delegates (typed procedure pointers)

```basic
TYPE Comparator AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
FUNCTION Apply&(BYVAL f AS Comparator, BYVAL x AS LONG, BYVAL y AS LONG)
  Apply& = f(x, y)
END FUNCTION
FUNCTION Triple&(BYVAL x AS LONG)
  Triple& = x * 3
END FUNCTION
DIM g AS FUNCTION(LONG) AS LONG
g = CODEPTR32(Triple&)
PRINT g(7)
DIM cmp AS Comparator
cmp = FUNCTION(a, b) = a - b
PRINT Apply&(cmp, 10, 4)
```

`DIM f AS FUNCTION(types) AS type` and `DIM g AS SUB(types)` declare an 8-byte delegate: a far code
pointer followed by a far environment pointer (null for a target without captures). A lambda or a
procedure address (`CODEPTR32(Triple&)`, or the bare name, see [first-class functions](#first-class-functions))
can be assigned, and the delegate is called directly: `PRINT f(7)`. The call pushes each argument
BYVAL, converted to the declared width, and reads the result from the FUNCTION's return registers;
that is why a delegate is the safe way to call through a pointer (an untyped `CALL DWORD p(21)` pushes
an INTEGER where the callee may read a LONG). A delegate is plain storage and can be reassigned.

`TYPE Name AS FUNCTION(...) AS T` / `TYPE Name AS SUB(...)` names a delegate type. Parameter names are
optional and only document; every argument is passed BYVAL, so `BYREF` is rejected. The name works as
a variable and as a parameter type. A procedure name is not a type: `DIM p AS Plain` for a FUNCTION
`Plain` is an error that spells the alias to write. The one procedure whose name is a type is a
generator (its enumerator TYPE).

Gates: `ProcPointers`, and `TypeAlias` for named delegate types. Examples:
[Typed procedure pointer (fat delegate)](PB36-DECOMPILATION.md#typed-procedure-pointer-fat-delegate),
[Named delegate type](PB36-DECOMPILATION.md#named-delegate-type).

### First-class functions

A bare procedure name where a delegate is expected takes its address: assigned to a delegate
variable, or added to an event (`f = Triple` is `f = CODEPTR32(Triple)`). Into a DWORD or any other
scalar a parameterless FUNCTION's name is a call, as in every PB dialect (`d = Ticks` stores its
result); write `CODEPTR32(Ticks)` for the address. A delegate variable is
called like a SUB in statement position (`x 15`, `CALL x(15)`, `x(15)`), through the typed delegate
call with its environment; a FUNCTION delegate's result is discarded. A bare name after `+=`/`-=` is
an error unless the target is an event.

Gate: `ProcPointers` / `Lambdas`. Example: [First-class functions](PB36-DECOMPILATION.md#first-class-functions-implicit-address-direct-invocation-event-call).

### Events

```basic
TYPE Handler AS SUB(BYVAL x AS LONG)
EVENT OnClick AS Handler
SUB Show(BYVAL x AS LONG)
  PRINT "show"; x
END SUB
SUB Twice(BYVAL x AS LONG)
  PRINT "twice"; x * 2
END SUB
OnClick += Show
OnClick += CODEPTR32(Twice)
OnClick(21)
OnClick -= Show
OnClick 5
```

`EVENT name AS Handler`, where `Handler` is a SUB delegate type (or inline, `EVENT name AS SUB(LONG)`),
declares a multicast event: a DWORD handler array of fixed capacity 32 plus a count. `name += handler`
appends and `name -= handler` removes (compacting the list). A handler is `CODEPTR32(sub)`, a bare
procedure name or a non-capturing lambda; the list holds plain code pointers, so a capturing lambda is
an error. Raising an event is calling it: `name(args)`, `name args` and `CALL name(args)` all call
every handler in turn through `CALL DWORD`, with arguments converted to the delegate's parameter types
and passed BYVAL. There is no `RAISE` keyword. Everything lowers to plain pb35 (an array, indexed
stores, a compacting `FOR` loop and `CALL DWORD`), so it round-trips. Events are module-level only.

Gate: `Events`. Example: [Events](PB36-DECOMPILATION.md#events-event-with-----raised-by-a-call).

## Control flow

### WITH blocks

```basic
TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
DIM p AS Point
WITH p
  .x = 3
  .y = .x * 2
END WITH
PRINT p.x; p.y
```

Inside `WITH expr … END WITH` a leading `.member` means `expr.member`; blocks nest and the innermost
wins. The parser rewrites the dots and splices the block inline. The subject is evaluated again at
every access, so use a simple subject when that matters.

Gate: `WithBlock`. Example: [WITH block](PB36-DECOMPILATION.md#with-block).

### FOR EACH

```text
FOR EACH v IN source
  ...
NEXT
```

`source` is an array (`a()` or `a`), a [slice](#array-slices) `a(lo TO hi)`, or a
[generator](#generators-yield) or [lazy sequence](#lazy-sequences-map-filter-take-reduce). An array
or slice becomes `FOR <hidden> = lo TO hi : v = a(<hidden>) : …` (one dimension; each element is
copied into `v`); a generator becomes its `MoveNext`/`Current` loop. The hidden index contains `$`,
so it cannot collide with a user name. A counted range is the classic `FOR v = lo TO hi [STEP s]`:
`FOR EACH v IN lo TO hi`, `IN [lo TO hi]` and `IN {lo TO hi}` were removed, and each is an error that
names the `FOR` to write. A loop variable literally named `each` still works (`FOR each = 1 TO 3`).

Gate: `ForEach`. Example: [FOR EACH](PB36-DECOMPILATION.md#for-each).

### Labelled ITERATE and EXIT

```basic
DIM i%, j%
FOR i% = 1 TO 3
  FOR j% = 1 TO 3
    IF j% = 2 THEN ITERATE FOR i%
    PRINT i%; j%
  NEXT
NEXT
outer: DO
  DO
    EXIT DO outer
  LOOP
LOOP
PRINT "done"
```

`ITERATE FOR i%` and `EXIT FOR i%` target the nearest enclosing counted loop whose counter is spelled
that way (case-insensitive, suffix included). A label in front of a loop names it (`outer: DO`,
`outer: WHILE`, or a label right before a FOR); `ITERATE DO outer`, `EXIT DO outer`,
`ITERATE WHILE outer` and `EXIT WHILE outer` target it, and `ITERATE LOOP label` / `EXIT LOOP label`
select a named loop of any kind. ITERATE continues at the selected loop's increment or test, EXIT
after the loop; the loops in between and the rest of the pass are skipped. An unknown,
non-enclosing or wrong-kind target is a compile-time error. Unlabelled ITERATE/EXIT are unchanged.
The decompilation uses ordinary labels and jumps.

Gate: `LabeledLoopTransfers` (plain `ITERATE` is `IterateStatement`, available since Turbo Basic).
Example: [Labelled ITERATE / EXIT](PB36-DECOMPILATION.md#labelled-iterate--exit).

### Generators (YIELD)

```basic
FUNCTION Squares(BYVAL n AS INTEGER) AS LONG
  DIM i AS INTEGER
  FOR i = 1 TO n
    YIELD i * i
  NEXT
END FUNCTION
DIM e AS Squares
e = Squares(3)
WHILE e.MoveNext : PRINT e.Current : WEND
DIM v AS LONG
FOR EACH v IN Squares(4) : PRINT v; : NEXT
```

A module-level FUNCTION whose body contains `YIELD` is a generator; there is no extra keyword. Its
`AS` type is the type of each yielded element. **Calling a generator does not run its body**: the
call returns an enumerator, a value TYPE named after the generator, holding the arguments. The body
starts at the first `.MoveNext` and stops at each `YIELD`. Drive it with `.MoveNext` (true while there
is an element), `.Current` and `.Reset`, or with `FOR EACH`. It is a one-way generator: nothing is
passed in on resume. `YIELD` anywhere else is an error: in a SUB (which has no element type), in a
TYPE member, or at module level.

Lowering: the enumerator TYPE holds `$state` (0 not started, -1 done, k after yield k), the
generator's parameters and locals (so they survive suspension) and `$Current`. `MoveNext` is a
`SELECT CASE THIS.$state` over resume labels that runs to the next `YIELD x` (store `$Current`, set
`$state`, return true) or to the end (`$state = -1`, return false); `Current` reads `$Current`;
`Reset` sets `$state = 0`. The call `G(args)` stores the arguments and sets `$state = 0`. The
decompilation spells these fields `S_state`, `S_n`, `S_Current` and the members `Squares_MoveNext`,
`Squares_get_Current`, `Squares_Reset`.

`YIELD` may appear at any depth in `FOR`, `WHILE`/`DO` loops, `IF`, `SELECT CASE` (the subject must be
free of side effects, because it is compared once per arm), a `FOR EACH` over another generator (the
inner enumerator and the loop variable persist as fields), and `TRY`/`CATCH`/`FINALLY`. `INCR`/`DECR`
of a captured variable persists too.

**YIELD inside TRY.** An ordinary `TRY` saves the previous handler on the stack, which a `YIELD` (an
`EXIT FUNCTION`) unwinds. A generator therefore snapshots the caller's handler at the top of every
`MoveNext`, arms its own dispatcher on entry to a protected body and again on each resume into it, and
restores the caller's handler before each `YIELD` inside a `TRY` and on leaving the body. Code that
runs between `MoveNext` calls is under the caller's handler. Yielding `TRY` blocks nest to any depth;
only the innermost active body is armed, and leaving it re-arms the enclosing one. A FINALLY-only
fault path keeps its pending error in an enumerator field, so cleanup can yield without losing it.
Suspension alone runs no pending `FINALLY`.

The original fiber-based design is kept as history in
[design-history/pb36-coroutine-fiber-sketch.md](design-history/pb36-coroutine-fiber-sketch.md).

Gate: `Generators`. Examples: [YIELD generator](PB36-DECOMPILATION.md#yield-generator),
[Manual generator driver](PB36-DECOMPILATION.md#manual-generator-driver).

### Lazy sequences (MAP, FILTER, TAKE, REDUCE)

```basic
FUNCTION Numbers() AS INTEGER
  DIM i AS INTEGER
  FOR i = 1 TO 10
    YIELD i
  NEXT
END FUNCTION
FUNCTION DoubleIt(BYVAL x AS INTEGER) AS INTEGER
  DoubleIt = x * 2
END FUNCTION
FUNCTION IsBig(BYVAL x AS INTEGER) AS INTEGER
  IsBig = x > 6
END FUNCTION
FUNCTION Add(BYVAL acc AS LONG, BYVAL x AS INTEGER) AS LONG
  Add = acc + x
END FUNCTION
DIM x AS INTEGER
FOR EACH x IN TAKE(FILTER(MAP(Numbers(), DoubleIt), IsBig), 3)
  PRINT x;
NEXT
PRINT REDUCE(Numbers(), Add, 0&)
```

`MAP(source, f)`, `FILTER(source, predicate)` and `TAKE(source, count)` build a lazy enumerator;
`REDUCE(source, f, seed)` is a terminal left fold. A source is a generator call, an enumerator
variable or another sequence operator.

- Callbacks are named, non-overloaded FUNCTIONs with BYVAL parameters of the element (or accumulator)
  type. MAP returns the new element; FILTER returns a truth value (nonzero keeps the element); REDUCE
  takes the accumulator, then the element, and returns the accumulator. The seed is converted to the
  accumulator type. Elements and accumulators are scalars or STRING.
- Building a sequence evaluates its arguments and count once and runs no generator body and no
  callback. MAP and FILTER keep the order; FILTER pulls until it finds a match or the source ends.
  TAKE never asks for an element past its limit; a count of zero or less gives an empty sequence.
  REDUCE consumes in order and returns the seed for an empty source. Nested operators stream without
  buffering.
- `DIM e = MAP(...)` stores the enumerator, driven with `MoveNext`/`Current`/`Reset` or `FOR EACH`.
  An enumerator source is copied by value; `Reset` resets the wrapped enumerator and restores the TAKE
  limit.
- A pipeline inside a generator's yielding `FOR EACH` keeps its state across suspensions and is not
  rebuilt on resume; its source generators and callbacks must be declared before the enclosing
  generator.
- The names are not reserved: a user FUNCTION or variable called `MAP` etc. takes precedence. Not
  supported: unseeded reductions, arbitrary callable expressions and overloaded callbacks.

Gate: `LazySequenceOperators`. Example: [Lazy sequences](PB36-DECOMPILATION.md#lazy-sequences-map--filter--take--reduce).

### TRY / CATCH / FINALLY

```basic
TRY
  PRINT 1 \ 0
CATCH 11
  PRINT "division by zero"; ERR
CATCH WHEN ERR > 50
  PRINT "big"
CATCH
  PRINT "other"
FINALLY
  PRINT "cleanup"
END TRY
```

A fault in the body goes to a `CATCH` with `ERR`, `ERL` and `ERR$` set as a classic handler sees them;
there is no `RESUME`. `FINALLY` runs on every path: after the body, after a `CATCH`, or before the
error propagates when nothing caught it. At least one `CATCH` or `FINALLY` is required.

A jump out of the body or a `CATCH` runs `FINALLY` first, and gives back the trap that was active
before: `EXIT SUB`/`FUNCTION`, `EXIT` and `ITERATE` of a loop around the `TRY`, a `GOTO` or `ON n GOTO`
to a label outside, `PROPAGATE`, and a `RETURN` when the block holds no label. Nested `TRY`s are left
from the inside out. `END`, `STOP` and a bare `EXIT FAR` abandon the program or the frame and run no
`FINALLY`.

`CATCH n`, `CATCH WHEN cond` and `CATCH n WHEN cond` filter; the clauses are tried in order, a `WHEN`
condition is evaluated only when the number matches, and a plain `CATCH` catches everything. When no
clause matches, the error propagates to the outer handler after `FINALLY`.

`TRY` lowers onto the `ON ERROR` trap with no new runtime: entry pushes the previous handler and arms
a dispatcher, the dispatcher pops it back (which is what makes `TRY` nest and restores any trap that
was active before), and every exit goes through the one copy of `FINALLY`: a jump out notes its number
in a frame slot, and is carried out behind it. Without a `CATCH` the fault edge runs `FINALLY` and
re-raises the still-set `ERR`.

Gate: `TryCatch`. Example: [TRY / CATCH / FINALLY](PB36-DECOMPILATION.md#try--catch--finally).

### DEFER

```basic
SUB Work()
  DEFER PRINT "closed"
  PRINT "working"
END SUB
Work
```

`DEFER statement` runs the statement when the enclosing block exits - normally, by a jump such as
`EXIT SUB`, or while a fault unwinds; several DEFERs run last-in-first-out. The parser wraps the rest of the block in
`TRY … FINALLY`; the re-raise carries the saved error code, so a FINALLY that handles its own errors
cannot corrupt it. Under pb35 the decompilation keeps the fault path (`ON ERROR GOTO` and a re-raise
with `ERROR ERR`) instead of flattening the cleanup into a plain statement.

Gate: `Defer`. Example: [DEFER scope guard](PB36-DECOMPILATION.md#defer-scope-guard).

### USING

```basic
TYPE Res
  id AS INTEGER
  SUB Res(BYVAL n AS INTEGER)
    THIS.id = n
  END SUB
  SUB Dispose()
    PRINT "dispose"; THIS.id
  END SUB
END TYPE
SUB Work()
  USING r = Res(7)
  PRINT "using"; r.id
END SUB
Work
```

`USING v = Type(args)` declares `v` and runs the constructor, exactly as `DIM v = Type(args)` does;
`USING v AS Type` declares it without one. Either way `v.Dispose()` is scheduled with `DEFER`, so it
runs on the fault path too. The TYPE must have a `Dispose` method. The former `USING v AS Type(args)`
is an error that names the `=` form.

Gate: `UsingStatement`. Example: [USING (scope-guaranteed Dispose)](PB36-DECOMPILATION.md#using-scope-guaranteed-dispose).

### Outcome and PROPAGATE

```basic
FUNCTION Fetch(BYVAL k AS LONG) AS Outcome OF LONG
  IF k < 0 THEN
    Fetch.ErrorCode = 5
  ELSE
    Fetch.Value = k * 2
  END IF
END FUNCTION
FUNCTION Twice(BYVAL k AS LONG) AS Outcome OF LONG
  Twice.Value = PROPAGATE(Fetch(k)) + 1
END FUNCTION
DIM o AS Outcome OF LONG
o = Twice(4) : PRINT o.Value; o.ErrorCode
o = Twice(-1) : PRINT o.ErrorCode
```

`Outcome OF T` is a value TYPE with `Value AS T` and `ErrorCode AS LONG`. A zero code, including a
zero-initialized outcome, means success. Build one by assigning its fields; there is no implicit
conversion from T or T? to an Outcome. Outcomes of the same payload type share one TYPE.

`PROPAGATE(expr)` evaluates its Outcome operand once. On success it yields the `Value`; on failure it
copies `ErrorCode` into the enclosing FUNCTION's Outcome result and returns at once (the enclosing
payload type may differ; its `Value` is unspecified on failure). That is a normal return, not a raised
error: active FINALLY/DEFER scopes unwind innermost first and the previous handler is restored. It is
a primary, so it binds before arithmetic, and in an unselected `IF()` arm it is not evaluated.
`PROPAGATE` outside an Outcome-returning FUNCTION, or on a non-Outcome, is an error.

`PROPAGATE` is a reserved word in pb36 (see the [compatibility box](#pb35-compatibility-exceptions)).
The former postfix form `Fetch()?` is an error that names it; a `?` glued to a name stays the BYTE
suffix, and `??`, `?.` and `?[` keep their meanings.

Gate: `OutcomePropagation`. Example: [Outcome and PROPAGATE](PB36-DECOMPILATION.md#outcome-and-propagate).
In the PB 3.5 decompilation a `PROPAGATE` inside a `TRY` returns with `EXIT SUB` and skips that `TRY`'s
`FINALLY` and `DEFER`s (see the [showcase](PB36-SHOWCASE.md)).

### Contracts

```basic
$ERROR CONTRACTS ON
SUB Withdraw(BYVAL amount AS LONG)
  REQUIRE amount > 0, "amount must be positive"
  PRINT "ok"; amount
END SUB
Withdraw 5
```

`REQUIRE cond [, "message"]` checks at run time and, when the condition is false, prints the message
and raises error 5. `$ERROR CONTRACTS OFF` compiles the checks out (the message disappears from the
image) and `$ERROR CONTRACTS ON`, the default, brings them back. The switch works like
`$ERROR BOUNDS`: it applies in source order, a procedure starts from the module's final setting, and
`$ERROR ALL` includes it. The optimizer level never decides it. Below pb36 `REQUIRE` is an ordinary
identifier; in pb36 a statement starting with `REQUIRE` is always a contract (see the
[compatibility box](#pb35-compatibility-exceptions)).

`ENSURE` was removed: it was checked where it stood, never on exit, so it was `REQUIRE` under another
name.

Gate: `Contracts`. Example: [$RESOURCE + contracts](PB36-DECOMPILATION.md#resource--contracts).

## Memory

### Memory-model arrays (HUGE, VIRTUAL, EMS, XMS)

```basic
DIM EMS a(1 TO 5000) AS LONG
a(5000) = 42
PRINT a(5000)
```

`DIM EMS a(...)` and `DIM XMS a(...)` are array storage classes next to `VIRTUAL`, and they use its
paged machinery: element access maps the page per access through one global frame cache, TYPE elements
and arrays beyond 64 KiB work, and `LBOUND`/`UBOUND`/`REDIM PRESERVE` include them. **`XMS` is
currently EMS**: it is routed through the same EMS-paged allocator until a real XMS runtime exists.

HUGE, VIRTUAL, EMS and XMS arrays take the same rank and inclusive per-dimension bounds as ordinary
arrays. The first subscript varies fastest: for bounds `lo[k] TO hi[k]` an element's offset is its
size times the sum of `(index[k] - lo[k]) * product(extent[0..k-1])`, computed in 32 bits before page
mapping, with subscripts evaluated once in source order. Inline TYPE array fields use the same order,
also inside paged records. Allocation and non-preserving REDIM zero the whole product of extents.

`REDIM PRESERVE` of a rank-one HUGE, VIRTUAL, EMS or XMS array with scalar or record elements keeps the
retained prefix, zero-fills new cells and releases the old storage, also across 64 KiB segment and
16 KiB page boundaries. LBOUND stays; changing the lower bound of a live array is error 9 before any
storage is replaced. Preserving VIRTUAL arrays is an extension of this compiler (genuine PBC 3.50
documents PRESERVE for dynamic and HUGE arrays only) and is accepted in pb35 too; EMS and XMS are
pb36-only. Behavioural references: the
[PowerBASIC for Windows v10 reference, Arrays](https://www.logosfoundation.org/instrum_gwr/rumo/datasheets/PowerBASIC%20Compiler%20for%20Windows%20v10.0.pdf#page=136)
and the [PowerBASIC.GER DOS FAQ](https://www.pbhq.com/pbfaq/english/pbfaq01.html); no external code is
used.

Gate: `XmsEmsArrays` (EMS/XMS). Example: [XMS / EMS arrays](PB36-DECOMPILATION.md#xms--ems-arrays).

### Stack arrays

```basic
SUB Scratch()
  DIM STACK a(1 TO 8) AS INTEGER
  a(1) = 5 : a(8) = a(1) * 2
  PRINT a(8); UBOUND(a)
END SUB
Scratch
```

`DIM STACK a(lo TO hi) AS T` inside a SUB/FUNCTION puts the array in the procedure's frame instead of
the data segment: each invocation gets its own copy (recursion-safe), it costs no DGROUP space and it
is freed on return. Bounds must be constants; module level and STATIC procedures are not allowed.
Element access and LBOUND/UBOUND work; whole-array operations (passing `a()`, ERASE) are errors. The
decompilation is a plain `DIM`.

Gate: `StackArrays`. Example: [Stack arrays](PB36-DECOMPILATION.md#stack-arrays).

### ARENA regions

```basic
SUB Work(BYVAL n AS INTEGER)
  ARENA
    DIM ARENA a(1 TO n) AS INTEGER
    a(1) = 42
    PRINT a(1)
  END ARENA
END SUB
Work 10
```

`ARENA` alone on a statement opens a region, ended only by `END ARENA`; a bare `END` inside it ends the
program, as everywhere. Each execution enters a fresh region, and its storage is released as a group on
normal exit or a fault, with no free per object. Nested regions release only their own storage.
Ordinary allocations made before or during a region are unaffected. In older dialects a lone `ARENA`
stays a SUB call; the former `WITH ARENA` is an error that names `ARENA … END ARENA`.

The allocation form is `DIM ARENA a(lo TO hi) AS T` (a scalar numeric type), directly at the start of
the region:

- Bounds are evaluated on entry and must fit signed 16-bit indices. Each rank-one array is
  zero-filled, aligned to 8 bytes and at most 32752 bytes, the same ceiling as for all arena storage
  live at once. The ordinary heap grows up and the arena grows down; a collision is error 7.
- Subscripts are always checked (error 9), even with bounds checking off, so an unchecked write cannot
  corrupt another region.
- An arena array has a unique name in its procedure, is usable only inside its region, and cannot be
  passed to a call, addressed through a pointer, REDIMed, ERASEd, sliced, used as a whole collection or
  captured. Element reads and writes and LBOUND/UBOUND work.
- Inside a region, labels, non-local jumps, EXIT/ITERATE and YIELD are rejected. A program that uses
  regions must handle errors with TRY/CATCH: `ON ERROR`, `RESUME`, `EXIT FAR` and computed far jumps are
  rejected throughout it, because they can bypass cleanup or re-enter a released region. Inline
  assembly and separately compiled units with regions are not supported.
- Each entry saves the arena boundary and restores it once on exit, including fault propagation. The
  shared string heap and the ordinary far heap are never reset. Destroying objects and releasing
  resources stays the job of `USING` / `DEFER`.

PB 3.5 source reconstruction and the C/LLVM text back ends have no equivalent cleanup for regions.
Behavioural reference: [LLVM bump allocator](https://llvm.org/doxygen/classllvm_1_1BumpPtrAllocatorImpl.html)
(lifetime and reset behaviour only, no code).

Gate: `ArenaRegions`. No decompilation example.

### Segmented PEEK and POKE

```basic
DEF SEG = &HB800
POKE &H4000:100, 65      ' writes 4000:0064
POKE 0, 66               ' still B800:0000
PRINT PEEK(&H4000:100)
DEF SEG
```

`POKE seg:offset, value` and `PEEK(seg:offset)` (also `PEEKI`/`PEEKL`) carry the segment inline. The
`:` is special only in the PEEK/POKE address. The segment applies to that one access: the `DEF SEG` in
effect before is in effect after, so a later plain PEEK/POKE still uses the last explicit `DEF SEG`.
The offset and value are evaluated first, so a plain PEEK inside them reads the program's segment.
Code generation saves the `DEF SEG` cell, stores the segment, makes the ordinary access and restores
the cell (the optimizer folds that to a constant store when it knows the previous segment). The
decompilation is `pbtmp = pbvDefSeg : DEF SEG = seg : POKE offset, value : DEF SEG = pbtmp`, with a
non-trivial offset or value computed into a temporary first.

Gate: `SegmentedPeekPoke`. Example: [Segmented PEEK / POKE](PB36-DECOMPILATION.md#segmented-peek--poke).

### $RESOURCE

```text
$RESOURCE blob, "blob.bin"
PRINT UBOUND(blob); blob(0)
```

`$RESOURCE name, "file"` bakes the file's bytes into the image as a static `name(0 TO size-1) AS BYTE`
array; the bytes are the array's initialized data, so there is no runtime cost. Module level only; a
missing or empty file is an error. The decompilation is a `DIM` plus labelled `DATA` lines read by a
`READ` loop.

Gate: `ResourceEmbed`. Example: [$RESOURCE + contracts](PB36-DECOMPILATION.md#resource--contracts).

## Compile time

### Static assertions

`$ASSERT cond [, "message"]` is evaluated by the binder. A condition that is not constant, or is false,
is a compile error carrying the message; a passing assertion produces no code and disappears from the
decompilation.

Gate: `StaticAssert`. Example: [Static assertion + compile-time reflection](PB36-DECOMPILATION.md#static-assertion--compile-time-reflection).

### Compile-time reflection

```basic
TYPE Msg
  Kind AS INTEGER
  Payload AS LONG
END TYPE
$ASSERT FIELDOFFSET(Msg, Payload) = 2
PRINT TYPEOF$(Msg); SIZEOF(Msg); FIELDCOUNT(Msg); " "; FIELDNAME$(Msg, 2); FIELDSIZE(Msg, Payload)
```

`TYPEOF$(x)` (the PB spelling of x's type; x is a TYPE name or any expression), `SIZEOF(T)` for a
TYPE or alias name (the variable form is the ordinary intrinsic), `FIELDCOUNT(T)`, `FIELDNAME$(T, i)`
(1-based), `FIELDOFFSET(T, f)` and `FIELDSIZE(T, f)` (f is a field name or a 1-based constant index)
all fold to literals at bind time, with no runtime type information, and combine with `$ASSERT`.

Gate: `CompileTimeReflection`. Example: [Static assertion + compile-time reflection](PB36-DECOMPILATION.md#static-assertion--compile-time-reflection).

### NOINLINE and FORCEINLINE

```basic
FUNCTION Keep(BYVAL x AS INTEGER) AS INTEGER NOINLINE
  Keep = x + 1
END FUNCTION
FUNCTION Hot(BYVAL x AS INTEGER) AS INTEGER FORCEINLINE
  Hot = x * 2
END FUNCTION
PRINT Keep(1); Hot(2)
```

Procedure modifiers in the slot of `STATIC`/`PUBLIC`/`CDECL`; both on one header is an error.

- `NOINLINE` keeps the procedure a real call: no inliner substitutes it, and a call to it is not
  removed as a dead pure call even when the body writes nothing. Storage and semantics are unchanged.
  It keeps optimization-battery scenarios nameable and is an escape hatch for a body that must not
  be duplicated.
- `FORCEINLINE` asks for eligible direct calls to be substituted even when the size or profile
  heuristic (including `$OPTIMIZE SIZE`) would decline. It does not turn the optimizer on and does not
  override safety rules (declarations, recursion, error handlers, opaque inline assembly); indirect
  calls and address-taken entries keep their usual meaning. Generic instances and linked IR units keep
  the hint.

The definition decides (a `DECLARE` may repeat the modifier). The decompilation drops both, since a
hint is not semantics.

Gates: `NoInline`, `ForceInline`. Example: [NOINLINE / FORCEINLINE](PB36-DECOMPILATION.md#noinline--forceinline).

A related optimizer feature needs no syntax: a FUNCTION whose result depends only on its BYVAL
arguments is evaluated at compile time when called with constant arguments (see
[Pure-function folding](PB36-DECOMPILATION.md#pure-function-folding-o25)).

### Other pb36-only directives

These control code generation rather than the language; see [PB36-OPTIMIZER.md](PB36-OPTIMIZER.md)
and [optimizations/](optimizations/README.md).

- `$OPTIMIZE SPEED|SIZE|OFF`, the 80486+ `$CPU` tiers and the `$CPU 80586 [MMX] [SSE] [AVX] [AVX512]
  [AES]` feature flags (gate `ExtendedMetaArguments`).
- `$OPTION VIDEO` (direct B800 text output) and `VIEW TEXT` (gates `OptionVideo`, `ViewText`).
- `$OPTION ASCII`: the program promises that every string byte stays 7-bit, which lets passes pick
  cheaper string code.
- `$OPTION VRAMPACK ON|OFF`: switches only the late packing of native video stores.
- `EXT` storage declarations (gate `ExtStorage`).

## Implementation notes

**Generated names.** Every name the compiler synthesizes in the user's namespace is untypeable, because
a user identifier must start with a letter. Variable and field names start with `$` (`$Prop`,
`$state`, `$Current`, `$bits0`, `$tag`), procedure names contain `.` (`Stack.Push`,
`Stack.get_Size`), generic instances contain `@` (`Box@Long`). `--emit-basic` writes them as valid
PB 3.5: `$` becomes `S_` (`S_state`), `.` and `@` become `_` (`Stack_Push`, `Box_Long`), and its own
temporaries are `pbtmp<n>`. `THIS`, `VALUE` and `FIELD` are ordinary identifiers the programmer writes.

**New expression nodes and the optimizer.** A new expression node is registered in
`AstQuery.Subexpressions`, which makes every conservative pass sound for it by default; see
[Optimizer soundness for new expression nodes](PB36-OPTIMIZER.md#optimizer-soundness-for-new-expression-nodes).
