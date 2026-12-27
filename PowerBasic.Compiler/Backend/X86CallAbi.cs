using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>The order in which argument groups are placed on the 16-bit x86 stack.</summary>
public enum X86StackArgumentOrder { LeftToRight, RightToLeft }

/// <summary>Which side restores SP after a 16-bit x86 stack call.</summary>
public enum X86StackCleanup { Caller, Callee }

/// <summary>The return-address width used by a 16-bit x86 call.</summary>
public enum X86CallDistance { Near, Far }

/// <summary>The BP-relative incoming-parameter layout of an x86-16 function definition.</summary>
public readonly record struct X86DefinitionStackLayout(int[] ParameterOffsets, int ParameterBytes,
    IReadOnlyList<Reg>? RegisterSpills = null) {

  /// <summary>
  /// The argument registers a register convention's prologue pushes, in parameter order, to give the
  /// leading parameters the negative offsets in <see cref="ParameterOffsets"/>. Empty for a stack ABI.
  /// </summary>
  public IReadOnlyList<Reg> Spills => this.RegisterSpills ?? [];
}

/// <summary>One register-carried argument and its little-endian word registers (low word first).</summary>
public readonly record struct X86RegisterArgumentPlacement(int ArgumentIndex, IReadOnlyList<Reg> WordRegisters);

/// <summary>
/// The register arguments and the first stack argument selected for a register-convention signature.
/// Watcom and the repository's FASTCALL take a register PREFIX; the Microsoft and Borland allocators
/// may put an argument on the stack and still give a later one a register, so the stack arguments are
/// every argument without a placement (<see cref="StackArguments"/>), not merely the suffix.
/// </summary>
public sealed record X86RegisterArgumentLayout(
    IReadOnlyList<X86RegisterArgumentPlacement> RegisterArguments,
    int FirstStackArgument,
    int? UnsupportedRegisterArgumentIndex = null) {

  /// <summary>The indices of the arguments that travel on the stack, in argument order.</summary>
  public IReadOnlyList<int> StackArguments(int argumentCount) {
    var inRegisters = this.RegisterArguments.Select(argument => argument.ArgumentIndex).ToHashSet();
    return Enumerable.Range(0, argumentCount).Where(index => !inRegisters.Contains(index)).ToArray();
  }
}

/// <summary>
/// What a register allocator needs to know about one argument: the C type family it belongs to.
/// The vendors decide registers by this family rather than by size alone - a near pointer and an
/// <c>int</c> are both one word, yet Microsoft and Borland try different registers first for them.
/// </summary>
public enum X86ArgumentClass {
  /// <summary>An 8- or 16-bit integer (<c>char</c>, <c>int</c>).</summary>
  Word,
  /// <summary>A one-word near pointer - how a BYREF argument crosses.</summary>
  NearPointer,
  /// <summary>A 32-bit integer (<c>long</c>).</summary>
  Long,
  /// <summary>A segment:offset pair (<c>far</c> pointer).</summary>
  FarPointer,
  /// <summary>An IEEE single (<c>float</c>).</summary>
  Single,
  /// <summary>An IEEE double.</summary>
  Double,
  /// <summary>Any other shape (an aggregate, an 80-bit real, a QUAD) - no register rule is modelled.</summary>
  Other,
}

/// <summary>
/// The concrete x86-16 rules selected from a source-level calling-convention identity. Register
/// lists describe the compiler's existing DOS convention in argument order; remaining arguments
/// use <see cref="StackArgumentOrder"/>. Far variants will be separate descriptors once the source
/// language and memory model can distinguish them.
/// </summary>
public sealed record X86CallAbi(
    IrCallConvention Convention,
    X86StackArgumentOrder StackArgumentOrder,
    X86StackCleanup StackCleanup,
    X86CallDistance Distance,
    IReadOnlyList<Reg> ArgumentRegisters) {

  private static readonly IReadOnlyList<Reg> _NO_REGISTERS = Array.AsReadOnly(Array.Empty<Reg>());
  private static readonly IReadOnlyList<Reg> _FASTCALL_REGISTERS =
    Array.AsReadOnly(new[] { Reg.AX, Reg.DX, Reg.BX });
  private static readonly IReadOnlyList<Reg> _WATCALL_REGISTERS =
    Array.AsReadOnly(new[] { Reg.AX, Reg.DX, Reg.BX, Reg.CX });
  private static readonly X86CallAbi _BASIC = new(IrCallConvention.Basic,
    X86StackArgumentOrder.LeftToRight, X86StackCleanup.Callee, X86CallDistance.Near, _NO_REGISTERS);
  private static readonly X86CallAbi _PASCAL = new(IrCallConvention.Pascal,
    X86StackArgumentOrder.LeftToRight, X86StackCleanup.Callee, X86CallDistance.Near, _NO_REGISTERS);
  private static readonly X86CallAbi _CDECL = new(IrCallConvention.Cdecl,
    X86StackArgumentOrder.RightToLeft, X86StackCleanup.Caller, X86CallDistance.Near, _NO_REGISTERS);
  private static readonly X86CallAbi _STDCALL = new(IrCallConvention.Stdcall,
    X86StackArgumentOrder.RightToLeft, X86StackCleanup.Callee, X86CallDistance.Near, _NO_REGISTERS);
  private static readonly X86CallAbi _FASTCALL = new(IrCallConvention.Fastcall,
    X86StackArgumentOrder.LeftToRight, X86StackCleanup.Callee, X86CallDistance.Near, _FASTCALL_REGISTERS);
  private static readonly X86CallAbi _WATCALL = new(IrCallConvention.Watcall,
    X86StackArgumentOrder.RightToLeft, X86StackCleanup.Caller, X86CallDistance.Near, _WATCALL_REGISTERS);
  private static readonly X86CallAbi _WATCALL_FPC = new(IrCallConvention.WatcallFpc,
    X86StackArgumentOrder.RightToLeft, X86StackCleanup.Caller, X86CallDistance.Near, _WATCALL_REGISTERS);
  // Microsoft C/C++ 7.0 cl.hlp "/Gr": "the remaining parameters are passed using the FORTRAN/Pascal
  // calling convention"; Borland C++ 4.0 Programmer's Guide Table 2.9: __fastcall "Left first",
  // popped by the "Callee". The register list is the candidate set; the typed order is in
  // PlanVendorFastcallArguments.
  private static readonly X86CallAbi _MS_FASTCALL = new(IrCallConvention.MsFastcall,
    X86StackArgumentOrder.LeftToRight, X86StackCleanup.Callee, X86CallDistance.Near, _FASTCALL_REGISTERS);
  private static readonly X86CallAbi _BC_FASTCALL = new(IrCallConvention.BcFastcall,
    X86StackArgumentOrder.LeftToRight, X86StackCleanup.Callee, X86CallDistance.Near, _FASTCALL_REGISTERS);
  /// <summary>The environment far pointer a pb36 closure call hands its callee - offset, then segment.</summary>
  private static readonly IReadOnlyList<Reg> _CLOSURE_ENV_REGISTERS = Array.AsReadOnly(new[] { Reg.BX, Reg.CX });
  private static readonly X86CallAbi _BASIC_CLOSURE = new(IrCallConvention.BasicClosure,
    X86StackArgumentOrder.LeftToRight, X86StackCleanup.Callee, X86CallDistance.Far, _CLOSURE_ENV_REGISTERS);

  /// <summary>Returns the compiler's near, real-mode DOS ABI for a source convention.</summary>
  public static X86CallAbi For(IrCallConvention convention) => convention switch {
    IrCallConvention.Basic => _BASIC,
    IrCallConvention.Pascal => _PASCAL,
    IrCallConvention.Cdecl => _CDECL,
    IrCallConvention.Stdcall => _STDCALL,
    IrCallConvention.Fastcall => _FASTCALL,
    IrCallConvention.Watcall => _WATCALL,
    IrCallConvention.WatcallFpc => _WATCALL_FPC,
    IrCallConvention.MsFastcall => _MS_FASTCALL,
    IrCallConvention.BcFastcall => _BC_FASTCALL,
    IrCallConvention.BasicClosure => _BASIC_CLOSURE,
    _ => throw new ArgumentOutOfRangeException(nameof(convention), convention, null),
  };

  /// <summary>Whether <paramref name="convention"/> passes any argument in a register.</summary>
  public static bool IsRegisterConvention(IrCallConvention convention)
    => convention is IrCallConvention.Fastcall or IrCallConvention.MsFastcall or IrCallConvention.BcFastcall
      or IrCallConvention.Watcall or IrCallConvention.WatcallFpc;

  /// <summary>The register class of an IR value type.</summary>
  public static X86ArgumentClass Classify(IrType type) => type switch {
    { IsInteger: true, Bits: 8 or 16 } => X86ArgumentClass.Word,
    { IsPointer: true, AddressSpace: 0 } => X86ArgumentClass.NearPointer,
    { IsFarPointer: true } => X86ArgumentClass.FarPointer,
    { IsInteger: true, Bits: 32 } => X86ArgumentClass.Long,
    { IsIeeeFloat: true, Bits: 32 } => X86ArgumentClass.Single,
    { IsIeeeFloat: true, Bits: 64 } => X86ArgumentClass.Double,
    _ => X86ArgumentClass.Other,
  };

  /// <summary>The register class of a definition's parameter, honouring O0282's private far pairs.</summary>
  public static X86ArgumentClass Classify(IrFunction function, int index)
    => function.HasPrivateFarParameter(index) ? X86ArgumentClass.FarPointer : Classify(function.Parameters[index].Type);

  /// <summary>
  /// Selects the register arguments of <paramref name="convention"/> for arguments of the given classes.
  /// A stack convention places nothing; a pb36 closure call places its leading environment pair in
  /// BX and CX. An argument whose class the convention has no modelled rule for is reported in <see cref="X86RegisterArgumentLayout.UnsupportedRegisterArgumentIndex"/>.
  /// </summary>
  public static X86RegisterArgumentLayout PlanRegisterArguments(IrCallConvention convention,
      IReadOnlyList<X86ArgumentClass> classes) {
    ArgumentNullException.ThrowIfNull(classes);
    return convention switch {
      IrCallConvention.Watcall => PlanWatcomArguments(classes, registerFloats: false),
      IrCallConvention.WatcallFpc => PlanWatcomArguments(classes, registerFloats: true),
      IrCallConvention.Fastcall => PlanWordFastcallArguments(classes),
      IrCallConvention.MsFastcall or IrCallConvention.BcFastcall => PlanVendorFastcallArguments(convention, classes),
      IrCallConvention.BasicClosure => PlanClosureEnvironmentArguments(classes),
      _ => new([], 0),
    };
  }

  /// <summary>
  /// A pb36 delegate call: the first two arguments are the environment's offset and segment, which
  /// travel in BX and CX by position, where a capturing lambda's prologue reads them; the rest are
  /// ordinary BASIC stack arguments. Each register argument must be one word, which the callers check
  /// against <see cref="WordsOf"/>.
  /// </summary>
  private static X86RegisterArgumentLayout PlanClosureEnvironmentArguments(IReadOnlyList<X86ArgumentClass> classes) {
    var count = Math.Min(_CLOSURE_ENV_REGISTERS.Count, classes.Count);
    return new([.. Enumerable.Range(0, count)
      .Select(index => new X86RegisterArgumentPlacement(index, new[] { _CLOSURE_ENV_REGISTERS[index] }))], count);
  }

  /// <summary>
  /// The repository's own FASTCALL: the first three arguments take AX, DX, BX by POSITION; every later
  /// argument is on the stack whatever its type. Each register argument must be one word, which the
  /// callers check against <see cref="WordsOf"/>. It predates the vendor identities below and is kept
  /// unchanged, because it is not either vendor's rule.
  /// </summary>
  private static X86RegisterArgumentLayout PlanWordFastcallArguments(IReadOnlyList<X86ArgumentClass> classes) {
    var count = Math.Min(_FASTCALL_REGISTERS.Count, classes.Count);
    return new([.. Enumerable.Range(0, count)
      .Select(index => new X86RegisterArgumentPlacement(index, new[] { _FASTCALL_REGISTERS[index] }))], count);
  }

  /// <summary>
  /// The 16-bit Microsoft and Borland <c>_fastcall</c> allocators. Each argument, left to right, takes
  /// the first free register of its class's candidate list, or goes on the stack when none is free -
  /// a later argument may still take a register (Microsoft: "Arguments are allocated to suitable
  /// registers if available, and are pushed onto the stack otherwise"). With three candidate
  /// registers at most three parameters travel in registers, which is Borland's stated maximum.
  ///
  /// <list type="table">
  ///   <item><term>char, int</term><description>AX, DX, BX (AL, DL, BL for a char): both vendors'
  ///     tables - Microsoft C/C++ 7.0 <c>clang.hlp</c> "__fastcall" and QuickC 2.5 <c>qc.hlp</c>
  ///     "_fastcall"; Borland C++ 3.1 User's Guide, Appendix A, Table A.2.</description></item>
  ///   <item><term>long</term><description>DX:AX only, and only when both are free (both tables).</description></item>
  ///   <item><term>near pointer</term><description>BX, AX, DX. Microsoft's table says so. Borland's
  ///     Table A.2 lists AX, DX, BX, but the same page warns "You should not assume that the
  ///     assignment of registers will reflect the ordering of the parameters", and the published
  ///     <c>bcc -S</c> capture of Borland C 3.1 (ali-mosavian/llrm issue 241, 17 signatures) observes
  ///     BX, AX, DX. The observed order is used; it is NOT yet confirmed against a Borland object
  ///     built here.</description></item>
  ///   <item><term>far pointer</term><description>Borland: on the stack (Table A.2). Microsoft:
  ///     version-dependent - C/C++ 7.0 pushes it, QuickC 2.5 passes it in ES:BX - so it declines
  ///     rather than guess which one a given object was built with.</description></item>
  ///   <item><term>float, double, struct</term><description>On the stack (both tables).</description></item>
  /// </list>
  /// </summary>
  private static X86RegisterArgumentLayout PlanVendorFastcallArguments(IrCallConvention convention,
      IReadOnlyList<X86ArgumentClass> classes) {
    var free = new HashSet<Reg> { Reg.AX, Reg.DX, Reg.BX };
    var placements = new List<X86RegisterArgumentPlacement>();
    int? firstStack = null;
    for (var i = 0; i < classes.Count; ++i) {
      Reg[]? selected = null;
      switch (classes[i]) {
        case X86ArgumentClass.Word:
          selected = FirstFree(free, Reg.AX, Reg.DX, Reg.BX);
          break;
        case X86ArgumentClass.NearPointer:
          selected = FirstFree(free, Reg.BX, Reg.AX, Reg.DX);
          break;
        case X86ArgumentClass.Long:
          if (free.Contains(Reg.AX) && free.Contains(Reg.DX))
            selected = [Reg.AX, Reg.DX];               // low word in AX, high word in DX
          break;
        case X86ArgumentClass.FarPointer when convention == IrCallConvention.MsFastcall:
        case X86ArgumentClass.Other:
          return new(placements, firstStack ?? i, i);
      }

      if (selected is null) {
        firstStack ??= i;
        continue;
      }
      free.ExceptWith(selected);
      placements.Add(new(i, selected));
    }
    return new(placements, firstStack ?? classes.Count);
  }

  /// <summary>The words a value of <paramref name="class"/> occupies, or null when it has no fixed width here.</summary>
  public static int? WordsOf(X86ArgumentClass @class) => @class switch {
    X86ArgumentClass.Word or X86ArgumentClass.NearPointer => 1,
    X86ArgumentClass.Long or X86ArgumentClass.FarPointer or X86ArgumentClass.Single => 2,
    X86ArgumentClass.Double => 4,
    _ => null,
  };

  private static Reg[]? FirstFree(HashSet<Reg> free, params Reg[] candidates)
    => candidates.Where(free.Contains).Select(register => new[] { register }).FirstOrDefault();

  /// <summary>
  /// Watcom's 16-bit register allocator over classes. Words and near pointers take one register;
  /// a <c>long</c> and a far pointer take DX:AX or CX:BX, the high word (a far pointer's segment) in
  /// DX or CX (Open Watcom C/C++ User's Guide, "Passing Arguments Using Register-Based Calling
  /// Conventions"). Floating-point arguments depend on how the object was compiled:
  /// <list type="bullet">
  ///   <item><c>-fpc</c> (<see cref="IrCallConvention.WatcallFpc"/>): a float is a 4-byte value and
  ///     takes a pair; a double takes AX, BX, CX, DX ("Calling Conventions for Non-80x87
  ///     Applications").</item>
  ///   <item><c>-fpi</c>/<c>-fpi87</c>, wcc's default (<see cref="IrCallConvention.Watcall"/>): "all
  ///     floating-point arguments are passed on the 80x86 stack", and every argument after one that
  ///     was assigned a stack position follows it there ("Calling Conventions for 80x87-based
  ///     Applications").</item>
  /// </list>
  /// </summary>
  private static X86RegisterArgumentLayout PlanWatcomArguments(IReadOnlyList<X86ArgumentClass> classes,
      bool registerFloats) {
    var words = new List<int?>(classes.Count);
    foreach (var @class in classes) {
      if (!registerFloats && @class is X86ArgumentClass.Single or X86ArgumentClass.Double)
        break;                                         // this argument, and so every later one, is on the stack
      words.Add(WordsOf(@class));
    }
    return PlanWatcallArguments(words);
  }

  /// <summary>
  /// Applies Watcom's documented 16-bit register allocator. One-word values take the first free
  /// register from AX,DX,BX,CX. Two-word values take DX:AX or CX:BX (high:low); they never take an
  /// arbitrary adjacent pair. Four-word values require the entire DX,CX,BX,AX quartet (low first).
  /// Once a value cannot use a legal register or group, it and every later
  /// argument use the stack. A null word count marks a shape whose register rule is not modelled.
  /// </summary>
  public static X86RegisterArgumentLayout PlanWatcallArguments(IReadOnlyList<int?> argumentWordCounts) {
    ArgumentNullException.ThrowIfNull(argumentWordCounts);

    var placements = new List<X86RegisterArgumentPlacement>();
    var available = new[] { true, true, true, true };
    for (var i = 0; i < argumentWordCounts.Count; ++i) {
      if (argumentWordCounts[i] is not { } wordCount)
        return new(placements, i, i);

      int[]? selected = null;
      if (wordCount == 1) {
        var register = Array.FindIndex(available, value => value);
        if (register >= 0)
          selected = [register];
      } else if (wordCount == 2) {
        if (available[0] && available[1])
          selected = [0, 1];
        else if (available[2] && available[3])
          selected = [2, 3];
      } else if (wordCount == 4) {
        if (available.All(value => value))
          selected = [1, 3, 2, 0]; // DX, CX, BX, AX: low to high per the typed Watcom fpc ABI
      } else
        return new(placements, i, i);

      if (selected is null)
        return new(placements, i);

      foreach (var register in selected)
        available[register] = false;
      placements.Add(new(i, selected.Select(index => _WATCALL_REGISTERS[index]).ToArray()));
    }

    return new(placements, argumentWordCounts.Count);
  }

  /// <summary>
  /// Derives the complete incoming stack layout of an IR function definition. This is deliberately
  /// definition-side: generated functions have no <c>ProcedureSymbol</c>, but their IR signature and
  /// <see cref="IrFunction.Convention"/> are sufficient for every ABI the routed backend supports. A
  /// register convention's leading word parameters get the negative offsets of the cells its prologue
  /// pushes them into (<see cref="X86DefinitionStackLayout.Spills"/>).
  /// </summary>
  public static bool TryDefinitionStackLayout(IrFunction function,
      out X86DefinitionStackLayout layout, out string? declineReason) {
    ArgumentNullException.ThrowIfNull(function);
    layout = default;
    declineReason = null;

    var abi = For(function.Convention);
    if (abi.Distance != X86CallDistance.Near) {
      declineReason = $"far definition ABI is not supported ({function.Convention})";
      return false;
    }
    var sizes = new int[function.PrivateAbiParameterCount];
    for (var i = 0; i < sizes.Length; ++i)
      if ((function.HasPrivateFarParameter(i) ? 4 : StackSlotSize(function.Parameters[i].Type)) is not { } size) {
        declineReason = $"parameter {i} has no routed x86-16 ABI slot ({function.Parameters[i].Type})";
        return false;
      } else
        sizes[i] = size;

    var registerLayout = PlanRegisterArguments(function.Convention,
      [.. Enumerable.Range(0, sizes.Length).Select(index => Classify(function, index))]);
    if (registerLayout.UnsupportedRegisterArgumentIndex is { } unsupported) {
      declineReason = $"register parameter {unsupported} has an unsupported {function.Convention} shape "
        + $"({function.Parameters[unsupported].Type})";
      return false;
    }

    // Register parameters are spilled below BP. Within a multiword value the high register is pushed
    // first, leaving its low word at the parameter's base offset in ordinary little-endian order.
    // The logical hidden result formal remains in SSA; the native ABI never loads it.
    var offsets = new int[function.Parameters.Count];
    var spillBytes = 0;
    var spills = new List<Reg>();
    foreach (var placement in registerLayout.RegisterArguments) {
      var index = placement.ArgumentIndex;
      if (sizes[index] != placement.WordRegisters.Count * 2) {
        declineReason = $"register parameter {index} is not one word ({function.Parameters[index].Type})";
        return false;
      }
      spillBytes += sizes[index];
      offsets[index] = -spillBytes;
      spills.AddRange(placement.WordRegisters.Reverse());
    }

    var offset = 4;
    var stack = registerLayout.StackArguments(sizes.Length);
    IEnumerable<int> order = abi.StackArgumentOrder == X86StackArgumentOrder.RightToLeft ? stack : stack.Reverse();
    foreach (var index in order) {
      offsets[index] = offset;
      offset += sizes[index];
    }

    layout = new X86DefinitionStackLayout(offsets, offset - 4, spills);
    return true;
  }

  internal static int? WatcallWordCount(IrFunction function, int index)
    => function.HasPrivateFarParameter(index) ? 2 : WatcallWordCount(function.Parameters[index].Type);

  /// <summary>Word count for a typed register value; IEEE reals use the private raw-word channel.</summary>
  internal static int? WatcallWordCount(IrType type) => type switch {
    { IsInteger: true, Bits: 8 or 16 } => 1,
    { IsPointer: true, AddressSpace: 0 } => 1,
    { IsInteger: true, Bits: 32 } or { IsIeeeFloat: true, Bits: 32 } => 2,
    { IsIeeeFloat: true, Bits: 64 } => 4,
    _ => null,
  };

  /// <summary>Bytes one IR argument occupies in the routed 16-bit stack ABI, or null when unsupported.</summary>
  private static int? StackSlotSize(IrType type) => type switch {
    { IsPointer: true, AddressSpace: 0 } => 2,
    { IsInteger: true, Bits: 16 } => 2,
    { IsInteger: true, Bits: 32 } => 4,
    { IsIeeeFloat: true, Bits: 32 } => 4,
    { IsIeeeFloat: true, Bits: 64 } => 8,
    // a BYVAL EXT: ten bytes, as a source frame lays it out (ParamSlotSize) and a call pushes it
    // (TryStageFloatCallArgument) - a rewritten signature keeping one declined without it (#952)
    { IsIeeeFloat: true, Bits: 80 } => 10,
    { IsInteger: true, Bits: 64 } => 8,
    _ => null,
  };
}
