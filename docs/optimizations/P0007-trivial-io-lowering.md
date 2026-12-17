# P0007 — Trivial-I/O lowering

| | |
|---|---|
| **Status** | ✅ Implemented (closed, linear DOS console output; ordinary runtime write) |
| **Stage** | Whole-program IR plus target machine lowering |
| **Source** | `Ir/Passes/TrivialIoLowering.cs` — `Run`; `Ir/Passes/IrMiddleEndPipeline.cs` — `RunNativeModule`; `CodeGen/CodeGenerator.Backend.cs` |
| **Gate** | `--optimize` |
| **Verified by** | `TrivialIoLoweringTests` (IR shape, decline cases, executed dialect parity) |
| **Related** | [P0001](P0001-runtime-trimming.md), [P0005](P0005-com-output.md), [R0001](R0001-fast-text-output.md) |

## What it is

When a program's complete observable behavior is writing compile-time text and exiting,
the middle end combines those effects into one ordinary length-delimited print. The
x86-16 backend selects the existing runtime call and exit through the normal machine
pipeline; it does not bypass the runtime's device checks or cleanup.

The whole output includes PowerBASIC number formatting, fourteen-column comma zones and
CRLFs. A correct implementation must stop specializing as soon as column state, `USING`,
redirection, error handling or a dynamic operand can change the result.

## Acceptance contract

- Must: in a self-contained DOS executable, after constant numeric PRINT specialization
  and whole-program dead-code elimination, recognize an entry body consisting solely of
  literal console writes, comma zones, newlines and a normal or constant-code exit.
  Combine the output into one ordinary length-delimited `rt_print_str` IR call; keep the
  original exit. The usual Low IR, selection, scheduling, allocation and emitter still run.
- Must: calculate columns from zero using the DOS runtime's byte counts; a comma advances
  by 14 minus the current column modulo 14, and a newline appends CRLF and resets the column.
  Numeric rendering is delegated to ConstantNumericPrint, not duplicated.
- Must: decline atomically for unknown calls or operands, nonliteral data, other live
  procedures, non-linear control flow, inline assembly, error handlers, external linkage,
  direct-video output, or a payload exceeding 32750 bytes. Restrict literal bytes to
  printable ASCII so device-specific control characters keep their original write boundaries.
- Must: retain the ordinary DOS runtime write path (including inherited stdout redirection
  and graphics console handling); do not introduce a raw image or bypass runtime cleanup.
  A short or failed device write is outside the successful byte-stream equivalence contract.
- Should: preserve the unoptimized and non-DOS pipelines unchanged and avoid growing a
  single-write program. No new dependencies.
- Could: extend the proof to additional byte classes and control-flow shapes later.
- Won't: introduce a second artifact generator or implement a new numeric formatter.

### Observable scenarios

Given a standalone constant PRINT sequence, when optimized for DOS, then exactly one
literal output call remains, with byte-exact signs, spaces, comma padding and CRLF.
Given an unsupported operation or incomplete ownership, when the pass runs, then it
leaves the entire body unchanged. Given the same BASIC source in each advertised dialect,
when both optimizer modes execute, then the output bytes and exit code agree with the
expected output and with one another.

Reference: Microsoft QuickBASIC 4.5 Language Reference, PRINT
(https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/);
the implementation uses the repository's existing DOS runtime column and output contract,
not external implementation code.

## Why the former implementation was retired

`Emit/DosTrivialImage.cs` inspected optimized IR and returned hand-authored x86 bytes
directly from DOS artifact construction. Selection and allocation had already been
probed for routing, but their machine product was never emitted. That made the artifact
an alternate code generator and invalidated the invariant that every production body
passes through Low IR, instruction selection, scheduling, allocation and
`X86ProductionEmitter`.

P0007 can return only as an IR or machine transformation. COM selection remains P0005;
it changes the container, not the compiler path.

## Sample

```basic
PRINT "Hello, World!"
```

## Equivalent BASIC

Conceptually the program has been constant-folded end to end:

```basic
' one write of a known byte string, followed by the same exit
```
