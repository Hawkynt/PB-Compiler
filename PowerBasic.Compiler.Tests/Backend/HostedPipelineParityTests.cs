using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The hosted pipeline gives x86-32 and x64 the passes the native one gives x86-16 and the 6502:
/// SELECT CASE re-formed as a switch (for every hosted writer), and on the portable runtime the
/// constant-needle INSTR searches and constant PRINT rendering. The C writer, whose runtime has no
/// such searches, keeps the generic routine.
/// </summary>
[TestFixture]
public sealed class HostedPipelineParityTests {

  private static IrModule Compile(string source, IrBackendTarget target, bool optimize = true, bool parallelLoops = false) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var compiled = IrBackendModule.TryCompile(model, new IrBackendOptions {
      Target = target,
      Optimize = optimize,
      RecoverIntegerArithmetic = optimize,
      PrepareParallelLoops = parallelLoops,
      PortableRuntimeHeapBytes = target is IrBackendTarget.X86_32 or IrBackendTarget.X64 ? 1 << 16 : null,
    }, out var declined);
    Assert.That(compiled, Is.Not.Null, declined);
    return compiled!.Module;
  }

  [TestCase(IrBackendTarget.C, false)]
  [TestCase(IrBackendTarget.C, true)]
  [TestCase(IrBackendTarget.Llvm, false)]
  [TestCase(IrBackendTarget.Llvm, true)]
  public void Compile_GivenLongPrefixScan_ThenVersionsOnlyWithIntegerRecovery(
      IrBackendTarget target, bool optimize) {
    // $COMPAT pb35 keeps PB's float promotion of 'LONG + LONG' (pb36 adds them as integers, which
    // needs no recovery and versions either way - see the test below)
    const string source = """
      $COMPAT pb35
      DIM i&, a&(0 TO 1025), t&(0 TO 1025)
      t&(0) = 7
      FOR i& = 1 TO 1025
        t&(i&) = t&(i& - 1) + a&(i&)
      NEXT
      PRINT t&(1025)
      """;
    var sequential = Compile(source, target, optimize);
    var parallel = Compile(source, target, optimize, parallelLoops: true);
    Assert.That(Callees(sequential, "main"), Has.None.EqualTo("rt_parallel_scan"));
    if (optimize)
      Assert.That(Callees(parallel, "main"), Has.Some.EqualTo("rt_parallel_scan"),
        () => DescribeScanInput(source, optimize) + "\nFinal IR:\n" + IrPrinter.Print(parallel));
    else
      Assert.That(Callees(parallel, "main"), Has.None.EqualTo("rt_parallel_scan"),
        "without integer recovery, the source expression still contains FP arithmetic");
    Assert.That(IrVerifier.Verify(parallel), Is.Empty);
  }

  [TestCase(IrBackendTarget.C, false)]
  [TestCase(IrBackendTarget.C, true)]
  [TestCase(IrBackendTarget.Llvm, false)]
  [TestCase(IrBackendTarget.Llvm, true)]
  public void Compile_GivenPb36LongPrefixScan_ThenItVersionsWithoutRecovery(IrBackendTarget target, bool optimize) {
    const string source = """
      DIM i&, a&(0 TO 1025), t&(0 TO 1025)
      t&(0) = 7
      FOR i& = 1 TO 1025
        t&(i&) = t&(i& - 1) + a&(i&)
      NEXT
      PRINT t&(1025)
      """;
    var parallel = Compile(source, target, optimize, parallelLoops: true);
    Assert.That(Callees(parallel, "main"), Has.Some.EqualTo("rt_parallel_scan"));
    Assert.That(IrVerifier.Verify(parallel), Is.Empty);
  }

  [TestCase(IrBackendTarget.C, false)]
  [TestCase(IrBackendTarget.C, true)]
  [TestCase(IrBackendTarget.Llvm, false)]
  [TestCase(IrBackendTarget.Llvm, true)]
  public void Compile_GivenIntegerOnlyPrefixScan_ThenHostedOptInVersionsTheForLoop(
      IrBackendTarget target, bool optimize) {
    // QUAD subtraction remains integral even without recovery; XOR never
    // promotes the LONG values to floating point.
    const string source = """
      DIM i&&, a&(0 TO 1025), t&(0 TO 1025)
      t&(0) = 7
      FOR i&& = 1 TO 1025
        t&(i&&) = t&(i&& - 1) XOR a&(i&&)
      NEXT
      PRINT t&(1025)
      """;
    var sequential = Compile(source, target, optimize);
    var parallel = Compile(source, target, optimize, parallelLoops: true);
    Assert.That(Callees(sequential, "main"), Has.None.EqualTo("rt_parallel_scan"));
    Assert.That(Callees(parallel, "main"), Has.Some.EqualTo("rt_parallel_scan"),
      () => DescribeScanInput(source, optimize) + "\nFinal IR:\n" + IrPrinter.Print(parallel));
    Assert.That(IrVerifier.Verify(parallel), Is.Empty);
  }

  private static string DescribeScanInput(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    var module = IrLowering.TryLowerModule(model, flatArrayDescriptors: true, out var declined);
    if (module is null)
      return declined ?? "Lowering declined";
    var function = module.FindFunction("main")!;
    if (optimize)
      IntegerRecovery.Run(function);
    Mem2Reg.Run(function);
    InstCombine.RunForFaithfulSelection(function);
    Dce.Run(function);
    SimplifyCfg.Run(function);
    var facts = function.Blocks.Select(block => IrLoopDependenceAnalysis.Analyze(function, block))
      .OfType<IrLoopDependenceInfo>()
      .Select(info => $"{info.Header.Label}: trips={info.Trips}, complete={info.IsComplete}, "
        + $"accesses={info.Accesses.Count}, dependences={info.Dependences.Count}");
    return "Prepared IR:\n" + IrPrinter.Print(function) + "\nDependences:\n" + string.Join("\n", facts);
  }

  private static IEnumerable<string> Callees(IrModule module, string function)
    => module.FindFunction(function)!.AllInstructions.OfType<IrCall>().Select(call => call.Callee).OfType<IrFunction>().Select(callee => callee.Name);

  private const string SelectProgram = """
    INPUT k%
    SELECT CASE k%
      CASE 1: PRINT "one"
      CASE 2: PRINT "two"
      CASE 3: PRINT "three"
      CASE 4: PRINT "four"
      CASE ELSE: PRINT "many"
    END SELECT
    """;

  [TestCase(IrBackendTarget.X64)]
  [TestCase(IrBackendTarget.X86_32)]
  [TestCase(IrBackendTarget.C)]
  [TestCase(IrBackendTarget.Llvm)]
  public void Compile_GivenASelectCase_ThenEveryHostedTargetSeesOneSwitch(IrBackendTarget target) {
    var module = Compile(SelectProgram, target);

    Assert.That(module.FindFunction("main")!.AllInstructions.OfType<IrSwitch>().Count(), Is.EqualTo(1));
  }

  [Test]
  public void Compile_GivenAConstantNeedle_ThenThePortableRuntimeSearchIsCalled() {
    var native = Compile("INPUT s$\nPRINT INSTR(s$, \"needle\")\n", IrBackendTarget.X64);
    var c = Compile("INPUT s$\nPRINT INSTR(s$, \"needle\")\n", IrBackendTarget.C);

    Assert.Multiple(() => {
      Assert.That(Callees(native, "main"), Has.Some.StartsWith("rt_instr_"));
      Assert.That(Callees(native, "main"), Has.None.EqualTo("rt_str_instr"));
      Assert.That(Callees(c, "main"), Has.Some.EqualTo("rt_str_instr"), "pbc_rt.h has no constant-needle search");
    });
  }

  [Test]
  public void Compile_GivenAConstantNumericPrint_ThenX64PrintsTheRenderedText() {
    var module = Compile("PRINT 6 * 7\n", IrBackendTarget.X64);
    var print = module.FindFunction("main")!.AllInstructions.OfType<IrCall>()
      .Single(call => call.Callee is IrFunction { Name: "rt_print_str" });

    Assert.That(((IrGlobalVariable)print.Args.First()).Bytes, Is.EqualTo(" 42 "u8.ToArray()),
      "the number printer is gone and its text is a literal");
  }
}
