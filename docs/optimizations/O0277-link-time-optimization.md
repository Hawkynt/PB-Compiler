# O0277 — Link-time optimization

| | |
|---|---|
| **Status** | ✅ Implemented — persisted IR is merged before optimization on flat targets and compatible closed DOS PBU/PBL graphs; native fallback preserves opaque inputs |
| **Stage** | Linker |
| **IR** | ✅ `Ir/IrModuleLinker.cs` — thin-links separately lowered `IrModule`s before the middle-end: BASIC declarations/definitions resolve to one symbol, module-private globals remain distinct, bodies are deep-cloned through `IrCloner`, and signature/duplicate-definition/runtime-dialect conflicts are rejected. The resulting module is an ordinary whole-program IR, so the existing IPCP, inliner, read-only/global localization and `GlobalDce` passes work across former unit boundaries. `IrModuleLinkerTests` covers cross-module constant propagation + dead-code removal, global isolation and malformed links. Flat targets already persist their IR through `IrUnitFile`. DOS uses `Ir/DosIrLink.cs`, `CodeGen/CodeGenerator.ClosedLink.cs`, `CodeGen/CodeGenerator.LinkTimeOptimization.cs`, `IrLinkTimeInlining` and `PbuFile` for closed graphs and mixed native links. `PbuPblTests`, `IrUnitFileTests` and `RoutedUnitTests` cover persistence, transitive archive selection, isolated private storage, dead code/data, private calling conventions and native/optimized output equivalence. |
| **Related** | [O0022](O0022-dead-procedure-elimination.md), [O0023](O0023-dead-global-elimination.md), [O0018](O0018-interprocedural-constant-propagation.md), [docs/LINKER.md](../LINKER.md) |

## The idea

Most of this compiler's interprocedural passes are restricted to a
**self-contained main** — they switch off the moment a `$LINK`ed unit or library
is present, because an external caller could exist. Carrying the semantic model
(not just the object code) into `.PBU`/`.PBL` files removes that restriction:
reachability, IPCP, register parameters, dead globals and inlining would work
across the whole program rather than one compilation unit.

The compiler already links the objects itself, so this is not the usual
"convince the linker to run the optimizer" problem — the pieces are in the same
process.

The IR middle-end now has the missing **thin-link primitive**: once separately
lowered modules are available in memory, `IrModuleLinker` resolves their function
symbols into one canonical graph and clones the bodies/globals into a fresh,
verified `IrModule`. No optimization is duplicated in the linker — the normal
module passes simply see a whole program and become inter-module automatically.
DOS units carry optional pre-optimization IR alongside their native image.
When all participating units can be reconstructed, `$LINK` merges their IR and
runs the ordinary module pipeline with procedure ABI ownership. The DOS emitter
then emits the single optimized graph, without appending the original native
copies. Mixed links can still inline independent leaves while retaining native
entry points.

## Applies to

```basic
' UNIT.BAS -> UNIT.PBU
FUNCTION Scale%(BYVAL v%, BYVAL k%)
  Scale% = v% * k%
END FUNCTION

' MAIN.BAS
$LINK "UNIT.PBU"
DECLARE FUNCTION Scale%(BYVAL v%, BYVAL k%)
PRINT Scale%(3, 4)           ' eligible for semantic leaf inlining
```

## What it needs

- The bound `SemanticModel` or, preferably now that the target-neutral middle-end exists,
  a serialized `IrModule`/IR summary in the unit format alongside code, fixups and exports.
  `IrModuleLinker` is the consumer once those modules have been recovered.
- A rule for what an **exported** entry point still guarantees, so a unit
  compiled for linking by a foreign tool keeps its ABI.


## DOS fat-unit contract

- **Must:** preserve native code, data, exports, imports and fixups for binary and
  foreign consumers; retain the ability to read PBU versions 1 and 2. Version 3
  appends a length-prefixed optional pre-optimization `IrUnitFile` summary
  of a complete compatible unit or supported independent leaves.
  PBL's existing member framing carries the payload without a library version change.
- **Must:** optimization off, opaque inputs and unsupported semantic imports retain
  native linking; no ABI changes or duplicate storage between native and IR bodies.
- **Must:** check symbol identity, canonical signature and runtime dialect before
  using a semantic body. Do not optimize across ambiguous or foreign providers.
- **Should:** import independent scalar integer leaf bodies with no observable
  storage, runtime calls or assembly in mixed links; retain native entry points.
- **Should:** re-emit complete compatible participating units together, allowing
  interprocedural optimization across their former boundaries.
- **Won't:** optimize through foreign machine code or change its calling convention.

### Observable scenarios

- Given a compiled unit with an IR payload, when written and read as PBU or as a
  PBL member, then its native bytes and semantic payload survive.
- Given a legacy PBU, when loaded, then it has no semantic payload and can still link.
- Given a truncated v3 payload, when read, then the unit is rejected.
- Given an eligible separately compiled leaf, when linked with optimization on,
  then its body can be substituted into its caller and output remains identical
  to a native-only link. With optimization off the native call remains.
- Given a body with unsupported storage, an incompatible signature or runtime
  dialect, when linked, then the normal native linker remains authoritative.

The design follows the fat-object concept described in the
[GCC optimization options](https://gcc.gnu.org/onlinedocs/gcc/Optimize-Options.html)
and the [LLVM LTO design](https://llvm.org/docs/LinkTimeOptimization.html).
No external code or dependency is required; the payload reuses this repository's
IR serializer and the transformation reuses its inliner.


### Closed-program DOS link

- **Must:** persist complete, verified pre-middle-end IR for units whose
  procedures and storage can be reconstructed by the DOS backend. A complete
  payload includes the synthetic unit `main` as a completeness marker; it is
  never executed. Partial leaf summaries remain useful in mixed native links.
- **Must:** select explicit units and transitive archive providers using the
  native symbol/signature contract before merging. An ambiguous, incomplete,
  unsupported or opaque participating unit prevents claiming whole-program
  ownership. An unreferenced archive member does not participate.
- **Must:** namespace every imported private storage cell by unit, and emit it
  only once on demand. The original native bytes are not appended when the
  entire graph is emitted from IR. The separately compiled PBU/PBL still
  exposes the original ABI to native consumers.
- **Must:** if the merged graph or its target routing cannot be established,
  discard the speculative graph before artifact emission and use native
  linking (including its usual diagnostics).
- **Should:** run the existing module pipeline with procedure ABI ownership
  on the closed graph; dead procedures and unused private cells disappear,
  ordinary interprocedural constant propagation and private conventions apply.
- **Won't:** assert whole-program ownership for opaque native/foreign inputs,
  unsupported unit storage, inline assembly, indirect calls or incompatible
  source/runtime contracts.

Given two separately compiled units where the first calls the second, and
each declares its own identically named private integer cell, when the
optimized main links the units (directly or through an archive), then their
calls share one optimizer graph, their cells remain distinct, unreferenced
unit definitions are absent, and the output matches the native link. With the
optimizer off, the native link remains authoritative.

The closed DOS path deliberately declines opaque assembly, escaped procedure
addresses, indirect calls and storage requiring unsupported layout semantics
(such as DATA and dynamic-array descriptors). This is an eligibility boundary,
not a requirement to recompile an otherwise linkable legacy unit. Full genuine
compiler oracle comparison across all dialects and both optimizer settings is
an independent validation gate.
