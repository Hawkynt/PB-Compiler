using PowerBasic.Compiler.Ir.Analysis;
using System.Text;

namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Answers at compile time the string operations whose operands are literals, drops the ones whose
/// result is the empty string however the argument turns out, and cancels lossless representation
/// round trips whose runtime handles are private to the pair.
///
/// <para>
/// This is the IR half of four of the direct emitter's string folds - pb36 O0177 (a concatenation of
/// literals is one pooled literal), the literal side of O0299 (a comparison between two literals is a
/// number) and O0266 (a zero-length substring is the empty string). O0300 lives here too: UCASE$/LCASE$
/// of a compile-time-proven 7-bit literal becomes a mapped literal, while a module carrying the explicit
/// <c>$OPTION ASCII</c> contract redirects a dynamic call to the ASCII-specialized runtime entry.
/// None of these folds is available to the ordinary constant folders here: a PB string is a runtime
/// HANDLE, so every one of these is spelled as a call, and <see cref="Sccp"/> and
/// <see cref="InstCombine"/> reason about values rather than about what a particular runtime routine
/// means.
/// number), O0266 (a zero-length substring is the empty string), and the lossless integer half of
/// O0301 (<c>VAL(STR$(n))</c> keeps <c>n</c> numeric). None of them is available to the ordinary
/// constant folders here: a PB string is a runtime HANDLE, so every one of these is spelled as a
/// call, and <see cref="Sccp"/> and <see cref="InstCombine"/> reason about values rather than about
/// what a particular runtime routine means.
/// </para>
///
/// <para>
/// What makes the folds legal is the ownership rule the lowering states: a runtime entry CONSUMES its
/// handle arguments. Folding a call therefore has to account for the handles it was going to eat.
/// Where both operands are literals that is free - the literal's own producing call goes with it, so
/// no handle is ever made - and where an argument is a value from somewhere else the fold RELEASES
/// it, either by cancelling the borrow it came from or by freeing it where the call stood. The O0301
/// integer round trip is the same ownership argument in miniature: the formatter result must have one
/// reader, so removing formatter and parser means the temporary handle never exists at all.
/// Getting this wrong does not read as a leak in a small program; it reads as OUT OF STRING SPACE two
/// thousand assignments later, which is the failure mode <c>STRHEAP.BAS</c> exists to catch.
/// </para>
///
/// <para>
/// What it deliberately does not do:
/// </para>
/// <list type="bullet">
///   <item>fold a literal producer with more than one reader. The result is consumed by whoever
///   takes it, so a second reader is a second handle, and one call cannot make two;</item>
///   <item>infer that an arbitrary dynamic string is ASCII. Without <see cref="IrModule.AsciiOnly"/>,
///   O0300 only acts when every input byte is present in the IR and proven below 128. The module flag
///   is an explicit source contract, never a conclusion drawn from the dialect or from nearby data;</item>
///   <item>fold a literal or formatter producer with more than one reader. The result is consumed by
///   whoever takes it, so a second reader is a second handle, and one call cannot make two;</item>
///   <item>fold <c>VAL(STR$(x))</c> for floating-point <c>x</c>. STR$ selects a dialect-dependent
///   printable precision there, so text can discard bits before VAL sees it;</item>
///   <item>fold <c>STR$(VAL(s$))</c>. Formatting normalizes the spelling, so that direction is not an
///   identity even when the numeric value survives;</item>
///   <item>fold an ORDERING comparison against an equality entry or the reverse - the two routines
///   answer differently and this pass folds each by its own rule;</item>
///   <item>touch a function with an armed error handler or inline assembly, for the reason the pass
///   manager already declines those wholesale.</item>
/// </list>
/// </summary>
public static class StringConstantFold {

  private const string _CONST = "rt_str_const";
  private const string _CONCAT = "rt_str_concat";
  private const string _COMPARE = "rt_str_compare";
  private const string _COMPARE_EQ = "rt_str_compare_eq";
  private const string _UCASE = "rt_str_ucase";
  private const string _LCASE = "rt_str_lcase";
  private const string _UCASE_ASCII = "rt_str_ucase_ascii";
  private const string _LCASE_ASCII = "rt_str_lcase_ascii";
  private const string _DUP = "rt_str_dup";
  private const string _FREE = "rt_str_free";
  private const string _VAL = "rt_str_val";
  private const string _ASC = "rt_str_asc";
  private const string _CHR = "rt_str_chr";
  private const string _ASCIIZ_LOAD = "rt_asciiz_load";
  private const string _ASCIIZ_STORE = "rt_asciiz_store";
  private const string _ASCIIZ_LEN = "rt_asciiz_len";
  private const string _LEN = "rt_str_len";
  private const string _LEN_BORROW = "rt_str_len_borrow";

  /// <summary>Folds what it can across the module; the number of calls folded away or specialized.</summary>
  public static int Run(IrModule module) {
    ArgumentNullException.ThrowIfNull(module);
    // O0303 shares this late module phase because it also materializes pooled literal bytes after the
    // function pipeline has exposed every formatted field whose scaled value is constant.
    var folded = FormattedPrintSpecialization.Run(module);
    // The function pipeline owns the analysis cache. Invalidate between literal rewrites and
    // fact queries, and again after fact rewrites: both can change ownership and reaching memory.
    var pipeline = new IrFunctionPassPipeline()
      .Add("strfold-literals", (function, _) => Result(FoldOnce(module, function)))
      .Add("strfold-facts", (function, analyses) => Result(FoldFactObservations(module, function, analyses)));
    foreach (var function in module.Functions.ToList())
      if (!function.IsDeclaration)
        folded += pipeline.RunToFixpoint(function, maxIterations: 8);
    return folded;
  }

  private static IrPassResult Result(int changes)
    => changes == 0 ? IrPassResult.Unchanged : IrPassResult.Changed(changes);

  /// <summary>Spend the shared domain after the existing cheaper literal and ownership rewrites.</summary>
  private static int FoldFactObservations(IrModule module, IrFunction function, IrAnalysisManager analyses) {
    var candidates = function.AllInstructions.OfType<IrCall>().Where(static call =>
      call.Callee is IrFunction { IsDeclaration: true, Name: "rt_str_len" or "rt_str_len_borrow"
        or "rt_str_asc" or "rt_str_left" or "rt_str_right" or "rt_str_mid" or "rt_str_mid2"
        or "rt_str_compare" or "rt_str_compare_eq" or "rt_str_instr" or "rt_str_instr_start" }).ToList();
    if (candidates.Count == 0)
      return 0;
    var facts = analyses.Get(IrAnalyses.Strings);
    var scalar = new List<(IrCall Call, long Value, int[] Consumed)>();
    var slices = new List<(IrCall Call, string Bytes)>();
    foreach (var call in candidates) {
      if (call.Callee is not IrFunction callee || call.ArgCount == 0)
        continue;
      if (callee.Name is "rt_str_left" or "rt_str_right" or "rt_str_mid" or "rt_str_mid2") {
        if (call.GetOperand(1) is IrNullPtr || call.GetOperand(1).Users.Count == 1)
          if (facts.For(call).ExactBytes is { } bytes)
            slices.Add((call, bytes));
        continue;
      }
      if (!call.Type.IsInteger || FactAnswer(call, callee.Name, facts) is not { } answer
          || !ValueRange.OfType(call.Type).Contains(answer.Value))
        continue;
      scalar.Add((call, answer.Value, answer.Consumed));
    }
    foreach (var (call, value, consumed) in scalar) {
      foreach (var operand in consumed)
        ConsumeKnownHandle(module, call, operand);
      call.ReplaceAllUsesWith(new IrConstantInt(call.Type, value));
      call.EraseFromParent();
    }
    foreach (var (call, bytes) in slices)
      FoldKnownSlice(module, call, bytes);
    return scalar.Count + slices.Count;
  }

  private static (long Value, int[] Consumed)? FactAnswer(
      IrCall call, string name, IrStringFactAnalysis facts) {
    if (call.ArgCount == 1 && name is "rt_str_asc" or "rt_str_len" or "rt_str_len_borrow") {
      var handle = facts.At(call.GetOperand(1), call);
      long? value = name == "rt_str_asc" ? handle.KnownByteAt(0) : handle.ExactLength;
      // ASC("") differs between runtime targets; without a known first byte do not fold it.
      return value is >= 0 and <= short.MaxValue
        ? (value.Value, name == "rt_str_len_borrow" ? [] : [1]) : null;
    }
    if (call.ArgCount == 2 && name is "rt_str_compare" or "rt_str_compare_eq") {
      var left = facts.At(call.GetOperand(1), call);
      var right = facts.At(call.GetOperand(2), call);
      return CompareFacts(left, right, name == "rt_str_compare_eq") is { } result ? (result, [1, 2]) : null;
    }
    var start = name switch {
      "rt_str_instr" when call.ArgCount == 2 => 1,
      "rt_str_instr_start" when call.ArgCount == 3
        && call.GetOperand(1) is IrConstantInt { Value: >= short.MinValue and <= short.MaxValue } index
        => Math.Max(1, (int)index.Value),
      _ => 0,
    };
    if (start == 0)
      return null;
    var hay = call.ArgCount - 1;
    return SearchFacts(facts.At(call.GetOperand(hay), call), facts.At(call.GetOperand(hay + 1), call), start)
      is { } found ? (found, [hay, hay + 1]) : null;
  }

  private static int? CompareFacts(IrStringFacts left, IrStringFacts right, bool equalityOnly) {
    var count = Math.Min(left.KnownPrefix.Length, right.KnownPrefix.Length);
    var order = left.KnownPrefix.AsSpan(0, count).SequenceCompareTo(right.KnownPrefix.AsSpan(0, count));
    if (order != 0)
      return equalityOnly ? 1 : Math.Sign(order);
    if (equalityOnly && (left.Length.Hi < right.Length.Lo || right.Length.Hi < left.Length.Lo))
      return 1;
    if (left.ExactLength == count && right.ExactLength == count)
      return 0;
    if (left.ExactLength == count && right.Length.Lo > count)
      return equalityOnly ? 1 : -1;
    if (right.ExactLength == count && left.Length.Lo > count)
      return 1;
    return null;
  }

  private static int? SearchFacts(IrStringFacts haystack, IrStringFacts needle, int start) {
    // Empty needles have target-dependent semantics. A nonempty match wholly inside the known
    // prefix proves the first match as well: every earlier candidate fits within that prefix.
    if (needle.ExactBytes is not { Length: > 0 } bytes)
      return null;
    var offset = start - 1;
    if (offset > haystack.Length.Hi - bytes.Length)
      return 0;
    if (offset <= haystack.KnownPrefix.Length) {
      var found = haystack.KnownPrefix.IndexOf(bytes, offset, StringComparison.Ordinal);
      if (found >= 0)
        return found + 1;
    }
    return haystack.ExactBytes is not null ? 0 : null;
  }

  private static void ConsumeKnownHandle(IrModule module, IrCall call, int operand = 1) {
    var handle = call.GetOperand(operand);
    // Keep the producer, including allocation/error effects, and free at the original observation.
    if (handle is not IrNullPtr)
      call.Parent!.InsertBefore(new IrCall(IrType.Void, FreeEntry(module), [handle]), call);
  }

  private static void FoldKnownSlice(IrModule module, IrCall call, string bytes) {
    IrValue replacement = new IrNullPtr();
    if (bytes.Length != 0) {
      var literal = module.FindFunction(_CONST) ?? module.AddFunction(new IrFunction(_CONST, IrType.Ptr,
        [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
      replacement = call.Parent!.InsertBefore(new IrCall(IrType.Ptr, literal,
        [module.AddStringConstant(Encoding.Latin1.GetBytes(bytes)), new IrConstantInt(IrType.I32, bytes.Length)]), call);
    }
    ConsumeKnownHandle(module, call);
    call.ReplaceAllUsesWith(replacement);
    call.EraseFromParent();
  }

  private static int FoldOnce(IrModule module, IrFunction function) {
    var folded = 0;
    foreach (var call in function.AllInstructions.OfType<IrCall>().ToList()) {
      if (call.Parent is null || call.Callee is not IrFunction callee)
        continue;
      switch (callee.Name) {
        case _UCASE or _LCASE when call.ArgCount == 1: {
          var toUpper = callee.Name == _UCASE;
          if (FoldAsciiCase(module, call, toUpper)) {
            ++folded;
            continue;
          }
          if (module.AsciiOnly) {
            call.SetOperand(0, AsciiCaseEntry(module, toUpper));
            ++folded;
          }
          continue;
        }
        case _CONCAT when call.ArgCount == 2:
          folded += FoldConcat(module, call) || FoldEmptyOperand(call) ? 1 : 0;
          continue;
        // O0178/O0266: SPACE$(0) and STRING$(0, c) are the empty string - only a literal 0, since a
        // negative count is error 5 and has to stay a call that raises it
        case "rt_str_space" when call.ArgCount == 1 && call.GetOperand(1) is IrConstantInt { Value: 0 }:
        case "rt_str_string" when call.ArgCount == 2 && call.GetOperand(1) is IrConstantInt { Value: 0 }:
          call.ReplaceAllUsesWith(new IrNullPtr());
          call.EraseFromParent();
          ++folded;
          continue;
        case _COMPARE or _COMPARE_EQ when call.ArgCount == 2:
          folded += FoldCompare(call, callee.Name == _COMPARE_EQ) ? 1 : 0;
          continue;
        case _ASC when call.ArgCount == 1:
          folded += FoldCharacterCode(call) ? 1 : 0;
          continue;
        case _CHR when call.ArgCount == 1:
          folded += FoldCharacterLiteral(module, call) ? 1 : 0;
          continue;
        case _ASCIIZ_STORE when call.ArgCount == 3:
          folded += FoldAsciizSelfCopy(module, call) ? 1 : 0;
          continue;
        case _VAL when call.ArgCount == 1:
          folded += FoldIntegerTextRoundTrip(call) ? 1 : 0;
          continue;
        case "rt_str_left" or "rt_str_right" when call.ArgCount == 2:
          folded += FoldEmptySubstring(module, call, call.GetOperand(2)) ? 1 : 0;
          continue;
        case "rt_str_mid" when call.ArgCount == 3:
          folded += FoldEmptySubstring(module, call, call.GetOperand(3)) ? 1 : 0;
          continue;
        case "rt_str_mid2" when call.ArgCount == 2:
          folded += FoldPastEndSubstring(module, function, call) ? 1 : 0;
          continue;
        case _LEN when call.ArgCount == 1:
          folded += FoldAsciizLength(module, call) || FoldLength(module, call) ? 1 : 0;
          continue;
        case _LEN_BORROW when call.ArgCount == 1:
          folded += FoldBorrowedLength(call) ? 1 : 0;
          continue;
        case _FREE when call.ArgCount == 1 && call.GetOperand(1) is IrNullPtr:
          call.EraseFromParent();      // releasing the empty string releases nothing
          ++folded;
          continue;
      }
    }
    return folded;
  }

  /// <summary>
  /// O0300's strongest case: maps UCASE$/LCASE$ at compile time when the operand's entire byte vector
  /// is known to be 7-bit ASCII. ASCII fixes the case pairs at A-Z/a-z with a 0x20 delta; bytes outside
  /// those two ranges are unchanged. A high-bit byte refuses the fold instead of treating an unproved
  /// value as ASCII. The literal producer has exactly one user (enforced by
  /// <see cref="LiteralOperand"/>), so replacing both calls with one newly interned literal preserves
  /// the consuming-handle contract.
  /// </summary>
  private static bool FoldAsciiCase(IrModule module, IrCall call, bool toUpper) {
    if (LiteralOperand(call, 1) is not { } literal || literal.Bytes.Any(static b => b >= 0x80))
      return false;

    var bytes = literal.Bytes.ToArray();
    for (var i = 0; i < bytes.Length; ++i) {
      var value = bytes[i];
      if (toUpper && value is >= (byte)'a' and <= (byte)'z')
        bytes[i] = (byte)(value - ('a' - 'A'));
      else if (!toUpper && value is >= (byte)'A' and <= (byte)'Z')
        bytes[i] = (byte)(value + ('a' - 'A'));
    }

    var mapped = new IrCall(IrType.Ptr, literal.Call.Callee,
      [module.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length)]);
    call.Parent!.InsertBefore(mapped, call);
    call.ReplaceAllUsesWith(mapped);
    call.EraseFromParent();
    literal.Call.EraseFromParent();
    return true;
  }

  /// <summary>
  /// Declares the ASCII-only consuming case routine selected by the module contract. Keeping a
  /// distinct runtime symbol rather than changing the meaning of <c>rt_str_ucase</c>/<c>rt_str_lcase</c>
  /// preserves the ordinary ABI for modules that made no promise and lets runtime trimming keep the
  /// SWAR implementation out of such images entirely.
  /// </summary>
  private static IrFunction AsciiCaseEntry(IrModule module, bool toUpper) {
    var name = toUpper ? _UCASE_ASCII : _LCASE_ASCII;
    return module.FindFunction(name)
      ?? module.AddFunction(new IrFunction(name, IrType.Ptr, [new IrArgument(IrType.Ptr, 0)]));
  }

  /// <summary>A concatenation of two literals becomes the one literal it spells.</summary>
  private static bool FoldConcat(IrModule module, IrCall call) {
    if (LiteralOperand(call, 1) is not { } left || LiteralOperand(call, 2) is not { } right
        || left.Bytes.Length + right.Bytes.Length > module.StringLengthLimit)
      return false;                   // a join past the limit is error 15 at run time: keep it there

    var bytes = new byte[left.Bytes.Length + right.Bytes.Length];
    left.Bytes.CopyTo(bytes, 0);
    right.Bytes.CopyTo(bytes, left.Bytes.Length);
    var producer = left.Call.Callee;
    var joined = new IrCall(IrType.Ptr, producer,
      [module.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length)]);
    call.Parent!.InsertBefore(joined, call);
    call.ReplaceAllUsesWith(joined);
    call.EraseFromParent();
    left.Call.EraseFromParent();      // neither literal is ever made: the joined one replaces both
    right.Call.EraseFromParent();
    return true;
  }

  /// <summary>
  /// O0178: <c>x + ""</c> and <c>"" + x</c> are <c>x</c>. The concatenation consumes both handles, so
  /// <c>x</c> - read by nothing else - passes straight through as the result, and the empty literal
  /// is never made.
  /// </summary>
  private static bool FoldEmptyOperand(IrCall call) {
    for (var side = 1; side <= 2; ++side) {
      var empty = call.GetOperand(side);
      var other = call.GetOperand(3 - side);
      var literal = LiteralOperand(call, side);
      if (!(empty is IrNullPtr || literal is { Bytes.Length: 0 }) || other.Users.Count != 1)
        continue;
      call.ReplaceAllUsesWith(other);
      call.EraseFromParent();
      literal?.Call.EraseFromParent();
      return true;
    }
    return false;
  }

  /// <summary>A comparison between two literals is the number the bytes decide.</summary>
  private static bool FoldCompare(IrCall call, bool equalityOnly) {
    if (LiteralOperand(call, 1) is not { } left || LiteralOperand(call, 2) is not { } right)
      return false;

    // O0299: AddStringConstant interns identical literal bytes to one IrGlobalVariable. Once both
    // producers name that same canonical pool entry, equality is established by identity and no byte
    // needs to be inspected even by the middle-end. Different pool entries still fold by content.
    var ordering = ReferenceEquals(left.Global, right.Global) ? 0 : Compare(left.Bytes, right.Bytes);
    // the equality entry answers 0 or 1, the general one -1, 0 or 1 - each folds to what it would
    // itself have returned, so a reader of either sees no change
    var answer = equalityOnly ? (ordering == 0 ? 0 : 1) : ordering;
    call.ReplaceAllUsesWith(new IrConstantInt(call.Type, answer));
    call.EraseFromParent();
    left.Call.EraseFromParent();
    right.Call.EraseFromParent();
    return true;
  }

  /// <summary>
  /// <c>VAL(STR$(integer))</c> never needs to cross the heap/text boundary. STR$'s integer formatter
  /// prints the exact integer value and VAL returns that numeric value as F64, so the pair is the
  /// integer-to-F64 conversion the consumer needed all along.
  ///
  /// The formatter handle must be private to VAL. Runtime string calls consume their handles, so a
  /// second reader would require another owned copy and deleting the producer would invalidate it.
  /// Signedness comes from the formatter name rather than from storage width: i32 and u32 print
  /// different values for the same top-bit-set payload and therefore require SIToFP and UIToFP
  /// respectively.
  /// </summary>
  private static bool FoldIntegerTextRoundTrip(IrCall call) {
    if (!call.Type.Equals(IrType.F64)
        || call.GetOperand(1) is not IrCall { Callee: IrFunction formatter } producer
        || producer.Users.Count != 1
        || producer.ArgCount != 1
        || IntegerFormatter(formatter.Name) is not { } form)
      return false;

    var value = producer.GetOperand(1);
    if (!value.Type.Equals(IrType.Integer(form.Bits, form.Signed)))
      return false;

    var numeric = new IrCast(form.Signed ? IrCastOp.SIToFP : IrCastOp.UIToFP, value, IrType.F64);
    call.Parent!.InsertBefore(numeric, call);
    call.ReplaceAllUsesWith(numeric);
    call.EraseFromParent();
    producer.EraseFromParent();       // no text handle is allocated, parsed or freed
    return true;
  }


  /// <summary>ASC(CHR$(n)) consumes a private, always one-byte handle; retain just its unsigned byte.</summary>
  private static bool FoldCharacterCode(IrCall call) {
    if (!call.Type.Equals(IrType.I32)
        || call.GetOperand(1) is not IrCall { Callee: IrFunction { Name: _CHR }, ArgCount: 1, Users.Count: 1 } chr
        || !chr.Type.Equals(IrType.Ptr)
        || !chr.GetOperand(1).Type.Equals(IrType.I32))
      return false;

    var numeric = call.Parent!.InsertBefore(new IrBinary(IrBinaryOp.And, chr.GetOperand(1),
      new IrConstantInt(IrType.I32, byte.MaxValue)), call);
    call.ReplaceAllUsesWith(numeric);
    call.EraseFromParent();
    chr.EraseFromParent();
    return true;
  }

  /// <summary>CHR$(ASC(literal)) is its first byte, but empty ASC is target-dependent.</summary>
  private static bool FoldCharacterLiteral(IrModule module, IrCall call) {
    if (!call.Type.Equals(IrType.Ptr))
      return false;

    var code = call.GetOperand(1);
    IrCast? widened = null;
    IrCast? narrowed = null;
    // ASC returns INTEGER at the BASIC boundary; CHR$ widens it back to the runtime's i32 ABI.
    // The bridge is lossless for a proven non-empty literal, whose first byte is in 0..255.
    if (code is IrCast { Op: IrCastOp.SExt, Users.Count: 1 } extend
        && extend.Type.Equals(IrType.I32)
        && extend.Value is IrCast { Op: IrCastOp.Trunc, Users.Count: 1 } truncate
        && truncate.Type.Equals(IrType.I16)) {
      widened = extend;
      narrowed = truncate;
      code = truncate.Value;
    }
    if (code is not IrCall { Callee: IrFunction { Name: _ASC }, ArgCount: 1, Users.Count: 1 } asc
        || !asc.Type.Equals(IrType.I32)
        || LiteralOperand(asc, 1) is not { Bytes.Length: > 0 } literal)
      return false;

    var character = call.Parent!.InsertBefore(new IrCall(IrType.Ptr, literal.Call.Callee,
      [module.AddStringConstant([literal.Bytes[0]]), new IrConstantInt(IrType.I32, 1)]), call);
    call.ReplaceAllUsesWith(character);
    call.EraseFromParent();
    widened?.EraseFromParent();
    narrowed?.EraseFromParent();
    asc.EraseFromParent();
    literal.Call.EraseFromParent();
    return true;
  }

  /// <summary>Scan the ASCIIZ storage where it was read, not where the snapshot is consumed.</summary>
  private static bool FoldAsciizLength(IrModule module, IrCall call) {
    if (!call.Type.Equals(IrType.I32) || AsciizProducer(call.GetOperand(1)) is not { } load)
      return false;

    var length = InsertAsciizLength(module, load);
    call.ReplaceAllUsesWith(length);
    call.EraseFromParent();
    load.EraseFromParent();
    return true;
  }

  /// <summary>
  /// A private adjacent load/store of the same buffer needs no copy: every copied byte is already
  /// there. It still needs the terminating NUL, even if the buffer originally had no NUL at all.
  /// </summary>
  private static bool FoldAsciizSelfCopy(IrModule module, IrCall call) {
    if (!call.Type.Equals(IrType.Void)
        || AsciizProducer(call.GetOperand(3)) is not { } load
        || !ReferenceEquals(call.GetOperand(1), load.GetOperand(1))
        || call.GetOperand(2) is not IrConstantInt capacity
        || !capacity.Type.Equals(IrType.I32)
        || capacity.Value != ((IrConstantInt)load.GetOperand(2)).Value
        || !ReferenceEquals(load.Parent, call.Parent))
      return false;

    var block = call.Parent!;
    // No instruction may write the source or observe the temporary between the snapshot and store.
    if (!ReferenceEquals(block.Instructions.SkipWhile(i => !ReferenceEquals(i, load)).Skip(1).FirstOrDefault(), call))
      return false;

    var length = InsertAsciizLength(module, load);
    var last = new IrConstantInt(IrType.I32, capacity.Value - 1);
    var full = block.InsertBefore(new IrCmp(IrCmpPred.Sgt, length, last), call);
    var offset = block.InsertBefore(new IrSelect(full, last, length), call);
    var terminator = block.InsertBefore(new IrGep(call.GetOperand(1), offset), call);
    block.InsertBefore(new IrStore(new IrConstantInt(IrType.I8, 0), terminator), call);
    call.EraseFromParent();
    load.EraseFromParent();
    return true;
  }

  private static IrCall? AsciizProducer(IrValue value)
    => value is IrCall { Parent: not null, Callee: IrFunction { Name: _ASCIIZ_LOAD }, ArgCount: 2, Users.Count: 1 } load
       && load.Type.Equals(IrType.Ptr)
       && load.GetOperand(1).Type.Equals(IrType.Ptr)
       && load.GetOperand(2) is IrConstantInt { Value: > 0 and <= short.MaxValue } capacity
       && capacity.Type.Equals(IrType.I32)
      ? load : null;

  private static IrCall InsertAsciizLength(IrModule module, IrCall load) {
    var entry = module.FindFunction(_ASCIIZ_LEN)
      ?? module.AddFunction(new IrFunction(_ASCIIZ_LEN, IrType.I32,
        [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    return load.Parent!.InsertBefore(new IrCall(IrType.I32, entry, [load.GetOperand(1), load.GetOperand(2)]), load);
  }

  /// <summary>The integer width/signedness encoded by a STR$ runtime formatter name.</summary>
  private static (bool Signed, int Bits)? IntegerFormatter(string name) => name switch {
    "rt_str_from_i8" => (true, 8),
    "rt_str_from_u8" => (false, 8),
    "rt_str_from_i16" => (true, 16),
    "rt_str_from_u16" => (false, 16),
    "rt_str_from_i32" => (true, 32),
    "rt_str_from_u32" => (false, 32),
    "rt_str_from_i64" or "rt_str_from_i64x" => (true, 64),
    "rt_str_from_u64" => (false, 64),
    _ => null,
  };

  /// <summary>
  /// LEFT$/RIGHT$/MID$ of a length that is constant zero is the empty string, which a PB handle
  /// spells as null - so the call goes and its source handle is released where it stood.
  /// </summary>
  private static bool FoldEmptySubstring(IrModule module, IrCall call, IrValue length) {
    if (length is not IrConstantInt { Value: 0 })
      return false;
    // the handle must be this call's alone. A value with a second reader is a second consumer, and
    // releasing it here would hand that one a freed handle - the fold is only about THIS consumption
    var handle = call.GetOperand(1);
    if (handle is not IrNullPtr && handle.Users.Count != 1)
      return false;

    Release(module, call, handle);
    call.ReplaceAllUsesWith(new IrNullPtr());
    call.EraseFromParent();
    return true;
  }

  /// <summary>
  /// O0266: a two-argument MID$ has no characters to copy if its entire start range is beyond
  /// the source length. The count ABI is a signed word even though the IR parameter is i32.
  /// </summary>
  private static bool FoldPastEndSubstring(IrModule module, IrFunction function, IrCall call) {
    var handle = call.GetOperand(1);
    if (handle is not IrNullPtr && handle.Users.Count != 1)
      return false;
    if (KnownLengthUpperBound(handle, 8) is not { } upperBound)
      return false;

    var start = call.GetOperand(2);
    if (!start.Type.Equals(IrType.I32))
      return false;
    var range = start is IrConstantInt constant
      ? ValueRange.Of(constant.Value).Fit(start.Type)
      : IrRangeAnalysis.Build(function)?.RangeAt(start, call.Parent!) ?? ValueRange.OfType(start.Type);
    if (range.IsEmpty || range.Lo <= upperBound || range.Hi > short.MaxValue)
      return false;

    // A literal private to MID$ need never be allocated. Other sources keep their evaluation;
    // Release cancels an owned copy or consumes the handle at the original call site.
    var literal = LiteralOperand(call, 1);
    if (literal is null)
      Release(module, call, handle);
    call.ReplaceAllUsesWith(new IrNullPtr());
    call.EraseFromParent();
    literal?.Call.EraseFromParent();
    return true;
  }

  /// <summary>
  /// A bound on the byte count of the owned value, not of mutable storage. Follow duplicates only
  /// through owners whose visible uses cannot mutate the bytes or let the handle escape.
  /// </summary>
  private static int? KnownLengthUpperBound(IrValue handle, int depth) {
    if (handle is IrNullPtr)
      return 0;
    if (depth == 0 || handle is not IrCall { Callee: IrFunction callee } producer)
      return null;

    switch (callee.Name) {
      case _CONST when producer.ArgCount == 2
          && producer.GetOperand(1) is IrGlobalVariable { Bytes: { } bytes }
          && producer.GetOperand(2) is IrConstantInt count && count.Value == bytes.Length:
        return bytes.Length;
      case "rt_str_space" when producer.ArgCount == 1:
      case "rt_str_string" when producer.ArgCount == 2:
        return producer.GetOperand(1) is IrConstantInt { Value: >= 0 and <= short.MaxValue } length
          ? (int)length.Value : null;
      case _DUP when producer.ArgCount == 1:
        var owner = producer.GetOperand(1);
        if (owner is not IrNullPtr && !owner.Users.All(user => user is IrCall {
              Callee: IrFunction { Name: _DUP or _FREE or _LEN_BORROW }, ArgCount: 1
            } use && ReferenceEquals(use.GetOperand(1), owner)))
          return null;
        return KnownLengthUpperBound(owner, depth - 1);
      default:
        return null;
    }
  }

  /// <summary>
  /// LEN of a literal is its byte count, and the literal made only to be measured goes with it. LEN of
  /// a variable's copy - <c>rt_str_dup</c> read for LEN alone - asks the variable itself through the
  /// non-consuming <c>rt_str_len_borrow</c>: the copy was allocated only for LEN to free it again. The
  /// borrowed query is a pure read, so repeated LENs of one unchanged string also become one value
  /// for GVN and hoist out of a loop that does not write it.
  /// </summary>
  private static bool FoldLength(IrModule module, IrCall call) {
    if (LiteralOperand(call, 1) is { } literal) {
      call.ReplaceAllUsesWith(new IrConstantInt(call.Type, literal.Bytes.Length));
      call.EraseFromParent();
      literal.Call.EraseFromParent();
      return true;
    }
    if (call.GetOperand(1) is not IrCall { Callee: IrFunction { Name: _DUP }, ArgCount: 1, Users.Count: 1 } copy)
      return false;
    var borrowed = new IrCall(call.Type, LenBorrowEntry(module), [copy.GetOperand(1)]);
    call.Parent!.InsertBefore(borrowed, call);
    call.ReplaceAllUsesWith(borrowed);
    call.EraseFromParent();
    copy.EraseFromParent();
    return true;
  }

  /// <summary>The borrowed LEN of a literal handle is the literal's length, and the handle stays.</summary>
  private static bool FoldBorrowedLength(IrCall call) {
    if (call.GetOperand(1) is not IrCall { Callee: IrFunction { Name: _CONST }, ArgCount: 2 } producer
        || producer.GetOperand(2) is not IrConstantInt count
        || producer.GetOperand(1) is IrGlobalVariable { Bytes: { } bytes } && bytes.Length != count.Value)
      return false;
    call.ReplaceAllUsesWith(new IrConstantInt(call.Type, count.Value));
    call.EraseFromParent();
    return true;
  }

  private static IrFunction LenBorrowEntry(IrModule module)
    => module.FindFunction(_LEN_BORROW)
       ?? module.AddFunction(new IrFunction(_LEN_BORROW, IrType.I32, [new IrArgument(IrType.Ptr, 0)]));

  /// <summary>
  /// Gives up the handle a folded-away call was going to consume: by cancelling the borrow that made
  /// it, when it came from one and nothing else reads it, and otherwise by freeing it in place.
  ///
  /// Cancelling is not merely the cheaper of the two - <c>rt_str_dup</c> immediately followed by
  /// <c>rt_str_free</c> allocates a copy and hands it straight back, which is what the direct emitter
  /// avoids by never evaluating a folded-away operand at all.
  /// </summary>
  private static void Release(IrModule module, IrCall call, IrValue handle) {
    if (handle is IrCall { Callee: IrFunction { Name: _DUP } } borrow && borrow.Users.Count == 1) {
      borrow.EraseFromParent();
      return;
    }
    if (handle is IrNullPtr)
      return;                          // freeing nothing is a no-op the emitter should not have to write
    call.Parent!.InsertBefore(new IrCall(IrType.Void, FreeEntry(module), [handle]), call);
  }

  /// <summary>The module's <c>rt_str_free</c> declaration, added if this is the first caller.</summary>
  private static IrFunction FreeEntry(IrModule module)
    => module.FindFunction(_FREE)
       ?? module.AddFunction(new IrFunction(_FREE, IrType.Void, [new IrArgument(IrType.Ptr, 0)]));

  /// <summary>The literal an operand was produced by, when it is one and nothing else reads it.</summary>
  private static (IrCall Call, IrGlobalVariable Global, byte[] Bytes)? LiteralOperand(IrCall call, int index) {
    if (call.GetOperand(index) is not IrCall { Callee: IrFunction { Name: _CONST } } producer)
      return null;
    if (producer.Users.Count != 1 || producer.ArgCount != 2)
      return null;                     // a second reader means a second handle, which one call cannot make
    if (producer.GetOperand(1) is not IrGlobalVariable { Bytes: { } bytes } global)
      return null;
    // the length travels beside the pointer and the fold uses the BYTES, so a length that disagrees
    // with them is not something to guess about
    return producer.GetOperand(2) is IrConstantInt count && count.Value == bytes.Length
      ? (producer, global, bytes)
      : null;
  }

  /// <summary>
  /// PB's own string ordering: unsigned bytes to the first difference, then the shorter string first.
  /// This is what <c>rt_strcmp</c> computes (<c>REPE CMPSB</c> over the shorter length, then a length
  /// compare), and the answer is the same -1 / 0 / 1 it returns.
  /// </summary>
  private static int Compare(byte[] left, byte[] right) {
    var shared = Math.Min(left.Length, right.Length);
    for (var i = 0; i < shared; ++i)
      if (left[i] != right[i])
        return left[i] < right[i] ? -1 : 1;
    return left.Length == right.Length ? 0 : left.Length < right.Length ? -1 : 1;
  }
}
