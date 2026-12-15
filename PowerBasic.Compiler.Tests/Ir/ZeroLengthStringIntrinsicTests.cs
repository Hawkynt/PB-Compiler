using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0266: only a proven empty suffix may lose its consuming substring call.</summary>
[TestFixture]
public sealed class ZeroLengthStringIntrinsicTests {

  // Inside the literal the string-fact fold (IrStringFactAnalysis) materializes the exact slice; O0266 owns only
  // the past-end start, which must become the empty handle. An out-of-range start stays a call.
  [TestCase(4, "")]
  [TestCase(3, "c")]
  [TestCase(1, "abc")]
  [TestCase(0, "abc")]
  [TestCase(-1, "abc")]
  [TestCase(32768, null)]
  public void Mid_GivenLiteralAndStart_ThenFoldsOnlyPastEndToEmpty(int start, string? folded) {
    var module = new IrModule("test");
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr));
    var entry = main.CreateBlock("entry");
    var literal = entry.Append(new IrCall(IrType.Ptr, LiteralEntry(module),
      [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    var mid = entry.Append(new IrCall(IrType.Ptr, MidEntry(module),
      [literal, new IrConstantInt(IrType.I32, start)]));
    var ret = entry.Append(new IrRet(mid));

    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var changes = StringConstantFold.Run(module);
    Assert.Multiple(() => {
      Assert.That(changes > 0, Is.EqualTo(folded is not null));
      Assert.That(mid.Parent is null, Is.EqualTo(folded is not null));
      Assert.That(ret.Value is IrNullPtr, Is.EqualTo(folded == ""), "only a past-end start yields the empty handle");
      if (folded == "")
        Assert.That(literal.Parent, Is.Null);
      if (folded is { Length: > 0 })
        Assert.That(ret.Value is IrCall { Callee: IrFunction { Name: "rt_str_const" } } slice
          && slice.GetOperand(1) is IrGlobalVariable { Bytes: { } bytes }
          && bytes.SequenceEqual(System.Text.Encoding.Latin1.GetBytes(folded)), Is.True, "exact slice literal");
      if (folded is null)
        Assert.That(ret.Value, Is.SameAs(mid));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Mid_GivenDominatingStartGuard_ThenFoldsOnlyOnProvenEdge() {
    var module = new IrModule("test");
    var index = new IrArgument(IrType.I16, 0);
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr, [index]));
    var entry = main.CreateBlock("entry");
    var past = main.CreateBlock("past");
    var other = main.CreateBlock("other");
    var builder = new IrBuilder(entry);
    var start = builder.SExt(index, IrType.I32);
    builder.CondBr(builder.Cmp(IrCmpPred.Sgt, start, new IrConstantInt(IrType.I32, 3)), past, other);
    var midEntry = MidEntry(module);
    var literalEntry = LiteralEntry(module);
    IrCall AddMid(IrBasicBlock block) {
      var literal = block.Append(new IrCall(IrType.Ptr, literalEntry,
        [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
      var mid = block.Append(new IrCall(IrType.Ptr, midEntry, [literal, start]));
      block.Append(new IrRet(mid));
      return mid;
    }

    var proven = AddMid(past);
    var unknown = AddMid(other);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(proven.Parent, Is.Null);
      Assert.That(((IrRet)past.Terminator!).Value, Is.TypeOf<IrNullPtr>());
      Assert.That(unknown.Parent, Is.SameAs(other));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Mid_GivenOwnedRuntimeSource_ThenReleasesItAtTheRemovedCall() {
    var module = new IrModule("test");
    var space = module.AddFunction(new IrFunction("rt_str_space", IrType.Ptr, [new IrArgument(IrType.I32, 0)]));
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr));
    var entry = main.CreateBlock("entry");
    var source = entry.Append(new IrCall(IrType.Ptr, space, [new IrConstantInt(IrType.I32, 2)]));
    var mid = entry.Append(new IrCall(IrType.Ptr, MidEntry(module), [source, new IrConstantInt(IrType.I32, 3)]));
    var ret = entry.Append(new IrRet(mid));

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(ret.Value, Is.TypeOf<IrNullPtr>());
      Assert.That(source.Parent, Is.SameAs(entry));
      Assert.That(entry.Instructions.OfType<IrCall>().Select(c => ((IrFunction)c.Callee).Name),
        Is.EqualTo(new[] { "rt_str_space", "rt_str_free" }));
      Assert.That(entry.Instructions.OfType<IrCall>().Last().GetOperand(1), Is.SameAs(source));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Mid_GivenUnknownSourceLength_ThenDoesNotFold() {
    var module = new IrModule("test");
    var handle = new IrArgument(IrType.Ptr, 0);
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr, [handle]));
    var entry = main.CreateBlock("entry");
    var mid = entry.Append(new IrCall(IrType.Ptr, MidEntry(module), [handle, new IrConstantInt(IrType.I32, 4)]));
    entry.Append(new IrRet(mid));

    Assert.That(StringConstantFold.Run(module), Is.Zero);
    Assert.That(mid.Parent, Is.SameAs(entry));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Mid_GivenEmptyHandle_ThenReturnsNullWithoutRelease() {
    var module = new IrModule("test");
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr));
    var entry = main.CreateBlock("entry");
    var mid = entry.Append(new IrCall(IrType.Ptr, MidEntry(module),
      [new IrNullPtr(), new IrConstantInt(IrType.I32, 1)]));
    var ret = entry.Append(new IrRet(mid));

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    Assert.That(ret.Value, Is.TypeOf<IrNullPtr>());
    Assert.That(entry.Instructions.OfType<IrCall>(), Is.Empty);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Mid_GivenSharedLiteral_ThenLeavesItsOwnershipAlone() {
    var module = new IrModule("test");
    var observe = module.AddFunction(new IrFunction("observe", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr));
    var entry = main.CreateBlock("entry");
    var literal = entry.Append(new IrCall(IrType.Ptr, LiteralEntry(module),
      [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    entry.Append(new IrCall(IrType.Void, observe, [literal]));
    var mid = entry.Append(new IrCall(IrType.Ptr, MidEntry(module),
      [literal, new IrConstantInt(IrType.I32, 4)]));
    entry.Append(new IrRet(mid));

    Assert.That(StringConstantFold.Run(module), Is.Zero);
    Assert.That(mid.Parent, Is.SameAs(entry));
    Assert.That(literal.Parent, Is.SameAs(entry));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Mid_GivenPrivateDuplicateOfKnownLiteral_ThenKeepsTheOriginalOwner() {
    var module = new IrModule("test");
    var dup = module.AddFunction(new IrFunction("rt_str_dup", IrType.Ptr, [new IrArgument(IrType.Ptr, 0)]));
    var free = module.AddFunction(new IrFunction("rt_str_free", IrType.Void, [new IrArgument(IrType.Ptr, 0)]));
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr));
    var entry = main.CreateBlock("entry");
    var owner = entry.Append(new IrCall(IrType.Ptr, LiteralEntry(module),
      [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    var copy = entry.Append(new IrCall(IrType.Ptr, dup, [owner]));
    var mid = entry.Append(new IrCall(IrType.Ptr, MidEntry(module),
      [copy, new IrConstantInt(IrType.I32, 4)]));
    var release = entry.Append(new IrCall(IrType.Void, free, [owner]));
    var ret = entry.Append(new IrRet(mid));

    Assert.That(StringConstantFold.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(ret.Value, Is.TypeOf<IrNullPtr>());
      Assert.That(copy.Parent, Is.Null);
      Assert.That(owner.Parent, Is.SameAs(entry));
      Assert.That(release.GetOperand(1), Is.SameAs(owner));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [TestCase(6, 7, true)]
  [TestCase(5, 6, false)]
  [TestCase(32767, 32768, false)]
  public void Mid_GivenJoinedLengthAndStartRanges_ThenFoldsOnlyWhenDisjoint(int first, int second, bool folds) {
    var module = new IrModule("test");
    var flag = new IrArgument(IrType.I1, 0);
    var main = module.AddFunction(new IrFunction("main", IrType.Ptr, [flag]));
    var entry = main.CreateBlock("entry");
    var left = main.CreateBlock("left");
    var right = main.CreateBlock("right");
    var join = main.CreateBlock("join");
    entry.Append(new IrCondBr(flag, left, right));
    var literal = LiteralEntry(module);
    var a = left.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("abcde"u8.ToArray()), new IrConstantInt(IrType.I32, 5)]));
    left.Append(new IrBr(join));
    var b = right.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    right.Append(new IrBr(join));
    var handle = join.Append(new IrPhi(IrType.Ptr));
    handle.AddIncoming(a, left);
    handle.AddIncoming(b, right);
    var start = join.Append(new IrPhi(IrType.I32));
    start.AddIncoming(new IrConstantInt(IrType.I32, first), left);
    start.AddIncoming(new IrConstantInt(IrType.I32, second), right);
    var mid = join.Append(new IrCall(IrType.Ptr, MidEntry(module), [handle, start]));
    var ret = join.Append(new IrRet(mid));

    Assert.That(IrVerifier.Verify(module), Is.Empty);
    StringConstantFold.Run(module);

    Assert.Multiple(() => {
      Assert.That(mid.Parent is null, Is.EqualTo(folds));
      Assert.That(ret.Value is IrNullPtr, Is.EqualTo(folds));
      Assert.That(join.Instructions.OfType<IrCall>().Count(c =>
        c.Callee is IrFunction { Name: "rt_str_free" } && ReferenceEquals(c.GetOperand(1), handle)),
        Is.EqualTo(folds ? 1 : 0));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  private static IrFunction MidEntry(IrModule module) => module.AddFunction(new IrFunction("rt_str_mid2", IrType.Ptr,
    [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));

  private static IrFunction LiteralEntry(IrModule module) => module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
    [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));

  private static IEnumerable<Dialect> Dialects => Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(Dialects))]
  public void Run_GivenPastEndAndBoundary_ThenBothOptimizerModesPrintTheSameBytes(Dialect dialect) {
    const string source = """
      10 A$ = MID$("abc", 4)
      20 B$ = MID$("abc", 3)
      30 C$ = MID$("", 1)
      40 D$ = MID$(SPACE$(2), 3)
      50 PRINT "["; A$; "]["; B$; "]["; C$; "]["; D$; "]"
      60 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var faithful = Run(false);
    Assert.That(faithful.Trim(), Is.EqualTo("[][c][][]"));
    Assert.That(Run(true), Is.EqualTo(faithful));
  }
}
