namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// O0287: materializes a bounded, non-escaping dynamic-string temporary as raw bytes in the
/// function's stack frame instead of allocating it in the DOS string heap.
///
/// <para>
/// A DOS dynamic string is a HANDLE into the runtime descriptor table, not a pointer to its bytes.
/// Consequently an <see cref="IrAlloca"/> can never replace an arbitrary string value. This pass
/// only crosses that representation boundary when the complete value is compiler-controlled: an
/// exact-size producer tree or a bounded numeric value whose final users are raw-byte consumers. The producer calls then
/// disappear together and the consumer receives the exact bytes rather than a fabricated handle.
/// </para>
///
/// <para>
/// The escape proof is deliberately structural while O0260's shared escape analysis remains
/// pending. In the exact-size path every producer must have exactly one user and be in the consumer's
/// basic block, and the root must be consumed by one of the approved PRINT entries. A store, return,
/// phi, BYREF pass, unknown call, second read, or any handle-visible use therefore makes the
/// candidate fail closed in that path. The numeric path additionally permits private copies.
/// </para>
///
/// <para>
/// The first slice handles the bounded builders whose exact byte count is already explicit in IR:
/// <c>CHR$</c>, pooled literals, pairwise concatenation, O0352 literal append, and O0024 multi-concat.
/// Stack objects are capped at 64 bytes on the 16-bit target. Signed numeric <c>STR$</c> also
/// supports private SSA lifetimes through branches and loops with proven PRINT/free ownership. Other dynamic
/// lengths and handle-visible string variables remain heap handles.
/// </para>
///
/// <para>
/// For exact-size trees, the vintage raw-print ABI takes a DS-relative byte address while frame storage is SS-relative.
/// The finished stack object is therefore copied to one compiler-owned 64-byte DS staging buffer
/// immediately before <c>rt_print_str</c>/<c>rt_fprint_str</c>. The staging copy is representation
/// plumbing only: no string descriptor, heap block, allocation, or free is created.
/// </para>
/// </summary>
public static class StringStackPromotion {

  /// <summary>
  /// Deliberately small for the 16-bit target. O0287 is about moving tiny temporaries out of the
  /// compacting string heap, not about turning the stack into a second variable-size heap.
  /// </summary>
  public const int MaxStackBytes = 64;

  // Signed INTEGER/LONG formatting has a variable length but a fixed upper bound.
  private const int _NUMBER_BYTES = 12;
  private const string _CHR = "rt_str_chr";
  private const string _CONST = "rt_str_const";
  private const string _CONCAT = "rt_str_concat";
  private const string _CONCAT_N = "rt_str_concat_n";
  private const string _APPEND_LIT = "rt_str_append_lit";
  private const string _PRINT_VAR = "rt_print_strvar";
  private const string _FPRINT_VAR = "rt_fprint_strvar";
  private const string _PRINT_RAW = "rt_print_str";
  private const string _FPRINT_RAW = "rt_fprint_str";
  private const string _MEMCPY = "llvm.memcpy.p0.p0.i32";
  private const string _STAGING = ".o0287.printbuf";

  private abstract record Piece(int Length);
  private sealed record LiteralPiece(IrValue Bytes, int Count) : Piece(Count);
  private sealed record BytePiece(IrValue Value) : Piece(1);

  /// <summary>Promotes all qualifying string-temporary roots in <paramref name="module"/>.</summary>
  public static int Run(IrModule module) => Run(module, allowNumeric: true);

  /// <summary>Promotes qualifying roots; enable the numeric path only for the DOS runtime.</summary>
  public static int Run(IrModule module, bool allowNumeric) {
    ArgumentNullException.ThrowIfNull(module);

    var changed = 0;
    foreach (var function in module.Functions.ToList()) {
      if (function.IsDeclaration || function.HasErrorHandler || function.HasInlineAsm)
        continue;

      foreach (var consumer in function.AllInstructions.OfType<IrCall>().ToList())
        if ((allowNumeric && TryPromoteNumeric(module, function, consumer)) || TryPromote(module, function, consumer))
          ++changed;
    }
    return changed;
  }

  private static bool TryPromoteNumeric(IrModule module, IrFunction function, IrCall producer) {
    if (producer.Parent is not { } block
        || producer.Callee is not IrFunction { IsDeclaration: true } callee
        || callee.Name is not ("rt_str_from_i16" or "rt_str_from_i32")
        || !producer.Type.IsPointer || producer.ArgCount != 1 || function.Entry is not { } entry)
      return false;
    var argument = producer.GetOperand(1);
    var narrow = callee.Name == "rt_str_from_i16";
    if (!argument.Type.SameStorage(narrow ? IrType.I16 : IrType.I32))
      return false;

    var reads = new List<IrCall>();
    var copies = new List<IrCall>();
    var frees = new List<IrCall>();
    var releases = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    foreach (var user in producer.Users) {
      if (user is not IrCall call || call.Parent?.Parent != function)
        return false;
      if (IsPrintOf(call, producer)) {
        reads.Add(call);
        releases.Add(call);
      } else if (call.Callee is IrFunction { Name: "rt_str_dup", IsDeclaration: true } && call.ArgCount == 1
          && ReferenceEquals(call.GetOperand(1), producer) && call.Users.Count == 1
          && call.Users[0] is IrCall read && ReferenceEquals(read.Parent, call.Parent) && IsPrintOf(read, call)) {
        copies.Add(call);
        reads.Add(read);
      } else if (call.Callee is IrFunction { Name: "rt_str_free", IsDeclaration: true } && call.ArgCount == 1
          && ReferenceEquals(call.GetOperand(1), producer) && call.Users.Count == 0) {
        frees.Add(call);
        releases.Add(call);
      } else {
        return false;
      }
    }

    var uses = new HashSet<IrInstruction>(reads, ReferenceEqualityComparer.Instance);
    uses.UnionWith(copies);
    uses.UnionWith(frees);
    if (reads.Count == 0 || releases.Count == 0 || !ProveLifetime(entry, producer, uses, releases))
      return false;

    var at = 0;
    while (at < entry.Instructions.Count && entry.Instructions[at] is IrAlloca)
      ++at;
    var frame = entry.InsertAt(at, new IrAlloca(IrType.I8) { Count = _NUMBER_BYTES });
    var number = narrow ? block.InsertBefore(new IrCast(IrCastOp.SExt, argument, IrType.I32), producer) : argument;
    var format = Declare(module, "rt_str_i32_frame", IrType.I16, IrType.I32, IrType.Ptr);
    var length = block.InsertBefore(new IrCall(IrType.I16, format, [number, frame]), producer);
    foreach (var read in reads)
      ReplaceNumericPrint(module, read.Parent!, read, frame, length);

    foreach (var copy in copies)
      copy.EraseFromParent();
    foreach (var free in frees)
      free.EraseFromParent();
    producer.EraseFromParent();
    return true;
  }

  /// <summary>
  /// Checks the complete ownership lifetime using two states per reachable block. Re-entering the
  /// producer while live would overwrite an earlier allocation; a read or release while dead would
  /// observe the wrong instance. Loops which only borrow the live owner are harmless.
  /// </summary>
  private static bool ProveLifetime(IrBasicBlock entry, IrCall producer,
      HashSet<IrInstruction> uses, HashSet<IrInstruction> releases) {
    var pending = new Queue<(IrBasicBlock Block, bool IsLive)>();
    var visited = new HashSet<(IrBasicBlock Block, bool IsLive)>();
    var observed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
    pending.Enqueue((entry, false));
    var sawProducer = false;
    while (pending.TryDequeue(out var state)) {
      if (!visited.Add(state))
        continue;
      var isLive = state.IsLive;
      foreach (var instruction in state.Block.Instructions) {
        if (ReferenceEquals(instruction, producer)) {
          if (isLive)
            return false;
          isLive = true;
          sawProducer = true;
        } else if (uses.Contains(instruction)) {
          if (!isLive)
            return false;
          observed.Add(instruction);
          if (releases.Contains(instruction))
            isLive = false;
        }
      }
      var successors = state.Block.Successors.ToList();
      if (successors.Count == 0 && isLive)
        return false;
      foreach (var successor in successors)
        pending.Enqueue((successor, isLive));
    }
    // Do not rewrite an unreachable user whose lifetime was never checked.
    return sawProducer && observed.SetEquals(uses);
  }

  private static bool IsPrintOf(IrCall call, IrValue value)
    => call.Callee is IrFunction { IsDeclaration: true } callee && call.Users.Count == 0
       && ((callee.Name == _PRINT_VAR && call.ArgCount == 1 && ReferenceEquals(call.GetOperand(1), value))
           || (callee.Name == _FPRINT_VAR && call.ArgCount == 2 && ReferenceEquals(call.GetOperand(2), value)
               && !ReferenceEquals(call.GetOperand(1), value)));

  private static void ReplaceNumericPrint(IrModule module, IrBasicBlock block, IrCall read,
      IrValue frame, IrValue length) {
    var file = ((IrFunction)read.Callee).Name == _FPRINT_VAR;
    var raw = file
      ? Declare(module, "rt_fprint_frame_str", IrType.Void, IrType.I32, IrType.Ptr, IrType.I16)
      : Declare(module, "rt_print_frame_str", IrType.Void, IrType.Ptr, IrType.I16);
    IrValue[] arguments = file ? [read.GetOperand(1), frame, length] : [frame, length];
    block.InsertBefore(new IrCall(IrType.Void, raw, arguments), read);
    read.EraseFromParent();
  }

  private static bool TryPromote(IrModule module, IrFunction function, IrCall consumer) {
    if (consumer.Parent is not { } block || consumer.Callee is not IrFunction callee)
      return false;

    var file = callee.Name == _FPRINT_VAR;
    if ((!file || consumer.ArgCount != 2) && (file || callee.Name != _PRINT_VAR || consumer.ArgCount != 1))
      return false;

    var root = consumer.GetOperand(file ? 2 : 1);
    if (root is not IrCall || root.Users.Count != 1)
      return false;

    var pieces = new List<Piece>();
    var producers = new List<IrCall>();
    var seen = new HashSet<IrCall>(ReferenceEqualityComparer.Instance);
    var length = 0;
    if (!Describe(root, block, pieces, producers, seen, ref length) || length is <= 0 or > MaxStackBytes)
      return false;

    var entry = function.Entry;
    if (entry is null)
      return false;

    // Keep static allocas together at the head of the entry block. The frame owns this storage for
    // exactly the function lifetime; no explicit free exists or is required.
    var insertAt = 0;
    while (insertAt < entry.Instructions.Count && entry.Instructions[insertAt] is IrAlloca)
      ++insertAt;
    var buffer = entry.InsertAt(insertAt, new IrAlloca(IrType.I8) { Count = length });

    var memcpy = Declare(module, _MEMCPY, IrType.Void,
      IrType.Ptr, IrType.Ptr, IrType.I32, IrType.I1);
    var cursor = 0;
    foreach (var piece in pieces) {
      IrValue destination = cursor == 0
        ? buffer
        : block.InsertBefore(new IrGep(buffer, IrBuilder.ConstI32(cursor)), consumer);
      switch (piece) {
        case LiteralPiece literal:
          block.InsertBefore(new IrCall(IrType.Void, memcpy,
            [destination, literal.Bytes, IrBuilder.ConstI32(literal.Count), IrBuilder.ConstBool(false)]), consumer);
          break;
        case BytePiece one:
          var value = one.Value.Type.SameStorage(IrType.I8)
            ? one.Value
            : block.InsertBefore(new IrCast(IrCastOp.Trunc, one.Value, IrType.I8), consumer);
          block.InsertBefore(new IrStore(value, destination), consumer);
          break;
      }
      cursor += piece.Length;
    }

    // The x86-16 raw print ABI names a literal-style DS offset rather than a general segmented
    // pointer. Bridge SS->DS here with the existing target-aware memcpy; C/LLVM see the same ordinary
    // byte copy. Nothing can observe the staging buffer between this copy and the print call.
    var staging = StagingBuffer(module);
    block.InsertBefore(new IrCall(IrType.Void, memcpy,
      [staging, buffer, IrBuilder.ConstI32(length), IrBuilder.ConstBool(false)]), consumer);

    IrFunction raw;
    IrCall replacement;
    if (file) {
      raw = Declare(module, _FPRINT_RAW, IrType.Void, IrType.I32, IrType.Ptr, IrType.I32);
      replacement = new IrCall(IrType.Void, raw,
        [consumer.GetOperand(1), staging, IrBuilder.ConstI32(length)]);
    } else {
      raw = Declare(module, _PRINT_RAW, IrType.Void, IrType.Ptr, IrType.I32);
      replacement = new IrCall(IrType.Void, raw, [staging, IrBuilder.ConstI32(length)]);
    }
    block.InsertBefore(replacement, consumer);
    consumer.EraseFromParent();

    // Children were recorded before parents. Erasing from the root down first drops each child's
    // final use before that child is removed, leaving no stale users behind.
    for (var i = producers.Count - 1; i >= 0; --i)
      producers[i].EraseFromParent();
    return true;
  }

  private static bool Describe(IrValue value, IrBasicBlock consumerBlock, List<Piece> pieces,
      List<IrCall> producers, HashSet<IrCall> seen, ref int total) {
    if (value is not IrCall { Callee: IrFunction callee } call
        || !ReferenceEquals(call.Parent, consumerBlock)
        || call.Users.Count != 1
        || !seen.Add(call))
      return false;

    // A local function cannot capture a ref parameter, so the running total is threaded through
    // explicitly rather than closed over.
    static bool AddLength(int count, ref int total) {
      if (count < 0 || total > MaxStackBytes - count)
        return false;
      total += count;
      return true;
    }

    switch (callee.Name) {
      case _CHR when call.ArgCount == 1:
        if (!AddLength(1, ref total))
          return false;
        pieces.Add(new BytePiece(call.GetOperand(1)));
        break;

      case _CONST when call.ArgCount == 2:
        if (!Literal(call.GetOperand(1), call.GetOperand(2), out var bytes, out var length)
            || !AddLength(length, ref total))
          return false;
        if (length > 0)
          pieces.Add(new LiteralPiece(bytes, length));
        break;

      case _CONCAT when call.ArgCount == 2:
        if (!Describe(call.GetOperand(1), consumerBlock, pieces, producers, seen, ref total)
            || !Describe(call.GetOperand(2), consumerBlock, pieces, producers, seen, ref total))
          return false;
        break;

      case _APPEND_LIT when call.ArgCount == 3:
        if (!Describe(call.GetOperand(1), consumerBlock, pieces, producers, seen, ref total)
            || !Literal(call.GetOperand(2), call.GetOperand(3), out var appendedBytes, out var appendedLength)
            || !AddLength(appendedLength, ref total))
          return false;
        if (appendedLength > 0)
          pieces.Add(new LiteralPiece(appendedBytes, appendedLength));
        break;

      case _CONCAT_N when call.ArgCount >= 2:
        if (call.GetOperand(1) is not IrConstantInt count
            || count.Value < 2
            || count.Value != call.ArgCount - 1)
          return false;
        for (var i = 0; i < count.Value; ++i)
          if (!Describe(call.GetOperand(i + 2), consumerBlock, pieces, producers, seen, ref total))
            return false;
        break;

      default:
        return false;
    }

    producers.Add(call);
    return true;
  }

  private static bool Literal(IrValue source, IrValue countValue, out IrValue bytes, out int count) {
    bytes = source;
    count = 0;
    if (source is not IrGlobalVariable { Bytes: { } literal }
        || countValue is not IrConstantInt length
        || length.Value < 0
        || length.Value > literal.Length
        || length.Value > int.MaxValue)
      return false;
    count = (int)length.Value;
    return true;
  }

  private static IrGlobalVariable StagingBuffer(IrModule module)
    => module.FindGlobal(_STAGING)
       ?? module.AddGlobal(new IrGlobalVariable(_STAGING, IrType.I8) { Count = MaxStackBytes });

  private static IrFunction Declare(IrModule module, string name, IrType returnType, params IrType[] parameters)
    => module.FindFunction(name)
       ?? module.AddFunction(new IrFunction(name, returnType,
         parameters.Select((type, index) => new IrArgument(type, index))));
}
