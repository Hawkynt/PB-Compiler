using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// <see cref="Compiler.Ir.Passes.KnownBitsSimplify"/> in the middle end every back end shares: what an
/// operand's known bits settle is folded before any target sees it. The operand comes from INPUT, so
/// nothing is constant - only its bits are known.
/// </summary>
[TestFixture]
public sealed class KnownBitsSimplifyTests {

  private static IrFunction Main(string body) {
    var source = "INPUT n%\n" + body;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions { Target = IrBackendTarget.C, Optimize = true, RecoverIntegerArithmetic = true }, out var declined);
    Assert.That(compiled, Is.Not.Null, declined);
    return compiled!.Module.FindFunction("main")!;
  }

  private static IEnumerable<IrBinary> Binaries(IrFunction function, IrBinaryOp op)
    => function.AllInstructions.OfType<IrBinary>().Where(binary => binary.Op == op);

  [Test]
  public void Fold_GivenAMaskSelectingOnlyKnownZeroBits_ThenTheAndIsZero() {
    var main = Main("PRINT (n% * 4) AND 3\n");

    // the product itself stays: its overflow check still has to raise error 6 for a large n
    Assert.That(Binaries(main, IrBinaryOp.And).Where(and => and.Rhs is IrConstantInt { Value: 3 }), Is.Empty,
      "the low two bits of n * 4 are zero");
  }

  [Test]
  public void Fold_GivenAMaskKeepingEveryPossiblySetBit_ThenTheAndIsItsOperand() {
    var main = Main("PRINT (n% AND 7) AND 15\n");

    Assert.That(Binaries(main, IrBinaryOp.And).Select(and => ((IrConstantInt)and.Rhs).Value), Is.EquivalentTo(new long[] { 7 }));
  }

  [Test]
  public void Fold_GivenASignedRemainderOfANonNegativeValue_ThenItIsAnAnd() {
    var main = Main("PRINT (n% AND 7) MOD 16\n");

    Assert.That(Binaries(main, IrBinaryOp.SRem), Is.Empty);
  }

  [Test]
  public void Fold_GivenAComparisonAKnownBitContradicts_ThenTheBranchIsGone() {
    var main = Main("IF (n% AND 12) = 5 THEN PRINT \"never\"\nPRINT \"end\"\n");

    Assert.That(main.AllInstructions.OfType<IrCondBr>(), Is.Empty);
  }

  [Test]
  public void Fold_GivenBitsTheAnalysisCannotSettle_ThenNothingChanges() {
    var main = Main("PRINT (n% * 3) AND 1\nIF (n% AND 12) = 4 THEN PRINT \"maybe\"\n");

    Assert.Multiple(() => {
      Assert.That(Binaries(main, IrBinaryOp.And).Count(), Is.EqualTo(2));
      Assert.That(main.AllInstructions.OfType<IrCondBr>(), Is.Not.Empty);
    });
  }

  [Test]
  public void Fold_GivenAnExactMultipleOfFive_ThenTheRemainderIsGone() {
    var main = Main("PRINT ((n% AND 255) * 10) MOD 5\n");

    Assert.That(Binaries(main, IrBinaryOp.SRem), Is.Empty);
  }

  [Test]
  public void Fold_GivenACheckedMultipleOfFive_ThenTheOverflowCheckStays() {
    var main = Main("$ERROR OVERFLOW ON\nPRINT (n% * 10) MOD 5\n");

    Assert.Multiple(() => {
      Assert.That(Binaries(main, IrBinaryOp.SRem), Is.Empty);
      Assert.That(main.AllInstructions.OfType<IrCall>().Any(call =>
        call.Callee is IrFunction { Name: "rt_error" }
        && call.Args.FirstOrDefault() is IrConstantInt { Value: 6 }), Is.True);
    });
  }

  /// <summary>Which user a lossless <c>sext(trunc x)</c> pair feeds: a run-time routine, an add, both, a procedure of the program.</summary>
  public enum WidenedUser { RuntimeCall, Arithmetic, RuntimeCallAndArithmetic, DefinedCall }

  /// <summary>
  /// <c>sext(trunc(zext(n AND 127)))</c>, widened back to 32 bits from <paramref name="bits"/>: the
  /// facts prove the pair lossless. Returns the widening and what it would collapse to.
  /// </summary>
  private static (IrFunction Function, IrCast Widening, IrValue Wide) Widened(WidenedUser user, int bits) {
    var module = new IrModule("w");
    var routine = module.AddFunction(new IrFunction("rt_str_space", IrType.Ptr, [new IrArgument(IrType.I32, 0)]));
    var n = new IrArgument(IrType.I16, 0);
    var function = module.AddFunction(new IrFunction("f", IrType.I32, [n]));
    var b = new IrBuilder(function.CreateBlock("entry"));
    var wide = b.ZExt(b.And(n, new IrConstantInt(IrType.I16, 127)), IrType.I32);
    var widening = b.SExt(b.Trunc(wide, bits == 16 ? IrType.I16 : IrType.I8), IrType.I32);
    if (user is WidenedUser.RuntimeCall or WidenedUser.RuntimeCallAndArithmetic)
      b.Call(IrType.Ptr, routine, widening);
    if (user is WidenedUser.DefinedCall)
      b.Call(IrType.I32, function, widening);
    b.Ret(user is WidenedUser.Arithmetic or WidenedUser.RuntimeCallAndArithmetic
      ? b.Add(widening, IrBuilder.ConstI32(1))
      : IrBuilder.ConstI32(0));
    return (function, widening, wide);
  }

  private static IEnumerable<IrValue> Operands(IrFunction function)
    => function.AllInstructions.Where(instruction => instruction is IrCall or IrBinary { Op: IrBinaryOp.Add })
      .SelectMany(instruction => instruction is IrCall call ? call.Args : [((IrBinary)instruction).Lhs]);

  [Test]
  public void Collapse_GivenAWordWidenedOnlyForARuntimeRoutine_ThenThePairStays() {
    var (function, widening, _) = Widened(WidenedUser.RuntimeCall, 16);

    KnownBitsSimplify.Run(function);

    // #1000: the x86-16 back end passes it in one register; the facts need not survive later passes
    Assert.That(Operands(function), Is.EqualTo(new IrValue[] { widening }));
  }

  [TestCase(WidenedUser.Arithmetic, 16, TestName = "Collapse_GivenAWordWidenedForAnAdd_ThenThePairGoes")]
  [TestCase(WidenedUser.RuntimeCallAndArithmetic, 16, TestName = "Collapse_GivenAWordWidenedForARoutineAndAnAdd_ThenThePairGoes")]
  [TestCase(WidenedUser.DefinedCall, 16, TestName = "Collapse_GivenAWordWidenedForAProcedureOfTheProgram_ThenThePairGoes")]
  [TestCase(WidenedUser.RuntimeCall, 8, TestName = "Collapse_GivenAByteWidenedForARuntimeRoutine_ThenThePairGoes")]
  public void Collapse_GivenAUserOtherThanAWordRoutineArgument_ThenThePairGoes(WidenedUser user, int bits) {
    var (function, widening, wide) = Widened(user, bits);

    KnownBitsSimplify.Run(function);

    Assert.That(Operands(function), Is.All.SameAs(wide));
    Assert.That(widening.HasNoUsers, Is.True);
  }
}
