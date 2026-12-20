# PB 3.6 — open requirements and wishlist

What the pb36 language does not do yet, as requirements (MoSCoW) or wishlist items. Shipped features
are described in [PB36-LANGUAGE.md](PB36-LANGUAGE.md); their requirement texts (#596 multidimensional
memory-model arrays, #597 preserving them, #616 lazy sequences, #617 labelled loop transfers, #621 wide
literals and storage, #622 arena regions, union exhaustiveness, generic constraints, nested yielding
`TRY`, Outcome propagation) were folded into the language entries once their tests passed. Optimizer
work is tracked in [PB36-OPTIMIZER.md](PB36-OPTIMIZER.md) and [optimizations/](optimizations/README.md).
The overview is [PB36.md](PB36.md).

The family stays as it is: no inheritance, virtual dispatch or late binding. Everything below is value
semantics, compile time or low overhead.

## Keep the pb35 superset

- **Must: gate the implicit procedure address.** `d = Ticks` with `d AS DWORD` and a parameterless
  FUNCTION `Ticks` stores the address (`CODEPTR32`) even under `--dialect pb35`, where the classic
  meaning is a call. Given a pb35 program assigning a parameterless FUNCTION to a numeric variable,
  when compiled as pb35, then it calls the function.
- **Must: a user SUB named `REQUIRE`** is called, not reinterpreted as a contract, when a program
  defines one (today `REQUIRE 4` silently becomes a check under pb36).
- **Should:** keep the [compatibility box](PB36-LANGUAGE.md#pb35-compatibility-exceptions) down to
  reserved words that cannot be avoided (`PROPAGATE`, `NOTHING`) and a lone `ARENA`.

## Surprising rules still to fix

- **Should: a negative literal in `IF()` and `??`.** `IF(c, 1, -1)` and `x ?? -1` are typed DOUBLE
  because the arm `-1` is; the common type should stay integral when both arms are integral literals
  or values.
- **Should: lambda result without a delegate.** With no delegate to infer from, an omitted result type
  is LONG, so `DIM f = FUNCTION(x AS LONG) = x * 1.5` truncates. Infer the result from the body, or
  require `AS T`.
- **Should: heap closures are visible.** Whether a closure captures by reference (stack) or by value
  (heap snapshot) depends on escape analysis the programmer cannot see. Warn when a closure becomes a
  heap snapshot.
- **Could: a faithful wide-integer decompilation.** `--emit-basic` lowers INT128..UINT512 to QUAD,
  which is exact only while values fit in 64 bits; emit the word-buffer form or mark it as not
  lowerable.

## Gaps in shipped features

- **Should: true XMS.** `DIM XMS` is routed through the EMS-paged allocator. A real XMS runtime (and,
  further out, EMS/XMS-backed heaps beyond 1 MB) is open.
- **Should: x86-16 back end gaps.** `PRINT` of an `INT8` or `QWORD` value, loading a `BIT * 64` field
  as a QWORD, and assigning a FUNCTION-returned delegate to a module-level variable do not compile on
  the x86-16 back end.
- **Could: nested procedures** more than one level deep, and capture of outer arrays.
- **Could: freeing heap closure environments** (they leak today; a deterministic reference count would
  be the pb36-style answer, never a tracing GC).
- **Could: events** with a resizable handler list and per-instance (TYPE member) events; today they
  are module-level with 32 slots.
- **Could: nullable TYPE fields and array elements** (today only variables).
- **Could: collection literals** spreading a dynamic array, and the `{^3}` count-from-end form.
- **Could: indexed properties** (the parentheses after `PROPERTY GET Name` are reserved for them).
- **Could: more generic constraint kinds** beyond `NUMERIC` / `ANY`.
- **Could: Outcome** convenience constructors.
- **Could: arena regions** for more allocation forms than `DIM ARENA` scalar arrays, once their escape
  and cleanup rules are settled.
- **Could: compile-time evaluation** of pure FUNCTIONs with floats, strings, arrays and intrinsics
  (today integer functions only).
- **Won't (for now):** guards and recursive patterns in union `SELECT CASE`; unseeded `REDUCE`,
  arbitrary callable expressions or overloaded callbacks in lazy sequences; borrowed (no-copy) slice
  views; runtime generic dispatch.
