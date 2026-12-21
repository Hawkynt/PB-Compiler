# PB 3.6 — design notes for generics and generators

> **Design history, not the language.** These are the design notes written before generics and
> generator iteration were built, kept for their rationale. Everything here has shipped, sometimes
> in a different form; the authoritative description is
> [PB36-LANGUAGE.md](../PB36-LANGUAGE.md) ([generics](../PB36-LANGUAGE.md#compile-time-generics),
> [generators](../PB36-LANGUAGE.md#generators-yield), [FOR EACH](../PB36-LANGUAGE.md#for-each)).
> Differences from what shipped: instance names are `Box@Long` style (written `Box_Long` by
> `--emit-basic`), not `Stack@LONG`; `FOR EACH` is a real `ForEachStmt` lowered by the binder; the
> source writer below became `pbc --emit-basic`.

## Generics: why `OF`

The VB-style `OF` keyword was chosen for type parameters: parentheses conflict with array bounds and
angle brackets with the `<` / `>` operators.

## Generics: mechanism: a pre-bind monomorphization pass

A new pass runs **before** the binder's main scan, turning templates + use-sites
into concrete declarations the rest of the compiler already understands.

1. **Collect templates.** Parse a `TYPE`/`SUB`/`FUNCTION` carrying an `OF <params>`
   list into a *template* (its AST + the type-parameter names). Templates are NOT
   bound or lowered directly — they have no concrete layout.
2. **Discover instantiations.** Scan the whole program for instantiation sites:
   `AS <Generic> OF <args>` in DIM / parameters / fields / `NEW`, and generic
   procedure calls (explicit `OF` or inferred from argument types). Each yields a
   `(template, type-args)` key.
3. **Fixpoint.** Substituting a template can reference *other* generics
   (`Stack OF T` whose field is `List OF T` ⇒ needs `List OF LONG`). Iterate a
   work-list until no new instantiation appears. Dedupe by key so each concrete
   form is produced once.
4. **Substitute.** For each instantiation, clone the template AST with a
   `TypeName` rewriter mapping each type parameter (`TypeName(None, UserTypeName:
   "T")`) to its concrete `TypeName`, across fields, member signatures, and member
   bodies (including `DIM`s and casts inside bodies). Emit a concrete `TypeDecl` /
   procedure named by a **collision-free mangle** — e.g. `Stack@LONG`,
   `Pair@INTEGER@STRING` (the `@`/`.` separators can't occur in a user identifier,
   like the existing `Type.Member` mangling).
5. **Bind normally.** Inject the concrete declarations into the unit; the existing
   `DefineUdt` / `DefineTypeMembers` / member-call resolution handle them with zero
   changes. `DIM s AS Stack OF LONG` resolves to the concrete `Stack@LONG` UDT.

Result: after this pass the program contains only concrete types — the generic
surface has been fully "vivified", and the back end is unchanged.


## Generics: type inference for generic procedures

`Max(3, 4)` binds the arguments, unifies each parameter's declared type pattern
against the argument type (`a AS T`, `b AS T` ⇒ `T = INTEGER`), checks consistency,
then resolves the call to the `Max@INTEGER` instantiation. Explicit `Max OF LONG`
skips inference. Mirrors the existing overload-resolution tie-break that already
ranks by argument-type match.


## Generics: verification plan

pb36-only surface with **no differential oracle** (PBC 3.50 has no generics):
verify each piece by *execution* (compile + run in DOSBox vs. a hand-computed
expected) plus binder/parser unit tests, and keep the full differential harness
byte-identical (generics are inert for every existing battery — no template, no new
code). Suggested first slice: a single-parameter generic `TYPE … OF T` with one
method, instantiated at two concrete types, proving both monomorphize and run; then
generic procedures with inference; then transitive/fixpoint instantiation.


## Generics: why it fitted

The object model already lowers every member to a concrete procedure keyed by the
receiver's static type, and already mangles names with characters users can't type.
Generics add exactly one front-end stage — substitute-and-name — ahead of that, so
the "cool stuff resolved entirely at compile time" is a source-to-source expansion
with no runtime surface and no back-end change.


## Generators

### `FOR EACH` over a generator (plan)

`FOR EACH` is currently parse-time sugar to a counted `ForStmt`, which only fits
arrays/ranges. Introduce a real `ForEachStmt` AST node lowered by the **binder**
per the collection's static type:
- array / slice → today's counted loop (unchanged),
- generator/enumerator type → `e = coll : WHILE e.MoveNext : v = e.Current : <body> : WEND`.

Because the enumerator is an ordinary UDT with lifted members (the TYPE-member lifting), `FOR EACH` and
manual `.MoveNext`/`.Current` use the identical machinery.


### Decompiling woven code (plan)

A pretty-printer that re-emits BASIC source from the fully-bound, desugared, optimized AST/IR
(after member lifting, property/generator weaving, and the optimizer passes) would let us read
what the compiler actually produced "without the magic" — invaluable for debugging the lowerings
and the optimizer. Tracked as a later task.
