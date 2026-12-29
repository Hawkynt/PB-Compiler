using System.Globalization;
using System.Text;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Emits portable C99 from the optimized IR - the second consumer of the middle end, alongside
/// <see cref="LlvmEmitter"/>, and the proof that the optimizer is not welded to one target: the
/// front end, the lowering and all eleven IR passes run unchanged, and only this file differs.
///
/// The translation is mechanical because the IR is already SSA over an explicit CFG:
/// <list type="bullet">
///   <item>every instruction with a value becomes one <c>static</c>-scoped C local, declared at
///     the top of the function and assigned exactly once - SSA is single-assignment C;</item>
///   <item>every basic block becomes a C label, every terminator a <c>goto</c> (or
///     <c>switch</c> / <c>return</c>);</item>
///   <item>a phi becomes an assignment to the phi's own local in each predecessor, staged through
///     a temporary so that a block whose phis feed each other (a swap) still copies in parallel;</item>
///   <item>the <c>rt_*</c> runtime ABI stays a set of extern declarations, satisfied by
///     <c>runtime/pbc_rt.c</c> - the same contract the LLVM path relies on.</item>
/// </list>
///
/// Integer arithmetic is emitted through the unsigned type of the same width and cast back, so
/// the wrap-around PB guarantees is defined behaviour in C rather than signed overflow (which is
/// undefined and would licence a C compiler to do anything). Division keeps C's truncate-toward-
/// zero semantics, which is exactly PB's <c>\</c> and <c>MOD</c>.
/// </summary>
public sealed class CEmitter {

  private readonly Dictionary<IrValue, string> _names = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<IrBasicBlock, string> _labels = new(ReferenceEqualityComparer.Instance);
  private int _slot;
  private int _temp;

  /// <summary>The block emitted immediately after the current one - a terminator that jumps here falls through instead.</summary>
  private IrBasicBlock? _nextBlock;

  /// <summary>
  /// Comparisons whose only use is the branch immediately after them: rendered inline as the
  /// <c>if (...)</c> condition rather than a named <c>i1</c> temp, so a conditional reads
  /// <c>if (v0 &lt;= 10)</c>, not <c>v2 = (v0 &lt;= 10); if (v2)</c>. Requires adjacency, so the
  /// operands cannot be reassigned between the compare and the test.
  /// </summary>
  private readonly HashSet<IrCmp> _inlinedCmps = new(ReferenceEqualityComparer.Instance);

  /// <summary>The C name of PB's top-level code; <c>main</c> itself lives in the runtime shim.</summary>
  public const string MainName = "pb_main";

  /// <summary>
  /// Runtime entries the DOS runtime provides and <c>runtime/pbc_rt.c</c> does not yet.
  ///
  /// <para>
  /// Emitting a call to one would produce a translation unit that does not link, and a link error
  /// reads as "the emitted C is wrong" rather than as "this target has no answer for that yet" -
  /// which is the distinction the C back-end fixture is built around, and the same one the MBF type
  /// declines on. So the emitter says so instead.
  /// </para>
  /// <para>
  /// Two are PRINT USING's: the numeric field formatter and LPRINT's printer routing. A C
  /// implementation of either is a real piece of work rather than a shim - the formatter is a whole
  /// fixed-point renderer with grouping and field overflow, and "the printer" has no meaning on a
  /// hosted platform - so they are named here rather than approximated.
  /// </para>
  /// <para>
  /// The rest are CALL INTERRUPT's register file. Those are not missing work at all: a DOS software
  /// interrupt is a request to code that only exists inside a DOS, so there is nothing for a hosted
  /// C target to call and no shim that would be anything but a lie about what the program did. A
  /// program using them is outside this target rather than ahead of it.
  /// </para>
  /// </summary>
  private static readonly HashSet<string> _notInTheCRuntime = new(StringComparer.Ordinal) {
    "rt_using_field", "rt_fusing_field", "rt_lprint_on", "rt_lprint_off",
    // print capture (USING$): the DOS runtime's rt_capmode/rt_capbuf pair, which the portable
    // runtime has no counterpart for - and cannot have as a stub, since the whole point is that
    // rt_print_* stop writing to stdout while it is on
    "rt_capture_begin", "rt_capture_end",
    "rt_reg_set", "rt_reg_get", "rt_interrupt", "rt_interrupt_flags",
  };

  /// <summary>
  /// Renders <paramref name="module"/> as a self-contained C99 translation unit, or returns null and
  /// reports WHICH construct this back end has no rendering for.
  ///
  /// <para>
  /// This is the entry a compilation driver uses, and the reason is that nothing catches a throw
  /// behind it: the x86-16 path can decline a function and let the direct emitter take it, but a C
  /// translation unit has no second producer. A refusal that names the construct is the whole value
  /// this back end can offer for a program it cannot render - the same shape
  /// <see cref="IrLowering.TryLowerModule(Semantics.SemanticModel, out string?)"/> already has for
  /// the stage before it.
  /// </para>
  /// </summary>
  public static string? TryEmit(IrModule module, out string? declinedBecause) {
    declinedBecause = null;
    try {
      return Emit(module);
    } catch (EmitDeclinedException e) {
      declinedBecause = e.Message;
      return null;
    }
  }

  /// <summary>
  /// Renders <paramref name="module"/> as a self-contained C99 translation unit, raising
  /// <see cref="EmitDeclinedException"/> for a construct outside what this back end renders. Callers
  /// that cannot state in advance that a module is renderable want <see cref="TryEmit"/> instead.
  /// </summary>
  public static string Emit(IrModule module) {
    var sb = new StringBuilder();
    sb.Append("/* Generated from ").Append(module.Name).Append(" by pbc --emit-c. */\n");
    sb.Append("#include <stdint.h>\n#include <string.h>\n#include <math.h>\n#include \"pbc_rt.h\"\n\n");

    foreach (var g in module.Globals)
      if (g.Bytes is { } bytes)
        sb.Append("static const unsigned char ").Append(Sanitize(g.Name)).Append('[').Append(bytes.Length)
          .Append("] = {").Append(string.Join(",", bytes)).Append("};\n");
      else if (g.IntegerValues is { } integers)
        EmitIntegerGlobal(sb, g, integers);
      else if (g.FloatingValues is { } floats)
        EmitFloatingGlobal(sb, g, floats);
      else if (g.ExtendedValues is not null)
        throw new EmitDeclinedException($"C emission: exact binary80 array '{g.Name}' has no portable C99 storage contract");
      else
        sb.Append("static ").Append(Ty(g.ValueType)).Append(' ').Append(Sanitize(g.Name))
          .Append(g.Count > 1 ? $"[{g.Count}] = {{0}}" : " = 0").Append(";\n");
    if (module.Globals.Count > 0)
      sb.Append('\n');

    foreach (var f in module.Functions)
      if (!IsCLibrary(f))
        sb.Append(Signature(f)).Append(";\n");
    sb.Append('\n');

    foreach (var f in module.Functions)
      if (!f.IsDeclaration)
        sb.Append(new CEmitter().EmitFunction(f)).Append('\n');
    return sb.ToString();
  }

  #region declarations

  private static string Signature(IrFunction f) {
    var sb = new StringBuilder();
    sb.Append(f.IsDeclaration ? "extern " : "").Append(SignatureTy(f.ReturnType)).Append(' ').Append(FuncName(f)).Append('(');
    if (f.Parameters.Count == 0)
      sb.Append(f.IsVarArgs ? "" : "void");
    else
      for (var i = 0; i < f.Parameters.Count; ++i)
        sb.Append(i > 0 ? ", " : "").Append(SignatureTy(f.Parameters[i].Type)).Append(" p").Append(i);
    if (f.IsVarArgs)
      sb.Append(f.Parameters.Count > 0 ? ", ..." : "...");
    return sb.Append(')').ToString();
  }

  /// <summary>
  /// The C spelling used in a SIGNATURE, where the IR type's signedness has to survive.
  ///
  /// <para>
  /// Everywhere else this back end declares an integer in its signed form and casts to
  /// <see cref="UTy"/> at each operation that needs an unsigned reading, which is a free choice
  /// because the bits are the same. A prototype is not free: <c>runtime/pbc_rt.h</c> declares
  /// <c>rt_print_u8(uint8_t)</c>, and a re-declaration as <c>int8_t</c> is a conflicting type that
  /// the C compiler REJECTS - so every program printing a BYTE, WORD or DWORD emitted a translation
  /// unit that would not build. It hid because no battery program with a golden output has an
  /// unsigned value in it, which is the same blind spot that hid the rounding above.
  /// </para>
  /// </summary>
  private static string SignatureTy(IrType t) => t.IsUnsigned ? UTy(t) : Ty(t);

  /// <summary>PB's <c>main</c> is the program body, not C's entry point - the shim calls it.</summary>
  private static string FuncName(IrFunction f) =>
    f.Name == "main" ? MainName : CLibraryName(f.Name) ?? Sanitize(f.Name);

  /// <summary>
  /// The C standard-library spelling of an LLVM intrinsic, or null when it is not one. The IR
  /// lowers PB's math to <c>llvm.sqrt.f64</c> and friends because that is what an LLVM back end
  /// optimizes natively; C has the same functions under their &lt;math.h&gt; names, with the
  /// <c>f</c>/<c>l</c> suffix carrying the width. <c>llvm.memcpy</c> and <c>llvm.memset</c> map to
  /// <c>memcpy</c> and <c>memset</c>, whose trailing is-volatile argument the call site drops.
  /// </summary>
  private static string? CLibraryName(string name) {
    if (!name.StartsWith("llvm.", StringComparison.Ordinal))
      return null;
    if (name.StartsWith("llvm.memcpy", StringComparison.Ordinal))
      return "memcpy";
    if (name.StartsWith("llvm.memset", StringComparison.Ordinal))
      return "memset";
    var parts = name.Split('.');
    if (parts.Length < 3)
      return null;
    var suffix = parts[^1] switch { "f32" => "f", "f80" => "l", _ => "" };
    return parts[1] + suffix;
  }

  /// <summary>True for a function the C library already provides, so no prototype is emitted for it.</summary>
  private static bool IsCLibrary(IrFunction f) => CLibraryName(f.Name) is not null;

  /// <summary>
  /// Maps an IR type to its C spelling; a pointer is opaque, as in the IR. Integers declare in their
  /// signed C form and each operation casts to <see cref="UTy"/> where it needs wrap-around or an
  /// unsigned reading, so an unsigned IR type needs no separate declaration spelling. Microsoft
  /// Binary Format is a DOS storage encoding with no C equivalent - it must be converted to IEEE
  /// before emission (<see cref="IrCastOp.MbfToFP"/>).
  /// </summary>
  private static string Ty(IrType t) => t.Kind switch {
    IrTypeKind.Void => "void",
    IrTypeKind.Ptr => "void *",
    IrTypeKind.Vector => throw new EmitDeclinedException($"C emission: no lowering for vector type {t}"),
    IrTypeKind.Int when t.Bits > 64 => throw new EmitDeclinedException($"C emission: no lowering for integer type {t}"),
    IrTypeKind.Float when t.IsMbf => throw new EmitDeclinedException(
      $"C emission: a value in Microsoft Binary Format ({t}), which has no C type "
      + "- it has to be converted to IEEE with MbfToFP before emission"),
    IrTypeKind.Float => t.Bits switch { 32 => "float", 64 => "double", _ => "long double" },
    _ => t.Bits switch { 1 => "int8_t", 8 => "int8_t", 16 => "int16_t", 32 => "int32_t", _ => "int64_t" },
  };

  /// <summary>The unsigned C type of the same width - arithmetic runs here so wrap-around is defined.</summary>
  private static string UTy(IrType t) => t.Bits switch { 1 or 8 => "uint8_t", 16 => "uint16_t", 32 => "uint32_t", _ => "uint64_t" };

  private static void EmitFloatingGlobal(StringBuilder sb, IrGlobalVariable global, double[] values) {
    if (!global.ValueType.IsIeeeFloat || global.ValueType.Bits is not (32 or 64) || values.Length != global.Count
        || values.Any(value => !double.IsFinite(value)))
      throw new EmitDeclinedException($"C emission: invalid typed floating initializer for '{global.Name}'");
    sb.Append("static const ").Append(Ty(global.ValueType)).Append(' ').Append(Sanitize(global.Name))
      .Append('[').Append(values.Length).Append("] = {");
    for (var i = 0; i < values.Length; ++i) {
      if (i > 0)
        sb.Append(',');
      sb.Append(FloatLiteral(new IrConstantFloat(global.ValueType, values[i])));
    }
    sb.Append("};\n");
  }

  private static void EmitIntegerGlobal(StringBuilder sb, IrGlobalVariable global, long[] values) {
    if (!global.HasValidIntegerInitializer)
      throw new EmitDeclinedException($"C emission: invalid typed initializer for '{global.Name}'");
    sb.Append("static const ").Append(Ty(global.ValueType)).Append(' ').Append(Sanitize(global.Name))
      .Append('[').Append(values.Length).Append("] = {");
    for (var i = 0; i < values.Length; ++i) {
      if (i > 0)
        sb.Append(',');
      var value = IrConstFold.Wrap(values[i], global.ValueType);
      sb.Append(value == long.MinValue ? "(-9223372036854775807LL - 1)" : value.ToString(CultureInfo.InvariantCulture));
      if (global.ValueType.Bits == 64 && value != long.MinValue)
        sb.Append("LL");
    }
    sb.Append("};\n");
  }

  private static string Sanitize(string name) {
    // Not a decline: every IrFunction and IrGlobalVariable is constructed with a name (the procedure's
    // own, the literal "main", or a synthesized g./static./.str one), so an empty one is a broken
    // promise of the LOWERING rather than a program this back end cannot render - and it has to say
    // which, or it reads as an IndexOutOfRangeException from inside a string builder.
    if (name.Length == 0)
      throw new Backend.BackendInvariantException("C back end", "CEmitter.Sanitize",
        "every IR function and global is constructed with a non-empty name");
    var sb = new StringBuilder(name.Length);
    foreach (var c in name)
      sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
    return char.IsAsciiDigit(sb[0]) ? "_" + sb : sb.ToString();
  }

  #endregion

  #region function body

  private string EmitFunction(IrFunction f) {
    for (var i = 0; i < f.Parameters.Count; ++i)
      this._names[f.Parameters[i]] = "p" + i;
    // block labels are numbered, not named: IR block names are optional and repeat freely, and a
    // C label must be unique inside its function
    for (var i = 0; i < f.Blocks.Count; ++i)
      this._labels[f.Blocks[i]] = f.Blocks[i].Name is { Length: > 0 } n ? $"L{i}_{Sanitize(n)}" : $"L{i}";

    // a block needs its C label only if some terminator actually emits a `goto` to it - an edge
    // that becomes fall-through emits nothing, so its target is not a label site. Mirror the exact
    // fall-through rule the terminator emission uses (a jump to the next block falls through), so
    // no dead label survives; the result reads the way hand-written code does.
    var targets = new HashSet<IrBasicBlock>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < f.Blocks.Count; ++i) {
      var next = i + 1 < f.Blocks.Count ? f.Blocks[i + 1] : null;
      void Goto(IrBasicBlock t) { if (!ReferenceEquals(t, next)) targets.Add(t); }
      switch (f.Blocks[i].Terminator) {
        case IrBr br: Goto(br.Target); break;
        case IrCondBr cb when ReferenceEquals(cb.IfFalse, next): Goto(cb.IfTrue); break;
        case IrCondBr cb when ReferenceEquals(cb.IfTrue, next): Goto(cb.IfFalse); break;
        case IrCondBr cb: targets.Add(cb.IfTrue); targets.Add(cb.IfFalse); break;
        case IrSwitch sw:
          targets.Add(sw.DefaultTarget);
          foreach (var (_, t) in sw.Cases) targets.Add(t);
          break;
      }
    }

    // a compare used only by the branch right after it folds into the branch's condition
    this._inlinedCmps.Clear();
    foreach (var block in f.Blocks) {
      var ins = block.Instructions;
      if (ins.Count >= 2 && ins[^1] is IrCondBr cb && cb.Condition is IrCmp c
          && ReferenceEquals(ins[^2], c) && c.Users.Count == 1)
        this._inlinedCmps.Add(c);
    }

    var body = new StringBuilder();
    for (var i = 0; i < f.Blocks.Count; ++i) {
      var block = f.Blocks[i];
      this._nextBlock = i + 1 < f.Blocks.Count ? f.Blocks[i + 1] : null;
      if (targets.Contains(block))
        body.Append(this.Label(block)).Append(":;\n");
      foreach (var inst in block.Instructions)
        if (inst is not IrPhi && !(inst is IrCmp ic && this._inlinedCmps.Contains(ic)))
          this.EmitInstruction(body, inst, block);   // an inlined compare emits no statement of its own
    }
    this._nextBlock = null;

    // declarations first: C99 allows mixed declarations, but one block up front keeps the output
    // readable and works with the strictest -std=c89 -pedantic consumers too
    var decls = new StringBuilder();
    foreach (var block in f.Blocks)
      foreach (var inst in block.Instructions) {
        if (inst is IrAlloca a)   // the frame storage an alloca hands out the address of
          decls.Append("  ").Append(Ty(a.Allocated)).Append(" alloca_").Append(this.Name(a))
            .Append('[').Append(Math.Max(a.Count, 1))
            .Append(StartsEmpty(a) ? "] = {0};\n" : "];\n");
        if (inst.Type.Kind != IrTypeKind.Void && !(inst is IrCmp ic && this._inlinedCmps.Contains(ic)))
          decls.Append("  ").Append(Ty(inst.Type)).Append(' ').Append(this.Name(inst)).Append(inst is IrPhi ? " = 0" : "").Append(";\n");
      }
    for (var i = 0; i < this._temp; ++i)
      decls.Append("  int64_t t").Append(i).Append(";\n");

    return Signature(f) + " {\n" + decls + body + "}\n";
  }

  /// <summary>
  /// The C label of <paramref name="b"/>. Every block of the function being emitted was numbered at
  /// the top of <see cref="EmitFunction"/>, and a terminator naming a block of ANOTHER function is IR
  /// the verifier rejects - so a miss is a broken invariant rather than an unsupported construct, and
  /// is spelled as one instead of arriving as a KeyNotFoundException.
  /// </summary>
  private string Label(IrBasicBlock b) =>
    this._labels.TryGetValue(b, out var label) ? label
      : throw new Backend.BackendInvariantException("C back end", "CEmitter.Label",
          $"every branch target belongs to the function being emitted (block '{b.Name}' does not)");

  /// <summary>A variable the program declared starts at zero on each entry, as in PowerBASIC's frame; a string as the empty handle (#974, #1033).</summary>
  internal static bool StartsEmpty(IrAlloca alloca) => alloca.IsSourceVariable;

  private void EmitInstruction(StringBuilder sb, IrInstruction inst, IrBasicBlock block) {
    var lhs = inst.Type.Kind == IrTypeKind.Void ? "" : this.Name(inst) + " = ";
    switch (inst) {
      case IrFNeg neg:
        sb.Append("  ").Append(lhs).Append("-(").Append(this.Ref(neg.Value)).Append(");\n");
        break;
      case IrBinary b:
        sb.Append("  ").Append(lhs).Append(this.Binary(b)).Append(";\n");
        break;

      case IrCmp c:
        sb.Append("  ").Append(lhs).Append(this.Compare(c)).Append(";\n");
        break;

      case IrCast { Op: IrCastOp.BitCast } c:
        this.EmitBitCast(sb, c);
        break;

      case IrCast c:
        sb.Append("  ").Append(lhs).Append(this.Cast(c)).Append(";\n");
        break;

      case IrAlloca a:
        // the frame storage is declared with the other locals; the value is its address
        sb.Append("  ").Append(lhs).Append("(void *)alloca_").Append(this.Name(a)).Append(";\n");
        break;

      case IrLoad l:
        sb.Append("  ").Append(lhs).Append("(*(").Append(Ty(l.Type)).Append(" *)").Append(this.Ref(l.Pointer)).Append(");\n");
        break;

      case IrStore s:
        sb.Append("  *(").Append(Ty(s.Value.Type)).Append(" *)").Append(this.Ref(s.Pointer))
          .Append(" = ").Append(this.Ref(s.Value)).Append(";\n");
        break;

      case IrGep g: {
        var scale = g.ElementType is { } e ? $" * (int64_t)sizeof({Ty(e)})" : "";
        sb.Append("  ").Append(lhs).Append("(void *)((unsigned char *)").Append(this.Ref(g.BasePtr))
          .Append(" + (int64_t)").Append(this.Ref(g.ByteOffset)).Append(scale).Append(");\n");
        break;
      }

      case IrSelect s:
        sb.Append("  ").Append(lhs).Append(this.Ref(s.Condition)).Append(" ? ").Append(this.Ref(s.IfTrue))
          .Append(" : ").Append(this.Ref(s.IfFalse)).Append(";\n");
        break;

      case IrCall c: {
        var callee = c.Callee is IrFunction target ? FuncName(target) : "(*(void (*)())" + this.Ref(c.Callee) + ")";
        if (_notInTheCRuntime.Contains(callee))
          throw new EmitDeclinedException(
            $"C emission: a call to {callee}, which runtime/pbc_rt.c has no entry for");
        var args = c.Args.Select(this.Ref).ToList();
        if (callee is "memcpy" or "memset" && args.Count == 4)
          args.RemoveAt(3);                          // LLVM's trailing is-volatile flag
        sb.Append("  ").Append(lhs).Append(callee).Append('(').Append(string.Join(", ", args)).Append(");\n");
        break;
      }

      case IrRet r:
        this.EmitPhiCopies(sb, block, null);
        sb.Append("  return").Append(r.Value is { } v ? " " + this.Ref(v) : "").Append(";\n");
        break;

      case IrBr b:
        this.EmitPhiCopies(sb, block, b.Target);
        if (!ReferenceEquals(b.Target, this._nextBlock))   // a jump to the very next block is fall-through
          sb.Append("  goto ").Append(this.Label(b.Target)).Append(";\n");
        break;

      case IrCondBr b when ReferenceEquals(b.IfFalse, this._nextBlock):
        // the false arm falls through: `if (c) { ...; goto true; }` then the false path continues
        sb.Append("  if (").Append(this.Cond(b.Condition)).Append(") {\n");
        this.EmitPhiCopies(sb, block, b.IfTrue, "  ");
        sb.Append("    goto ").Append(this.Label(b.IfTrue)).Append(";\n  }\n");
        this.EmitPhiCopies(sb, block, b.IfFalse);
        break;

      case IrCondBr b when ReferenceEquals(b.IfTrue, this._nextBlock):
        // the true arm falls through: test the negation and jump only on the false arm
        sb.Append("  if (!(").Append(this.Cond(b.Condition)).Append(")) {\n");
        this.EmitPhiCopies(sb, block, b.IfFalse, "  ");
        sb.Append("    goto ").Append(this.Label(b.IfFalse)).Append(";\n  }\n");
        this.EmitPhiCopies(sb, block, b.IfTrue);
        break;

      case IrCondBr b:
        sb.Append("  if (").Append(this.Cond(b.Condition)).Append(") {\n");
        this.EmitPhiCopies(sb, block, b.IfTrue, "  ");
        sb.Append("    goto ").Append(this.Label(b.IfTrue)).Append(";\n  } else {\n");
        this.EmitPhiCopies(sb, block, b.IfFalse, "  ");
        sb.Append("    goto ").Append(this.Label(b.IfFalse)).Append(";\n  }\n");
        break;

      case IrSwitch s:
        sb.Append("  switch (").Append(this.Ref(s.Condition)).Append(") {\n");
        foreach (var (value, target) in s.Cases) {
          sb.Append("  case ").Append(value.ToString(CultureInfo.InvariantCulture)).Append(":\n");
          this.EmitPhiCopies(sb, block, target, "  ");
          sb.Append("    goto ").Append(this.Label(target)).Append(";\n");
        }
        sb.Append("  default:\n");
        this.EmitPhiCopies(sb, block, s.DefaultTarget, "  ");
        sb.Append("    goto ").Append(this.Label(s.DefaultTarget)).Append(";\n  }\n");
        break;

      case IrUnreachable:
        sb.Append("  rt_unreachable();\n");
        break;

      default:
        throw EmitDeclinedException.For("C emission", inst);
    }
  }

  /// <summary>
  /// Emits a bit-preserving scalar reinterpretation. A C cast between float and integer performs a
  /// numeric conversion, so it cannot implement IR BitCast. C99 compound literals give the source
  /// expression addressable storage and memcpy transfers its object representation without violating
  /// strict aliasing; the destination has the same width by the IR bitcast contract.
  /// </summary>
  private void EmitBitCast(StringBuilder sb, IrCast cast) {
    var from = cast.Value.Type;
    var to = cast.Type;
    if (from.Kind is not (IrTypeKind.Int or IrTypeKind.Float)
        || to.Kind is not (IrTypeKind.Int or IrTypeKind.Float)
        || from.Bits != to.Bits)
      throw new EmitDeclinedException($"C emission: invalid raw bitcast from {from} to {to}");

    var destination = this.Name(cast);
    sb.Append("  memcpy(&").Append(destination).Append(", &(").Append(Ty(from)).Append("){ ")
      .Append(this.Ref(cast.Value)).Append(" }, sizeof(").Append(destination).Append("));\n");
  }

  /// <summary>
  /// Writes the phi assignments for the edge <paramref name="from"/> -&gt; <paramref name="to"/>.
  /// All incoming values are read into temporaries first and only then written to the phi locals,
  /// so mutually referencing phis (the classic loop-carried swap) still behave like the parallel
  /// copy an SSA phi node is.
  /// </summary>
  private void EmitPhiCopies(StringBuilder sb, IrBasicBlock from, IrBasicBlock? to, string indent = "") {
    if (to is null)
      return;
    var phis = to.Instructions.OfType<IrPhi>().Where(p => p.IncomingFrom(from) is not null).ToList();
    if (phis.Count == 0)
      return;
    // A phi's copy is a parallel assignment. When the copies do not form a cycle - the ordinary
    // loop-carried value, whose incoming operand is a freshly computed value, not another phi in
    // this same set - they sequentialize into plain direct copies: `counter = counter_next;`. Only
    // a genuine swap (phi A <- phi B and phi B <- phi A) needs the staged temps, and only that case
    // pays for them. Direct copies are what a person writes and what the C compiler wants to see.
    var copies = phis.Select(p => (Phi: p, Src: p.IncomingFrom(from)!)).ToList();
    var order = new List<(IrPhi Phi, IrValue Src)>();
    var pending = copies.ToList();
    while (pending.Count > 0) {
      // a copy may be emitted (its destination overwritten) only once nothing still pending reads it
      var ready = pending.Where(c => !pending.Any(o => !ReferenceEquals(o.Phi, c.Phi) && ReferenceEquals(o.Src, c.Phi))).ToList();
      if (ready.Count == 0) {
        this.EmitStagedPhiCopies(sb, copies, indent);   // a cycle - fall back to the temp-staged parallel copy
        return;
      }
      foreach (var c in ready) {
        order.Add(c);
        pending.Remove(c);
      }
    }
    foreach (var (phi, src) in order) {
      var value = this.Ref(src);
      var cast = phi.Type.Equals(src.Type) ? value : "(" + Ty(phi.Type) + ")" + value;
      sb.Append(indent).Append("  ").Append(this.Name(phi)).Append(" = ").Append(cast).Append(";\n");
    }
  }

  /// <summary>The safe parallel copy for a phi cycle (a loop-carried swap): read every incoming value into a temp, then write the phi locals - so mutually-referencing phis still copy simultaneously. The temps are pre-declared (int64 holds any integer width the cycle carries).</summary>
  private void EmitStagedPhiCopies(StringBuilder sb, List<(IrPhi Phi, IrValue Src)> copies, string indent) {
    var staged = new List<(string Temp, IrPhi Phi)>();
    foreach (var (phi, src) in copies) {
      var temp = "t" + this._temp++;
      staged.Add((temp, phi));
      sb.Append(indent).Append("  ").Append(temp).Append(" = (int64_t)").Append(this.Ref(src)).Append(";\n");
    }
    foreach (var (temp, phi) in staged)
      sb.Append(indent).Append("  ").Append(this.Name(phi)).Append(" = (").Append(Ty(phi.Type)).Append(')').Append(temp).Append(";\n");
  }

  #endregion

  #region operations

  private string Binary(IrBinary b) {
    var (l, r) = (this.Ref(b.Lhs), this.Ref(b.Rhs));
    if (b.IsFloatOp) {
      var op = b.Op switch { IrBinaryOp.FAdd => "+", IrBinaryOp.FSub => "-", IrBinaryOp.FMul => "*", _ => "/" };
      return $"{l} {op} {r}";
    }
    var t = b.Type;
    // wrap-around arithmetic goes through the unsigned type: signed overflow is undefined in C,
    // and PB defines it (the value wraps), so the unsigned round-trip is the only faithful form
    string Wrap(string op) => $"({Ty(t)})(({UTy(t)}){l} {op} ({UTy(t)}){r})";
    return b.Op switch {
      IrBinaryOp.Add => Wrap("+"),
      IrBinaryOp.Sub => Wrap("-"),
      IrBinaryOp.Mul => Wrap("*"),
      IrBinaryOp.And => Wrap("&"),
      IrBinaryOp.Or => Wrap("|"),
      IrBinaryOp.Xor => Wrap("^"),
      IrBinaryOp.Shl => Wrap("<<"),
      IrBinaryOp.SDiv => $"({Ty(t)})({l} / {r})",              // C truncates toward zero = PB's \
      IrBinaryOp.SRem => $"({Ty(t)})({l} % {r})",              // remainder takes the dividend's sign = PB's MOD
      IrBinaryOp.UDiv => $"({Ty(t)})(({UTy(t)}){l} / ({UTy(t)}){r})",
      IrBinaryOp.URem => $"({Ty(t)})(({UTy(t)}){l} % ({UTy(t)}){r})",
      IrBinaryOp.LShr => $"({Ty(t)})(({UTy(t)}){l} >> {r})",
      _ => $"({Ty(t)})({l} >> {r})",                            // AShr: arithmetic on a signed type
    };
  }

  /// <summary>A branch condition: the inlined compare expression where one was folded in, else the value's name.</summary>
  private string Cond(IrValue condition) =>
    condition is IrCmp c && this._inlinedCmps.Contains(c) ? this.Compare(c) : this.Ref(condition);

  private string Compare(IrCmp c) {
    var (l, r) = (this.Ref(c.Lhs), this.Ref(c.Rhs));
    var t = c.Lhs.Type;
    string Unsigned(string op) => $"(({UTy(t)}){l} {op} ({UTy(t)}){r})";
    return c.Pred switch {
      IrCmpPred.Eq or IrCmpPred.Foeq => $"({l} == {r})",
      IrCmpPred.Ne or IrCmpPred.Fone => $"({l} != {r})",
      IrCmpPred.Slt or IrCmpPred.Folt => $"({l} < {r})",
      IrCmpPred.Sle or IrCmpPred.Fole => $"({l} <= {r})",
      IrCmpPred.Sgt or IrCmpPred.Fogt => $"({l} > {r})",
      IrCmpPred.Sge or IrCmpPred.Foge => $"({l} >= {r})",
      IrCmpPred.Ult => Unsigned("<"),
      IrCmpPred.Ule => Unsigned("<="),
      IrCmpPred.Ugt => Unsigned(">"),
      _ => Unsigned(">="),
    };
  }

  private string Cast(IrCast c) {
    var v = this.Ref(c.Value);
    var from = c.Value.Type;
    return c.Op switch {
      // a comparison is 0 or 1 in C, and one bit sign-extended is all of them: PowerBASIC's -1
      IrCastOp.SExt when from.Equals(IrType.I1) => $"({Ty(c.Type)})-{v}",
      // truncation and sign extension are plain casts once the source is read at its own width
      IrCastOp.Trunc or IrCastOp.SExt => $"({Ty(c.Type)}){v}",
      IrCastOp.ZExt => $"({Ty(c.Type)})({UTy(from)}){v}",
      IrCastOp.SIToFP or IrCastOp.FPTrunc or IrCastOp.FPExt or IrCastOp.FPToSI => $"({Ty(c.Type)}){v}",
      // a C cast truncates, so the rounding conversion has to say so: llrint rounds to nearest with
      // ties to even under the default rounding mode, which is the one BASIC assignment uses
      IrCastOp.FPToSIRound => $"({Ty(c.Type)})llrint({v})",
      // ...and the unsigned target rounds too: PB's b?? = 3.5 is 4, the same as its i% = 3.5. The
      // plain cast below is the TRUNCATING conversion and answers 3, which is what this arm emitted
      // while the two conversions shared one opcode.
      IrCastOp.FPToUIRound => $"({Ty(c.Type)})({UTy(c.Type)})llrint({v})",
      IrCastOp.UIToFP => $"({Ty(c.Type)})({UTy(from)}){v}",
      IrCastOp.FPToUI => $"({Ty(c.Type)})({UTy(c.Type)}){v}",
      IrCastOp.IntToPtr => $"(void *)(intptr_t){v}",
      IrCastOp.PtrToInt when c.Type.Equals(IrType.U32) => throw new EmitDeclinedException(
        "C emission: a data pointer kept in PowerBASIC's four bytes does not hold a 64-bit host's address"),
      IrCastOp.PtrToInt => $"({Ty(c.Type)})(intptr_t){v}",
      _ => throw EmitDeclinedException.For("C emission", c),
    };
  }

  #endregion

  #region operands

  /// <summary>The C expression naming a value: a constant literal, a symbol, or an SSA local.</summary>
  private string Ref(IrValue v) => v switch {
    IrConstantInt i when i.Type.Bits >= 64 => i.Value.ToString(CultureInfo.InvariantCulture) + "LL",
    IrConstantInt i => "(" + Ty(i.Type) + ")" + i.Value.ToString(CultureInfo.InvariantCulture),
    IrConstantFloat f => FloatLiteral(f),
    IrNullPtr => "((void *)0)",
    IrUndef u => u.Type.Kind == IrTypeKind.Ptr ? "((void *)0)" : "(" + Ty(u.Type) + ")0",
    // The address of a basic block - what ON ERROR arms its handler with. Standard C has no such
    // value (GCC's '&&label' is an extension, and even with it the non-local jump ON ERROR performs
    // needs setjmp/longjmp rather than a computed goto), so this declines instead of naming the
    // block and emitting something that compiles but does not handle errors.
    IrBlockAddress => throw new EmitDeclinedException(
      "C emission: the address of a basic block - ON ERROR arms a handler with one, and CODEPTR32 of "
      + "a label is one. GCC's '&&label' is an extension, and even with it the jump ON ERROR performs "
      + "is non-local, from an arbitrary fault point, so it needs setjmp/longjmp rather than a "
      + "computed goto - which this emitter does not model yet."),
    // The far entry thunk of a procedure. It exists because a 16-bit far call pushes one word more
    // than a near RET pops - a distinction a hosted C target does not have and cannot be given a
    // truthful address for, so a delegate declines here rather than being emitted as the function
    // itself and silently losing the ABI the value was built for.
    IrFarEntry farEntry => throw new EmitDeclinedException(
      $"C emission: the far entry thunk of '{farEntry.Target.Name}' - an adapter that exists only "
      + "because a far call and a near return disagree about the stack by one word, which is a "
      + "real-mode fact with no hosted equivalent"),
    // a global's IR value is its ADDRESS: a byte blob is an array (which decays), a scalar
    // global is a plain object whose address has to be taken
    // a global's IR value is its ADDRESS: an array (byte blob or element array) decays, a
    // single object needs its address taken
    IrGlobalVariable g => (!g.HasConstantInitializer && g.Count <= 1 ? "(void *)&" : "(void *)") + Sanitize(g.Name),
    IrFunction f => FuncName(f),
    _ => this.Name(v),
  };

  /// <summary>Exact round-tripping literal ("G17"), so no precision is lost through the text form.</summary>
  private static string FloatLiteral(IrConstantFloat f) {
    if (!f.TryGetDoubleExact(out var value))
      throw new EmitDeclinedException($"C emission: x87 constant {f.Float80.ToLlvmHexString()} cannot fit binary64");
    var text = value.ToString("G17", CultureInfo.InvariantCulture);
    if (!text.Contains('.') && !text.Contains('E') && !text.Contains("Inf") && !text.Contains("NaN"))
      text += ".0";
    return f.Type.Bits == 32 ? text + "f" : text;
  }

  private string Name(IrValue v) {
    if (this._names.TryGetValue(v, out var name))
      return name;
    name = "v" + this._slot++;
    this._names[v] = name;
    return name;
  }

  #endregion
}
