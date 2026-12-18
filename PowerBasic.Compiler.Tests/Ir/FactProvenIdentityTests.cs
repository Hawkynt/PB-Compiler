using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class FactProvenIdentityTests {

  [TestCase(IrBinaryOp.And, false)]
  [TestCase(IrBinaryOp.And, true)]
  [TestCase(IrBinaryOp.Or, false)]
  [TestCase(IrBinaryOp.Or, true)]
  [TestCase(IrBinaryOp.Xor, false)]
  [TestCase(IrBinaryOp.Xor, true)]
  public void Run_GivenNonliteralNeutralOperandInEitherOrder_ThenIdentityDisappears(IrBinaryOp op, bool reverse) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var function = new IrFunction("f", IrType.I32, [x, y]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var low = new IrConstantInt(IrType.I32, 255);
    var value = op == IrBinaryOp.And ? builder.And(x, low) : builder.Or(x, low);
    var mask = op switch {
      IrBinaryOp.And => builder.Or(y, low),
      IrBinaryOp.Or => builder.And(y, low),
      _ => builder.And(y, new IrConstantInt(IrType.I32, 0)),
    };
    var identity = reverse ? builder.Binary(op, mask, value) : builder.Binary(op, value, mask);
    var ret = builder.Ret(identity);

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.SameAs(value));
    Assert.That(identity.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(IrBinaryOp.And)]
  [TestCase(IrBinaryOp.Or)]
  [TestCase(IrBinaryOp.Xor)]
  public void Run_GivenUnknownBits_ThenOperationRemains(IrBinaryOp op) {
    var x = new IrArgument(IrType.I64, 0, "x");
    var y = new IrArgument(IrType.I64, 1, "y");
    var function = new IrFunction("f", IrType.I64, [x, y]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var operation = builder.Binary(op, x, y);
    var ret = builder.Ret(operation);

    Assert.That(KnownBitsSimplify.Run(function), Is.Zero);
    Assert.That(ret.Value, Is.SameAs(operation));
  }

  [TestCase(IrBinaryOp.SRem, 10, true)]
  [TestCase(IrBinaryOp.URem, 10, true)]
  [TestCase(IrBinaryOp.SRem, 7, false)]
  [TestCase(IrBinaryOp.SRem, 0, false)]
  [TestCase(IrBinaryOp.SRem, -10, false)]
  public void Run_GivenDividendRange_ThenOnlyStrictlyLargerPositiveDivisorIsIdentity(
      IrBinaryOp op, int divisor, bool identity) {
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = new IrFunction("f", IrType.I32, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var value = builder.And(x, new IrConstantInt(IrType.I32, 7));
    var remainder = builder.Binary(op, value, new IrConstantInt(IrType.I32, divisor));
    var ret = builder.Ret(remainder);

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.SameAs(identity ? value : remainder));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenDominatingRangeGuards_ThenOnlyGuardedRemainderDisappears() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var function = new IrFunction("f", IrType.I32, [x, y]);
    var entry = function.CreateBlock("entry");
    var upper = function.CreateBlock("upper");
    var guarded = function.CreateBlock("guarded");
    var other = function.CreateBlock("other");
    var builder = new IrBuilder(entry);
    var positive = builder.Or(builder.And(y, new IrConstantInt(IrType.I32, 3)),
      new IrConstantInt(IrType.I32, 16));
    builder.CondBr(builder.Cmp(IrCmpPred.Sge, x, new IrConstantInt(IrType.I32, 0)), upper, other);
    builder.Position(upper);
    builder.CondBr(builder.Cmp(IrCmpPred.Slt, x, new IrConstantInt(IrType.I32, 16)), guarded, other);
    builder.Position(guarded);
    var removable = builder.Binary(IrBinaryOp.SRem, x, positive);
    var guardedRet = builder.Ret(removable);
    builder.Position(other);
    var retained = builder.Binary(IrBinaryOp.SRem, x, positive);
    var otherRet = builder.Ret(retained);

    KnownBitsSimplify.Run(function);

    Assert.That(guardedRet.Value, Is.SameAs(x));
    Assert.That(otherRet.Value, Is.SameAs(retained));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenNeutralOperandWithObservableProducer_ThenCallSurvivesDeadCodeElimination() {
    var x = new IrArgument(IrType.I32, 0, "x");
    var function = new IrFunction("f", IrType.I32, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var call = builder.Call(IrType.I32, new IrFunction("observe", IrType.I32));
    var zero = builder.And(call, new IrConstantInt(IrType.I32, 0));
    var ret = builder.Ret(builder.Xor(x, zero));

    KnownBitsSimplify.Run(function);
    Dce.Run(function);

    Assert.That(ret.Value, Is.SameAs(x));
    Assert.That(call.Parent, Is.Not.Null);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenChainedIdentities_ThenTheFinalUseReferencesTheLiveOriginal() {
    var x = new IrArgument(IrType.I64, 0, "x");
    var function = new IrFunction("f", IrType.I64, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var low = new IrConstantInt(IrType.I64, 255);
    var value = builder.And(x, low);
    var first = builder.And(value, new IrConstantInt(IrType.I64, 65535));
    var second = builder.Binary(IrBinaryOp.SRem, first, new IrConstantInt(IrType.I64, 1000));
    var ret = builder.Ret(second);

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.SameAs(value));
    Assert.That(first.Parent, Is.Null);
    Assert.That(second.Parent, Is.Null);
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [Test]
  public void Run_GivenSignedOpcodeAndUnsignedHighBit_ThenRemainderIsNotAnIdentity() {
    var x = new IrArgument(IrType.U8, 0, "x");
    var function = new IrFunction("f", IrType.U8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var high = builder.Or(builder.And(x, new IrConstantInt(IrType.U8, 3)), new IrConstantInt(IrType.U8, 128));
    var rem = builder.Binary(IrBinaryOp.SRem, high, new IrConstantInt(IrType.U8, 200));
    var ret = builder.Ret(rem);

    KnownBitsSimplify.Run(function);

    Assert.That(ret.Value, Is.SameAs(rem));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  [TestCase(256, false)]
  [TestCase(128, false)]
  [TestCase(8, true)]
  public void Run_GivenPowerOfTwoDivisorPattern_ThenOnlyPositiveInWidthDivisorReduces(int pattern, bool reduces) {
    var x = new IrArgument(IrType.I8, 0, "x");
    var function = new IrFunction("f", IrType.I8, [x]);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var value = builder.And(x, new IrConstantInt(IrType.I8, 15));
    var remainder = builder.Binary(IrBinaryOp.SRem, value, new IrConstantInt(IrType.I8, pattern));
    var ret = builder.Ret(remainder);

    KnownBitsSimplify.Run(function);

    if (reduces)
      Assert.That(ret.Value, Is.InstanceOf<IrBinary>().And.Property("Op").EqualTo(IrBinaryOp.And));
    else
      Assert.That(ret.Value, Is.SameAs(remainder));
    Assert.That(IrVerifier.Verify(function), Is.Empty);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Execute_GivenPortableIdentities_WhenOptimized_ThenOutputMatchesFaithfulExecution(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 5
      20 PRINT (I% AND 255) AND (I% OR 255)
      30 PRINT (I% OR 1) OR (I% AND 1)
      40 PRINT (I% AND 7) MOD 10
      50 NEXT I%
      60 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var faithful = Run(false);
    var expected = Enumerable.Range(1, 5).SelectMany(i => new[] { i, i | 1, i });
    var printed = faithful.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse);
    Assert.That(printed, Is.EqualTo(expected), "independent integer arithmetic oracle");
    Assert.That(Run(true), Is.EqualTo(faithful));
  }
}
