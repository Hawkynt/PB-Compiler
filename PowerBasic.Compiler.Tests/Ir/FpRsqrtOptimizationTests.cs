using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0342 — reciprocal square-root approximation contract.</summary>
[TestFixture]
public sealed class FpRsqrtOptimizationTests {

  [Test]
  public void Rsqrt_GivenFullRelaxedContract_ThenBothOperationsExposeLlvmRsqrtPermissions() {
    var x = new IrArgument(IrType.F64, 0, "x");
    var sqrt = new IrFunction("llvm.sqrt.f64", IrType.F64, [new IrArgument(IrType.F64, 0)]);
    var function = new IrFunction("f", IrType.F64, [x]);
    var block = function.CreateBlock("entry");
    var root = block.Append(new IrCall(IrType.F64, sqrt, [x]));
    var reciprocal = block.Append(new IrBinary(IrBinaryOp.FDiv, new IrConstantFloat(IrType.F64, 1), root));
    block.Append(new IrRet(reciprocal));

    FpFastMath.Run(function,
      IrFastMathFlags.ApproxFunc | IrFastMathFlags.AllowReciprocal | IrFastMathFlags.AllowContract);
    var llvm = LlvmEmitter.Emit(function);

    Assert.Multiple(() => {
      Assert.That(root.FastMathFlags,
        Is.EqualTo(IrFastMathFlags.ApproxFunc | IrFastMathFlags.AllowContract));
      Assert.That(reciprocal.FastMathFlags,
        Is.EqualTo(IrFastMathFlags.ApproxFunc | IrFastMathFlags.AllowReciprocal | IrFastMathFlags.AllowContract));
      Assert.That(llvm, Does.Contain("call contract afn double @llvm.sqrt.f64"));
      Assert.That(llvm, Does.Contain("fdiv arcp contract afn double"));
    });
  }

  [Test]
  public void Rsqrt_GivenNoContractPermission_ThenApproximateDivisionIsNotInvented() {
    var x = new IrArgument(IrType.F64, 0, "x");
    var sqrt = new IrFunction("llvm.sqrt.f64", IrType.F64, [new IrArgument(IrType.F64, 0)]);
    var function = new IrFunction("f", IrType.F64, [x]);
    var block = function.CreateBlock("entry");
    var root = block.Append(new IrCall(IrType.F64, sqrt, [x]));
    var reciprocal = block.Append(new IrBinary(IrBinaryOp.FDiv, new IrConstantFloat(IrType.F64, 1), root));
    block.Append(new IrRet(reciprocal));

    FpFastMath.Run(function, IrFastMathFlags.ApproxFunc | IrFastMathFlags.AllowReciprocal);

    Assert.Multiple(() => {
      Assert.That(root.FastMathFlags, Is.EqualTo(IrFastMathFlags.ApproxFunc));
      Assert.That(reciprocal.FastMathFlags, Is.EqualTo(IrFastMathFlags.AllowReciprocal));
      Assert.That(root.FastMathFlags & IrFastMathFlags.AllowContract, Is.EqualTo(IrFastMathFlags.None));
      Assert.That(reciprocal.FastMathFlags & IrFastMathFlags.ApproxFunc, Is.EqualTo(IrFastMathFlags.None));
    });
  }

  [Test]
  public void OrdinaryDivision_GivenApproximateFunctionPermission_ThenAfnDoesNotLeakOutsideRsqrtPattern() {
    var x = new IrArgument(IrType.F64, 0, "x");
    var d = new IrArgument(IrType.F64, 1, "d");
    var function = new IrFunction("f", IrType.F64, [x, d]);
    var block = function.CreateBlock("entry");
    var division = block.Append(new IrBinary(IrBinaryOp.FDiv, x, d));
    block.Append(new IrRet(division));

    FpFastMath.Run(function, IrFastMathFlags.ApproxFunc | IrFastMathFlags.AllowReciprocal);

    Assert.That(division.FastMathFlags, Is.EqualTo(IrFastMathFlags.AllowReciprocal));
  }

  [Test]
  public void StandaloneSqrt_GivenContractPermission_ThenContractDoesNotLeakOutsideRsqrtPattern() {
    var x = new IrArgument(IrType.F64, 0, "x");
    var sqrt = new IrFunction("llvm.sqrt.f64", IrType.F64, [new IrArgument(IrType.F64, 0)]);
    var function = new IrFunction("f", IrType.F64, [x]);
    var block = function.CreateBlock("entry");
    var root = block.Append(new IrCall(IrType.F64, sqrt, [x]));
    block.Append(new IrRet(root));

    FpFastMath.Run(function, IrFastMathFlags.AllowContract);

    Assert.That(root.FastMathFlags, Is.EqualTo(IrFastMathFlags.None));
  }

  private static IrBinary AppendRsqrt(IrFunction function, IrArgument argument, string name, double numerator = 1) {
    var sqrt = new IrFunction(name, argument.Type, [new IrArgument(argument.Type, 0)]);
    var root = function.Entry!.Append(new IrCall(argument.Type, sqrt, [argument]));
    return function.Entry!.Append(new IrBinary(IrBinaryOp.FDiv,
      new IrConstantFloat(argument.Type, numerator), root));
  }

  [TestCase(32, "divf,sqrtf")]
  [TestCase(64, "divd,sqrtd")]
  public void GivenSpeedRsqrt_ThenEmitterRequestsTargetEstimate(int bits, string expected) {
    var type = bits == 32 ? IrType.F32 : IrType.F64;
    var x = new IrArgument(type, 0, "x");
    var function = new IrFunction("f", type, [x]);
    function.CreateBlock("entry");
    var reciprocal = AppendRsqrt(function, x, $"llvm.sqrt.f{bits}");
    function.Entry!.Append(new IrRet(reciprocal));

    FpFastMath.Run(function, IrFastMathFlags.Fast);

    Assert.That(LlvmEmitter.Emit(function), Does.Contain($"\"reciprocal-estimates\"=\"{expected}\""));
  }

  [Test]
  public void GivenBothPrecisionsAndRepeatedRsqrt_ThenEstimateKindsAreCombinedOnce() {
    var x = new IrArgument(IrType.F32, 0, "x");
    var y = new IrArgument(IrType.F64, 1, "y");
    var function = new IrFunction("f", IrType.F64, [x, y]);
    function.CreateBlock("entry");
    AppendRsqrt(function, x, "llvm.sqrt.f32");
    AppendRsqrt(function, x, "llvm.sqrt.f32");
    var reciprocal = AppendRsqrt(function, y, "llvm.sqrt.f64");
    function.Entry!.Append(new IrRet(reciprocal));

    FpFastMath.Run(function, IrFastMathFlags.Fast);

    Assert.That(LlvmEmitter.Emit(function), Does.Contain(
      "\"reciprocal-estimates\"=\"divf,divd,sqrtf,sqrtd\""));
  }

  [TestCase(IrFastMathFlags.None)]
  [TestCase(IrFastMathFlags.Fast & ~IrFastMathFlags.AllowReciprocal)]
  [TestCase(IrFastMathFlags.Fast & ~IrFastMathFlags.NoInfs)]
  [TestCase(IrFastMathFlags.Fast & ~IrFastMathFlags.AllowContract)]
  [TestCase(IrFastMathFlags.Fast & ~IrFastMathFlags.ApproxFunc)]
  public void GivenIncompletePermissions_ThenNoSquareRootEstimateIsRequested(IrFastMathFlags flags) {
    var x = new IrArgument(IrType.F64, 0, "x");
    var function = new IrFunction("f", IrType.F64, [x]);
    function.CreateBlock("entry");
    var reciprocal = AppendRsqrt(function, x, "llvm.sqrt.f64");
    function.Entry!.Append(new IrRet(reciprocal));

    FpFastMath.Run(function, flags);

    Assert.That(LlvmEmitter.Emit(function), Does.Not.Contain("sqrtd"));
  }

  [TestCase("llvm.sqrt.f64", 2)]
  [TestCase("rt_sqr", 1)]
  [TestCase("llvm.sin.f64", 1)]
  public void GivenNonCanonicalDivision_ThenOnlyDivisionEstimateIsRequested(string name, double numerator) {
    var x = new IrArgument(IrType.F64, 0, "x");
    var function = new IrFunction("f", IrType.F64, [x]);
    function.CreateBlock("entry");
    var reciprocal = AppendRsqrt(function, x, name, numerator);
    function.Entry!.Append(new IrRet(reciprocal));

    FpFastMath.Run(function, IrFastMathFlags.Fast);

    Assert.That(LlvmEmitter.Emit(function), Does.Contain("\"reciprocal-estimates\"=\"divd\""));
  }

  [Test]
  public void GivenExtendedPrecisionRsqrt_ThenNoEstimateIsRequested() {
    var x = new IrArgument(IrType.F80, 0, "x");
    var function = new IrFunction("f", IrType.F80, [x]);
    function.CreateBlock("entry");
    var reciprocal = AppendRsqrt(function, x, "llvm.sqrt.f80");
    function.Entry!.Append(new IrRet(reciprocal));

    FpFastMath.Run(function, IrFastMathFlags.Fast);

    Assert.That(LlvmEmitter.Emit(function), Does.Not.Contain("reciprocal-estimates"));
  }

  [Test]
  public void GivenRootWithoutItsOwnContract_ThenNoSquareRootEstimateIsRequested() {
    var x = new IrArgument(IrType.F64, 0, "x");
    var function = new IrFunction("f", IrType.F64, [x]);
    function.CreateBlock("entry");
    var reciprocal = AppendRsqrt(function, x, "llvm.sqrt.f64");
    function.Entry!.Append(new IrRet(reciprocal));
    FpFastMath.Run(function, IrFastMathFlags.Fast);
    ((IrCall)reciprocal.Rhs).FastMathFlags &= ~IrFastMathFlags.AllowContract;

    Assert.That(LlvmEmitter.Emit(function), Does.Contain("\"reciprocal-estimates\"=\"divd\""));
  }
}
