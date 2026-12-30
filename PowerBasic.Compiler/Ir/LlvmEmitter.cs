using System.Globalization;
using System.Text;
using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir;

/// <summary>
/// Emits strictly-valid textual LLVM IR (a <c>.ll</c> module) that the real LLVM
/// toolchain accepts (<c>llvm-as</c>, <c>opt -passes=verify</c>) and can lower to any
/// LLVM target (<c>llc</c>). This is what takes the compiler beyond 16-bit DOS: the
/// optimized IR is handed to LLVM's back end for x86-64/ARM/etc. Differs from
/// <see cref="IrPrinter"/> in using LLVM's spelling - <c>float</c>/<c>double</c>/<c>x86_fp80</c>
/// and the <c>getelementptr i8</c> form for byte-offset GEPs.
/// </summary>
public sealed class LlvmEmitter {

  private readonly Dictionary<IrValue, string> _names = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
  private Dictionary<IrBasicBlock, string> _labels = new(ReferenceEqualityComparer.Instance);
  private int _slot;
  private bool _linearPointerAddresses;
  private IrAlignmentAnalysis? _alignment;

  /// <summary>
  /// Emits a complete module, or returns null and reports WHICH construct this back end has no
  /// rendering for.
  ///
  /// <para>
  /// This is the entry a compilation driver uses, and the reason is that nothing catches a throw
  /// behind it: the x86-16 path can decline a function and let the direct emitter take it, but a
  /// <c>.ll</c> module has no second producer. A refusal that names the construct is the whole value
  /// this back end can offer for a program it cannot render - the same shape
  /// <see cref="IrLowering.TryLowerModule(Semantics.SemanticModel, out string?)"/> already has for
  /// the stage before it.
  /// </para>
  /// </summary>
  public static string? TryEmit(IrModule module, string? targetTriple, out string? declinedBecause) {
    declinedBecause = null;
    try {
      return Emit(module, targetTriple);
    } catch (EmitDeclinedException e) {
      declinedBecause = e.Message;
      return null;
    }
  }

  /// <summary>
  /// Emits a complete module, optionally with a target triple/datalayout header, raising
  /// <see cref="EmitDeclinedException"/> for a construct outside what this back end renders. Callers
  /// that cannot state in advance that a module is renderable want <see cref="TryEmit"/> instead.
  /// </summary>
  public static string Emit(IrModule module, string? targetTriple = null) {
    var sb = new StringBuilder();
    sb.Append("; ModuleID = '").Append(module.Name).Append("'\n");
    if (targetTriple is not null)
      sb.Append("target triple = \"").Append(targetTriple).Append("\"\n");
    if (sb.Length > 0)
      sb.Append('\n');
    foreach (var g in module.Globals)
      if (g.Bytes is { } bytes)
        sb.Append('@').Append(g.Name).Append(" = private constant [").Append(bytes.Length).Append(" x i8] c\"")
          .Append(EscapeBytes(bytes)).Append("\"\n");
      else if (g.IntegerValues is { } integers)
        EmitIntegerGlobal(sb, g, integers);
      else if (g.FloatingValues is { } values)
        EmitFloatingGlobal(sb, g, values);
      else if (g.ExtendedValues is { } extended)
        EmitExtendedGlobal(sb, g, extended);
      else
        sb.Append('@').Append(g.Name).Append(" = global ")
          .Append(g.Count > 1 ? $"[{g.Count} x {Ty(g.ValueType)}]" : Ty(g.ValueType))
          .Append(g.IsZeroInitialized ? " zeroinitializer" : "").Append('\n');
    if (module.Globals.Count > 0)
      sb.Append('\n');
    for (var i = 0; i < module.Functions.Count; ++i) {
      if (i > 0)
        sb.Append('\n');
      sb.Append(new LlvmEmitter {
        _linearPointerAddresses = HasLinearPointerAddresses(targetTriple),
      }.EmitFunction(module.Functions[i]));
    }
    return sb.ToString();
  }

  private static void EmitExtendedGlobal(StringBuilder sb, IrGlobalVariable global, IrFloat80[] values) {
    if (!global.HasValidExtendedInitializer)
      throw new EmitDeclinedException($"LLVM emission: invalid extended initializer for '{global.Name}'");
    sb.Append('@').Append(global.Name).Append(" = private constant [").Append(values.Length)
      .Append(" x x86_fp80] [");
    for (var i = 0; i < values.Length; ++i) {
      if (i > 0)
        sb.Append(", ");
      sb.Append("x86_fp80 ").Append(values[i].ToLlvmHexString());
    }
    sb.Append("]\n");
  }

  private static void EmitIntegerGlobal(StringBuilder sb, IrGlobalVariable global, long[] values) {
    if (!global.HasValidIntegerInitializer)
      throw new EmitDeclinedException($"LLVM emission: invalid typed initializer for '{global.Name}'");
    var type = Ty(global.ValueType);
    sb.Append('@').Append(global.Name).Append(" = private constant [").Append(values.Length).Append(" x ")
      .Append(type).Append("] [");
    for (var i = 0; i < values.Length; ++i) {
      if (i > 0)
        sb.Append(", ");
      sb.Append(type).Append(' ').Append(IrConstFold.Wrap(values[i], global.ValueType)
        .ToString(CultureInfo.InvariantCulture));
    }
    sb.Append("]\n");
  }

  private static void EmitFloatingGlobal(StringBuilder sb, IrGlobalVariable global, IReadOnlyList<double> values) {
    if (!global.ValueType.IsIeeeFloat || global.ValueType.Bits is not (32 or 64) || values.Count != global.Count)
      throw new Backend.BackendInvariantException("LLVM back end", "LlvmEmitter.EmitFloatingGlobal",
        "a typed floating initializer has matching binary32/binary64 element type and element count");
    var type = Ty(global.ValueType);
    sb.Append('@').Append(global.Name).Append(" = private constant [").Append(values.Count).Append(" x ")
      .Append(type).Append("] [");
    for (var i = 0; i < values.Count; ++i) {
      if (i > 0)
        sb.Append(", ");
      var value = global.ValueType.Bits == 32 ? (double)(float)values[i] : values[i];
      sb.Append(type).Append(' ').Append(FormatFloat(value));
    }
    sb.Append("]\n");
  }

  /// <summary>Emits a single function as a self-contained module fragment.</summary>
  public static string Emit(IrFunction function) => new LlvmEmitter().EmitFunction(function);

  private static bool HasLinearPointerAddresses(string? triple)
    => triple?.Split('-')[0] is "x86_64" or "i386" or "i486" or "i586" or "i686";

  private ulong AccessAlignment(IrInstruction access)
    => Math.Min(this._alignment?.AccessAlignmentAt(access, this._linearPointerAddresses) ?? 1UL, 1UL << 29);

  private string EmitFunction(IrFunction fn) {
    if (this._linearPointerAddresses && !fn.IsDeclaration)
      this._alignment = new IrAlignmentAnalysis(IrDominators.Build(fn));
    this.AssignNames(fn);
    var sb = new StringBuilder();
    sb.Append(fn.IsDeclaration ? "declare " : "define ").Append(Ty(fn.ReturnType)).Append(" @").Append(fn.Name).Append('(');
    for (var i = 0; i < fn.Parameters.Count; ++i) {
      if (i > 0)
        sb.Append(", ");
      sb.Append(Ty(fn.Parameters[i].Type)).Append(' ').Append(this.Ref(fn.Parameters[i]));
    }
    if (fn.IsVarArgs)
      sb.Append(fn.Parameters.Count > 0 ? ", ..." : "...");
    sb.Append(')');
    if (fn.IsDeclaration)
      return sb.Append('\n').ToString();

    if (ReciprocalEstimates(fn) is { } reciprocalEstimates)
      sb.Append(" \"reciprocal-estimates\"=\"").Append(reciprocalEstimates).Append('"');
    sb.Append(" {\n");
    foreach (var block in fn.Blocks) {
      sb.Append(this._labels[block]).Append(":\n");
      foreach (var inst in block.Instructions)
        sb.Append("  ").Append(this.EmitInstruction(inst)).Append('\n');
    }
    sb.Append("}\n");
    return sb.ToString();
  }

  /// <summary>
  /// Names every block, parameter and non-void instruction before a line is emitted. LLVM keeps the
  /// labels and the values of a function in ONE symbol table and rejects a name defined twice, while
  /// an IR name is only a hint - two <c>FOR i%</c> loops both call their counter <c>i</c> - so a
  /// repeated name takes the first free <c>.1</c>, <c>.2</c>, ... suffix. Labels are named first, from
  /// the blocks alone, so a label is the same whichever function's emission spells it.
  /// </summary>
  private void AssignNames(IrFunction fn) {
    this._labels = LabelNames(fn, this._taken);
    foreach (var arg in fn.Parameters)
      this._names[arg] = this.LocalName(arg.Name);
    foreach (var block in fn.Blocks)
      foreach (var inst in block.Instructions)
        if (!inst.Type.IsVoid)
          this._names[inst] = this.LocalName(inst.Name);
  }

  private static Dictionary<IrBasicBlock, string> LabelNames(IrFunction fn, HashSet<string> taken) {
    var labels = new Dictionary<IrBasicBlock, string>(ReferenceEqualityComparer.Instance);
    foreach (var block in fn.Blocks)
      labels[block] = Quote(Unique(block.Label, taken));
    return labels;
  }

  /// <summary>An unnamed (or empty-named) value takes the next slot number, as LLVM numbers it.</summary>
  private string LocalName(string? hint) =>
    "%" + (string.IsNullOrEmpty(hint)
      ? (this._slot++).ToString(CultureInfo.InvariantCulture)
      : Quote(Unique(hint, this._taken)));

  private static string Unique(string name, HashSet<string> taken) {
    if (taken.Add(name))
      return name;
    for (var suffix = 1; ; ++suffix) {
      var candidate = name + "." + suffix.ToString(CultureInfo.InvariantCulture);
      if (taken.Add(candidate))
        return candidate;
    }
  }

  /// <summary>
  /// A local name as LLVM reads it: bare when it matches <c>[-a-zA-Z$._][-a-zA-Z$._0-9]*</c>, else in
  /// quotes with <c>"</c>, <c>\</c> and every non-printable byte escaped as <c>\XX</c> (LLVM LangRef,
  /// "Identifiers"). A name starting with a digit is quoted too: bare, LLVM would read it as a number.
  /// </summary>
  private static string Quote(string name) =>
    name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(IsBareNameChar)
      ? name
      : "\"" + EscapeBytes(Encoding.UTF8.GetBytes(name)) + "\"";

  private static bool IsBareNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '$' or '.' or '_';

  /// <summary>
  /// A block as an operand. Branches only name blocks of their own function; a block address may
  /// name one of another function, whose labels depend on its blocks alone and so are recomputed.
  /// </summary>
  private string BlockRef(IrBasicBlock block) =>
    "%" + (this._labels.TryGetValue(block, out var label) ? label
      : block.Parent is { } owner ? LabelNames(owner, new(StringComparer.Ordinal))[block]
      : throw new Backend.BackendInvariantException("LLVM back end", "LlvmEmitter.BlockRef",
          "a branch target or block address belongs to a function (IrFunction.AddBlock sets Parent)"));

  private string EmitInstruction(IrInstruction inst) {
    // BASIC's assignment conversion ROUNDS a real into an integer, and `fptosi`/`fptoui` truncate -
    // so the rounding has to be done first and explicitly. llvm.rint rounds by the current mode,
    // which is nearest-ties-to-even, the same rule the x87 default applies on the native path.
    //
    // Both signednesses, because PB rounds either way: its `b?? = 3.5` is 4 exactly as its
    // `i% = 3.5` is, oracle-verified against genuine PBC 3.5 for BYTE, WORD and DWORD.
    if (inst is IrCast { Op: IrCastOp.FPToSIRound or IrCastOp.FPToUIRound } round) {
      var floatType = Ty(round.Value.Type);
      var rounded = "%" + Unique("rint." + this._slot++.ToString(CultureInfo.InvariantCulture), this._taken);
      var convert = round.Op == IrCastOp.FPToSIRound ? "fptosi" : "fptoui";
      return $"{rounded} = call {floatType} @llvm.rint.{Suffix(round.Value.Type)}({floatType} {this.Ref(round.Value)})"
        + "\n  " + $"{this.Ref(round)} = {convert} {floatType} {rounded} to {Ty(round.Type)}";
    }
    var lhs = inst.Type.IsVoid ? "" : this.Ref(inst) + " = ";
    return lhs + inst switch {
      IrFNeg neg => $"fneg{FastMath(neg)} {Ty(neg.Type)} {this.Ref(neg.Value)}",
      IrBinary b when b.IsFloatOp => $"{Mnemonic(b.Op)}{FastMath(b)} {Ty(b.Type)} {this.Ref(b.Lhs)}, {this.Ref(b.Rhs)}",
      IrBinary b => $"{Mnemonic(b.Op)} {Ty(b.Type)} {this.Ref(b.Lhs)}, {this.Ref(b.Rhs)}",
      IrCmp c when IsFloatPred(c.Pred) => $"fcmp{FastMath(c)} {Mnemonic(c.Pred)} {Ty(c.Lhs.Type)} {this.Ref(c.Lhs)}, {this.Ref(c.Rhs)}",
      IrCmp c => $"icmp {Mnemonic(c.Pred)} {Ty(c.Lhs.Type)} {this.Ref(c.Lhs)}, {this.Ref(c.Rhs)}",
      IrCast { Op: IrCastOp.PtrToInt } address when address.Type.Equals(IrType.U32) => throw new EmitDeclinedException(
        "LLVM emission: a data pointer kept in PowerBASIC's four bytes does not hold a 64-bit host's address"),
      IrCast c => $"{Mnemonic(c.Op)} {Ty(c.Value.Type)} {this.Ref(c.Value)} to {Ty(c.Type)}",
      IrAlloca a when CEmitter.StartsEmpty(a)
        => $"alloca {Ty(a.Allocated)}, i32 {Math.Max(a.Count, 1)}\n  store [{Math.Max(a.Count, 1)} x {Ty(a.Allocated)}] zeroinitializer, ptr {this.Ref(a)}, align 1",
      IrAlloca a => a.Count > 1 ? $"alloca {Ty(a.Allocated)}, i32 {a.Count}" : $"alloca {Ty(a.Allocated)}",
      // Packed UDT members may begin at any byte offset. Only a target-compatible dominating
      // guard on the exact pointer can raise the conservative byte-alignment default.
      IrLoad l => $"load {Ty(l.Type)}, ptr {this.Ref(l.Pointer)}, align {this.AccessAlignment(l)}",
      IrStore s => $"store {Ty(s.Value.Type)} {this.Ref(s.Value)}, ptr {this.Ref(s.Pointer)}, align {this.AccessAlignment(s)}",
      IrGep g => $"getelementptr {Ty(g.ElementType ?? IrType.I8)}, ptr {this.Ref(g.BasePtr)}, {Ty(g.ByteOffset.Type)} {this.Ref(g.ByteOffset)}",
      IrPhi p => $"phi {Ty(p.Type)} {this.PhiInputs(p)}",
      IrSelect sel => $"select i1 {this.Ref(sel.Condition)}, {Ty(sel.Type)} {this.Ref(sel.IfTrue)}, {Ty(sel.Type)} {this.Ref(sel.IfFalse)}",
      // a variadic callee needs its FUNCTION type spelled out at the call, which LLVM requires
      // wherever the argument list cannot be read off the declaration
      IrCall call => $"call{FastMath(call)} {CalleeType(call)} {this.Ref(call.Callee)}({this.Args(call)})",
      IrRet r => r.HasValue ? $"ret {Ty(r.Value!.Type)} {this.Ref(r.Value)}" : "ret void",
      IrBr br => $"br label {this.BlockRef(br.Target)}",
      IrCondBr cb => $"br i1 {this.Ref(cb.Condition)}, label {this.BlockRef(cb.IfTrue)}, label {this.BlockRef(cb.IfFalse)}",
      IrSwitch sw => this.EmitSwitch(sw),
      IrIndirectBr ib => $"indirectbr ptr {this.Ref(ib.Address)}, [ {string.Join(", ", ib.Targets.Select(t => "label " + this.BlockRef(t)))} ]",
      IrUnreachable => "unreachable",
      _ => throw EmitDeclinedException.For("LLVM emission", inst),
    };
  }

  /// <summary>LLVM spelling of the exact per-instruction floating-point relaxation contract.</summary>
  private static string FastMath(IrInstruction instruction) {
    var flags = instruction.FastMathFlags;
    if (flags == IrFastMathFlags.None)
      return "";
    if ((flags & IrFastMathFlags.Fast) == IrFastMathFlags.Fast)
      return " fast";

    var names = new List<string>(7);
    if ((flags & IrFastMathFlags.Reassociate) != 0) names.Add("reassoc");
    if ((flags & IrFastMathFlags.NoNaNs) != 0) names.Add("nnan");
    if ((flags & IrFastMathFlags.NoInfs) != 0) names.Add("ninf");
    if ((flags & IrFastMathFlags.NoSignedZeros) != 0) names.Add("nsz");
    if ((flags & IrFastMathFlags.AllowReciprocal) != 0) names.Add("arcp");
    if ((flags & IrFastMathFlags.AllowContract) != 0) names.Add("contract");
    if ((flags & IrFastMathFlags.ApproxFunc) != 0) names.Add("afn");
    return names.Count == 0 ? "" : " " + string.Join(" ", names);
  }

  /// <summary>
  /// Requests target-selected estimates for the precisions with the corresponding IR permissions.
  /// LLVM uses the function attribute to override target defaults, but instruction flags still
  /// determine whether a particular estimate is legal.
  /// </summary>
  private static string? ReciprocalEstimates(IrFunction function) {
    var div32 = false;
    var div64 = false;
    var sqrt32 = false;
    var sqrt64 = false;
    const IrFastMathFlags required = IrFastMathFlags.AllowReciprocal | IrFastMathFlags.NoInfs;
    foreach (var division in function.AllInstructions.OfType<IrBinary>()) {
      if (division.Op != IrBinaryOp.FDiv || (division.FastMathFlags & required) != required)
        continue;
      switch (division.Type.Bits) {
        case 32:
          div32 = true;
          sqrt32 |= HasRsqrtEstimateContract(division, "llvm.sqrt.f32");
          break;
        case 64:
          div64 = true;
          sqrt64 |= HasRsqrtEstimateContract(division, "llvm.sqrt.f64");
          break;
      }
    }

    var kinds = new List<string>(4);
    if (div32) kinds.Add("divf");
    if (div64) kinds.Add("divd");
    if (sqrt32) kinds.Add("sqrtf");
    if (sqrt64) kinds.Add("sqrtd");
    return kinds.Count == 0 ? null : string.Join(",", kinds);
  }

  private static bool HasRsqrtEstimateContract(IrBinary division, string intrinsicName) {
    const IrFastMathFlags rootRequired = IrFastMathFlags.AllowContract | IrFastMathFlags.ApproxFunc
      | IrFastMathFlags.NoInfs;
    const IrFastMathFlags divisionRequired = rootRequired | IrFastMathFlags.AllowReciprocal;
    return (division.FastMathFlags & divisionRequired) == divisionRequired
      && division.Lhs is IrConstantFloat numerator && numerator.IsExactly(1.0)
      && division.Rhs is IrCall root && root.Callee is IrFunction intrinsic && intrinsic.Name == intrinsicName
      && (root.FastMathFlags & rootRequired) == rootRequired;
  }

  private string PhiInputs(IrPhi phi) =>
    string.Join(", ", phi.IncomingBlocks.Select((blk, i) => $"[ {this.Ref(phi.GetOperand(i))}, {this.BlockRef(blk)} ]"));

  private string Args(IrCall call) =>
    string.Join(", ", call.Args.Select(a => $"{Ty(a.Type)} {this.Ref(a)}"));

  /// <summary>
  /// What a call names between <c>call</c> and the callee: ordinarily the RESULT type, but for a
  /// variadic callee the whole function type - which is what tells LLVM where the declared
  /// parameters stop and the variadic ones begin.
  /// </summary>
  private static string CalleeType(IrCall call) {
    if (call.Callee is not IrFunction { IsVarArgs: true } callee)
      return Ty(call.Type);
    var declared = string.Join(", ", callee.Parameters.Select(p => Ty(p.Type)));
    return $"{Ty(callee.ReturnType)} ({(declared.Length > 0 ? declared + ", ..." : "...")})";
  }

  private string EmitSwitch(IrSwitch sw) {
    var cases = string.Join(" ", sw.Cases.Select(c => $"{Ty(sw.Condition.Type)} {c.Value}, label {this.BlockRef(c.Target)}"));
    return $"switch {Ty(sw.Condition.Type)} {this.Ref(sw.Condition)}, label {this.BlockRef(sw.DefaultTarget)} [ {cases} ]";
  }

  private string Ref(IrValue value) => value switch {
    IrConstantWideInt wide => wide.BitPattern.ToString(CultureInfo.InvariantCulture),
    IrConstantInt ci => ci.Value.ToString(CultureInfo.InvariantCulture),
    IrConstantFloat { Type: { Bits: 80, Format: IrFloatFormat.Ieee } } cf => cf.Float80.ToLlvmHexString(),
    IrConstantFloat cf => FormatFloat(cf.Value),
    IrNullPtr => "null",
    IrUndef => "undef",
    // an ON ERROR handler's address; the enclosing function is never optimized, so LLVM's
    // requirement that a blockaddress-taken block stay intact is met by construction
    IrBlockAddress ba => $"blockaddress(@{ba.Block.Parent?.Name ?? throw new Backend.BackendInvariantException(
      "LLVM back end", "LlvmEmitter.Ref",
      "a block whose address is taken belongs to a function (IrFunction.AddBlock sets Parent)")}, {this.BlockRef(ba.Block)})",
    // A far entry thunk is one word of 16-bit stack discipline, not a function LLVM can name: the
    // adapter has no IR body to emit and its whole content is the difference between a far call and a
    // near return. Declining keeps the module honest rather than pointing a delegate at the callee
    // and losing the adaptation.
    IrFarEntry farEntry => throw new EmitDeclinedException(
      $"LLVM emission: the far entry thunk of '{farEntry.Target.Name}' - a real-mode adapter between "
      + "a far call and a near return, which has no body to emit here"),
    IrGlobalValue gv => "@" + gv.Name,
    // Not "%undef": AssignNames names every parameter and every non-void instruction of the function
    // before a line of it is emitted, so a value with no name here is one from ANOTHER function, or a
    // void instruction read as an operand - both IR the verifier rejects. Rendering it as undef
    // produced a module that assembles and computes something else, which is the one outcome worse
    // than a stack trace.
    _ => this._names.TryGetValue(value, out var n) ? n
      : throw new Backend.BackendInvariantException("LLVM back end", "LlvmEmitter.Ref",
          $"every operand is a constant, a global, or a value named by AssignNames ({value.GetType().Name} is none)"),
  };

  /// <summary>
  /// LLVM type spelling. LLVM integers are signless, so an unsigned IR type renders as the same
  /// <c>iN</c> - the signedness travels on the instruction (<c>udiv</c>, <c>ult</c>, <c>zext</c>),
  /// which is exactly how it reaches this emitter. Microsoft Binary Format has no LLVM spelling at
  /// all and must be converted to IEEE before it gets here (<see cref="IrCastOp.MbfToFP"/>).
  /// </summary>
  /// <summary>The type suffix an LLVM intrinsic name carries (<c>llvm.rint.f64</c>).</summary>
  private static string Suffix(IrType t) => "f" + t.Bits;

  private static string Ty(IrType t) => t.Kind switch {
    IrTypeKind.Void => "void",
    IrTypeKind.Int => "i" + t.Bits,
    IrTypeKind.Float when t.IsMbf => throw new EmitDeclinedException(
      $"LLVM emission: a value in Microsoft Binary Format ({t}), which has no LLVM type "
      + "- it has to be converted to IEEE with MbfToFP before emission"),
    IrTypeKind.Float => t.Bits switch { 32 => "float", 64 => "double", 80 => "x86_fp80", _ => "fp" + t.Bits },
    IrTypeKind.Vector => $"<{t.LaneCount} x {Ty(t.LaneType!)}>",
    IrTypeKind.Ptr => "ptr",
    _ => "void",
  };

  /// <summary>Escapes bytes for an LLVM c"..." string constant or quoted name (\XX hex for non-printables).</summary>
  private static string EscapeBytes(byte[] bytes) {
    var sb = new StringBuilder(bytes.Length);
    foreach (var b in bytes)
      if (b is >= 0x20 and < 0x7F && b != (byte)'"' && b != (byte)'\\')
        sb.Append((char)b);
      else
        sb.Append('\\').Append(b.ToString("X2", CultureInfo.InvariantCulture));
    return sb.ToString();
  }

  /// <summary>LLVM accepts hex float literals; emit doubles as 0x-bit-pattern to round-trip exactly.</summary>
  private static string FormatFloat(double value) =>
    "0x" + BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);

  private static bool IsFloatPred(IrCmpPred p) => p is >= IrCmpPred.Foeq;

  private static string Mnemonic(IrBinaryOp op) => op switch {
    IrBinaryOp.Add => "add", IrBinaryOp.Sub => "sub", IrBinaryOp.Mul => "mul",
    IrBinaryOp.SDiv => "sdiv", IrBinaryOp.UDiv => "udiv", IrBinaryOp.SRem => "srem", IrBinaryOp.URem => "urem",
    IrBinaryOp.And => "and", IrBinaryOp.Or => "or", IrBinaryOp.Xor => "xor",
    IrBinaryOp.Shl => "shl", IrBinaryOp.LShr => "lshr", IrBinaryOp.AShr => "ashr",
    IrBinaryOp.FAdd => "fadd", IrBinaryOp.FSub => "fsub", IrBinaryOp.FMul => "fmul", IrBinaryOp.FDiv => "fdiv",
    _ => op.ToString().ToLowerInvariant(),
  };

  private static string Mnemonic(IrCmpPred p) => p switch {
    IrCmpPred.Eq => "eq", IrCmpPred.Ne => "ne",
    IrCmpPred.Slt => "slt", IrCmpPred.Sle => "sle", IrCmpPred.Sgt => "sgt", IrCmpPred.Sge => "sge",
    IrCmpPred.Ult => "ult", IrCmpPred.Ule => "ule", IrCmpPred.Ugt => "ugt", IrCmpPred.Uge => "uge",
    IrCmpPred.Foeq => "oeq", IrCmpPred.Fone => "one", IrCmpPred.Folt => "olt",
    IrCmpPred.Fole => "ole", IrCmpPred.Fogt => "ogt", IrCmpPred.Foge => "oge",
    _ => p.ToString().ToLowerInvariant(),
  };

  private static string Mnemonic(IrCastOp op) => op switch {
    IrCastOp.Trunc => "trunc", IrCastOp.ZExt => "zext", IrCastOp.SExt => "sext",
    IrCastOp.FPToSI => "fptosi", IrCastOp.FPToUI => "fptoui", IrCastOp.SIToFP => "sitofp", IrCastOp.UIToFP => "uitofp",
    IrCastOp.FPTrunc => "fptrunc", IrCastOp.FPExt => "fpext",
    IrCastOp.IntToPtr => "inttoptr", IrCastOp.PtrToInt => "ptrtoint", IrCastOp.BitCast => "bitcast",
    _ => op.ToString().ToLowerInvariant(),
  };
}
