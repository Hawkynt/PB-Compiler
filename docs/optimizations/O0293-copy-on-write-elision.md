# O0293 — Copy-on-write elision

| | |
|---|---|
| **Status** | ✅ Implemented — path-sensitive SSA string ownership sharing |
| **Stage** | IR middle end |
| **Gate** | Ordinary optimizer |
| **Source** | `Ir/Passes/StringCopyOnWriteElision.cs`, registered as `strcow` after `mem2reg2` |
| **Verified by** | `PowerBasic.Compiler.Tests/Ir/StringCopyOnWriteElisionTests.cs`, `PowerBasic.Compiler.Tests/Backend/BackendDialectDifferentialTests.cs` |
| **Related** | [O0291](O0291-handle-ownership-elision.md), [O0296](O0296-string-move-instead-of-copy.md), [O0297](O0297-substring-view.md), [O0208](O0208-inplace-literal-append.md) |

## The idea

A copy made only because two names might both be live is unnecessary while the
underlying string value remains immutable. The useful observation in the current
IR is that `mem2reg` already turns local string cells into SSA ownership
lifetimes:

```text
%a = ... owned string handle ...
%b = call ptr @rt_str_dup(ptr %a)   ; b$ = a$
...
call void @rt_str_free(ptr %b)      ; one name dies
...
call void @rt_str_free(ptr %a)      ; the other name dies
```

When every raw use of `%a` and `%b` is either another `rt_str_dup` borrow or an
`rt_str_free` release, and the control-flow proof establishes the last release on every path, `%b` can simply be
replaced by `%a`. On each path the first release drops an alias and the last release owns
the one shared handle:

```text
%a = ... owned string handle ...
...                              ; both BASIC names refer to %a
...
call void @rt_str_free(ptr %a)   ; last name dies
```

This is delayed duplication without changing the runtime representation. A
subsequent assignment or in-place-style string operation already obtains an owned
copy with `rt_str_dup` before lowering frees the old variable value. After O0293,
that existing borrow becomes the detach point: the expensive byte copy happens at
the first mutation, not at `b$ = a$`.

For example:

```basic
DIM a$, b$
a$ = "one"
b$ = a$              ' eager copy removed
b$ = b$ + "x"        ' existing owned read duplicates here instead
PRINT a$              ' still "one"
PRINT b$              ' still "onex"
```

## Requirements and safety proof

**Must:** share only immutable SSA ownership lifetimes; preserve every borrow,
the last release on every path, and the value semantics of later mutation.
Reject uncertain or inconsistent ownership without changing the IR.

**Should:** handle mutually exclusive releases, merges, and loop-carried
borrows or repeated copies when the lifetime is proven on every CFG path.

**Could:** use more precise branch predicates or edge-specific releases to
accept additional candidates.

**Won't:** introduce runtime reference counts, descriptor changes, or a new
runtime ABI. O0293 uses the path-sensitive SSA alternative.

The proof follows reachable CFG edges from entry using the four possible sets
of live owners: neither, source, copy, or both. It keeps distinct states at
joins and visits each (block, state) at most once. A source argument or null handle starts
live; a known owned-string producer establishes the source lifetime. Loads,
PHI/select results and unknown producers are not ownership evidence: a
separate alias may release their storage without appearing in the use list. The candidate duplicate requires a live source and no
live previous copy. A repeated source definition is allowed only after both
previous lifetimes have ended. Every raw use must be a one-argument
`rt_str_dup` borrow or `rt_str_free` release of the respective live owner;
unreachable uses, opaque consumers, PHI uses and address escapes decline.
Functions with error handlers or inline assembly are skipped.

A release with both owners live drops only its alias; a release with one
owner live must keep the actual free. Each static release must have the same
classification in every reachable state, including paths bypassing the
candidate. If any release is ambiguous, a dead owner is used or released,
or a new definition would overlap an earlier lifetime, decline the entire
candidate before editing. A path that never releases one owner retains the
original non-release behavior: the shared handle remains live. This includes
the ordinary straight-line `main` whose final variable values are not freed.

After proving the candidate, replace its users with the source, erase the
eager duplicate, and erase only releases classified as alias drops. Other
borrows remain independently owned and provide the existing detach before
mutation. No runtime uniqueness checks are needed for the accepted cases.

### Observable behavior (Given / When / Then)

- Given a copy followed by releases in a successor block, when the pass runs,
  then the duplicate and first release disappear; the last release survives.
- Given mutually exclusive paths with opposite release orders, when the pass
  runs, then each path retains its own last release.
- Given a join where a release can be either first or last, or a bypass path
  where it must release an unshared source, then the ambiguous candidate stays.
- Given a loop with a fresh copy released on each iteration and a surviving
  source, then the copy and per-iteration alias drop disappear, but the
  source's final release remains.
- Given a repeated copy with a still-live previous copy, a repeated release,
  an opaque/escaping raw use, or a source obtained from mutable storage or
  an unknown producer, then the candidate remains unchanged.
- Given a subsequent mutation of either BASIC name, then existing owned
  reads still detach before mutation and observable output is unchanged.

## Interaction with in-place append

The pass runs as a function pass after the second `mem2reg`, before the late string
module passes. That ordering is intentional. O0293 can first turn:

```text
%b = rt_str_dup(%a)
%tmp = rt_str_dup(%b)
%new = rt_str_concat(%tmp, ...)
rt_str_free(%b)
```

into the delayed form using `%a`. Later `StringAppendInPlace` may consume `%a`
directly only if its existing uniqueness/death proof says the source itself has
no other readers. If `a$` remains live, that pass declines and the mutation keeps
the duplicate which O0293 deliberately delayed to that point.

## Scope boundary

The static proof is conservative: it does not correlate branch predicates,
prove ownership transfer through PHI/select sources, split edges to insert conditional releases, or optimize escaped handles.
Those cases retain the ordinary eager duplication. Runtime shared ownership
is not required for this optimization and remains outside its scope.

## References and licensing

- Swift's official `isKnownUniquelyReferenced(_:)` documentation describes the
  standard copy-on-write rule: mutate storage in place only when it is uniquely
  referenced; otherwise copy before mutation.
- LLVM's official Alias Analysis documentation provides the conservative
  Must/May/NoAlias and Mod/Ref model used here as the reference for declining
  uncertain mutation/escape cases.

- Clang's official [data flow analysis introduction](https://clang.llvm.org/docs/DataFlowAnalysisIntro.html)
  describes finite-state CFG worklists and convergence. The ownership state
  and transfer rules here are specific to this IR.

No implementation code was copied or translated from those sources. The pass and
tests are an original implementation against PB-Compiler's existing ownership IR;
external material was used only as behavioural/design reference.
