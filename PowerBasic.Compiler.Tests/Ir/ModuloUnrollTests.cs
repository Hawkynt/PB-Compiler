using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ModuloUnrollTests {
  private static IrFunction BuildLoop(bool trapping = false) {
    var limit = new IrArgument(IrType.I16, 0, "limit");
    var fn = new IrFunction("sum", IrType.I16, [limit]);
    var entry = fn.CreateBlock("entry");
    var head = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    entry.Append(new IrBr(head));
    var i = head.AppendPhi(new IrPhi(IrType.I16));
    var sum = head.AppendPhi(new IrPhi(IrType.I16));
    var test = head.Append(new IrCmp(IrCmpPred.Sle, i, limit));
    head.Append(new IrCondBr(test, body, exit));
    var product = body.Append(new IrBinary(trapping ? IrBinaryOp.SDiv : IrBinaryOp.Mul,
      i, new IrConstantInt(IrType.I16, 3)));
    var total = body.Append(new IrBinary(IrBinaryOp.Add, sum, product));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, i, new IrConstantInt(IrType.I16, 1)));
    body.Append(new IrBr(head));
    i.AddIncoming(new IrConstantInt(IrType.I16, 1), entry);
    i.AddIncoming(next, body);
    sum.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    sum.AddIncoming(total, body);
    exit.Append(new IrRet(sum));
    return fn;
  }

  [Test]
  public void Unroll_GivenPipelinedWordArithmetic_ThenCopiesOverlapAndRemainValidSsa() {
    var fn = BuildLoop();
    var cost = new TargetCost(CpuTier.P6, CostObjective.Speed);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(LoopUnroll.Run(fn, moduloCost: cost), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var first = fn.Blocks.Single(b => b.Label == "unroll4.c0.body");
    var ops = first.Instructions.OfType<IrBinary>().ToArray();
    Assert.That(ops, Has.Length.EqualTo(12));
    Assert.That(ops.Take(4).Count(i => i.Op == IrBinaryOp.Mul), Is.GreaterThanOrEqualTo(2));
    Assert.That(fn.Blocks.Single(b => b.Label == "unroll4.guard").Terminator, Is.TypeOf<IrCondBr>());
    Assert.That(fn.Blocks.Single(b => b.Label == "unroll4.main").Terminator, Is.TypeOf<IrCondBr>());
    Assert.That(fn.Blocks.Single(b => b.Label == "unroll4.exit").Phis.Count(), Is.EqualTo(2));

    // Execute a complete group with nonzero initial state, including signed word wrapping.
    var main = fn.Blocks.Single(b => b.Label == "unroll4.main");
    var values = new Dictionary<IrValue, short>(ReferenceEqualityComparer.Instance) {
      [main.Phis.First()] = 123,
      [main.Phis.Last()] = 32700,
    };
    short Read(IrValue value) => value is IrConstantInt constant ? unchecked((short)constant.Value) : values[value];
    foreach (var op in ops) {
      var lhs = Read(op.Lhs);
      var rhs = Read(op.Rhs);
      values[op] = unchecked((short)(op.Op == IrBinaryOp.Mul ? lhs * rhs : lhs + rhs));
    }
    var latch = fn.Blocks.Single(b => b.Label == "unroll4.c3.body");
    Assert.That(Read(main.Phis.First().IncomingFrom(latch)!), Is.EqualTo(127));
    Assert.That(Read(main.Phis.Last().IncomingFrom(latch)!), Is.EqualTo(unchecked((short)(32700 + 3 * 498))));
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableLoop_ThenBothOptimizationModesPrintIdenticalBytes(Dialect dialect) {
    const string source = """
      10 N% = 7
      20 S% = 0
      30 FOR I% = 1 TO N%
      40 S% = S% + I% * 3
      50 NEXT I%
      60 PRINT S%; I%
      70 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty);
    var baseline = new CodeGenerator(model) { Optimize = false };
    var optimized = new CodeGenerator(model) { Optimize = true };
    var expected = Cpu8086.Run(baseline.EmitExecutable());
    var actual = Cpu8086.Run(optimized.EmitExecutable());
    Assert.That(baseline.Errors, Is.Empty);
    Assert.That(optimized.Errors, Is.Empty);
    Assert.That(expected.ExitCode, Is.Zero);
    Assert.That(actual.ExitCode, Is.Zero);
    Assert.That(actual.Output, Is.EqualTo(expected.Output));
  }

  [TestCase(CpuTier.I8086, CostObjective.Speed, false)]
  [TestCase(CpuTier.P6, CostObjective.Size, false)]
  [TestCase(CpuTier.P6, CostObjective.Speed, true)]
  public void Unroll_GivenUnsupportedTargetOrTrappingOperation_ThenKeepsSerialCopies(
      CpuTier tier, CostObjective objective, bool trapping) {
    var fn = BuildLoop(trapping);
    Assert.That(LoopUnroll.Run(fn, moduloCost: new TargetCost(tier, objective)), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.Blocks.Single(b => b.Label == "unroll4.c0.body").Instructions.OfType<IrBinary>().Count(),
      Is.EqualTo(3));
  }
}
