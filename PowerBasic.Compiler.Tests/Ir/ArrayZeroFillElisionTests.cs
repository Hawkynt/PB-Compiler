using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class ArrayZeroFillElisionTests {

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static IrModule Lower(string body) {
    var module = IrLowering.TryLowerModule(Bind(body));
    Assert.That(module, Is.Not.Null);
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  private static string RuntimeName(IrCall call) => (call.Callee as IrFunction)?.Name ?? string.Empty;

  [Test]
  public void Run_GivenImmediateCompleteNumericFill_ThenUsesNoZeroAllocator() {
    var module = Lower("""
      DIM n AS INTEGER
      DIM i AS INTEGER
      INPUT "", n
      DIM a%(1 TO n)
      FOR i = 1 TO n
        a%(i) = i * 3
      NEXT i
      PRINT a%(1); a%(n)
      END
      """);

    Assert.That(ArrayZeroFillElision.Run(module), Is.EqualTo(1));

    var calls = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName).ToList();
    Assert.Multiple(() => {
      Assert.That(calls, Does.Contain("rt_arr_alloc_nz"));
      Assert.That(calls, Does.Not.Contain("rt_arr_alloc"));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Standard_GivenImmediateCompleteNumericFill_ThenRunsO0068BeforeMem2Reg() {
    var module = Lower("""
      DIM n AS INTEGER
      DIM i AS INTEGER
      INPUT "", n
      DIM a%(1 TO n)
      FOR i = 1 TO n
        a%(i) = i
      NEXT i
      PRINT a%(n)
      END
      """);

    IrMiddleEndPipeline.Standard().RunOnModule(module);

    var calls = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName).ToList();
    Assert.That(calls, Does.Contain("rt_arr_alloc_nz"));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("FOR i = 2 TO n\n  a%(i) = i\nNEXT i", TestName = "different-lower-bound")]
  [TestCase("FOR i = 1 TO n - 1\n  a%(i) = i\nNEXT i", TestName = "different-upper-bound")]
  [TestCase("FOR i = 1 TO n STEP 2\n  a%(i) = i\nNEXT i", TestName = "non-unit-step")]
  [TestCase("FOR i = 1 TO n\n  a%(i) = a%(i) + 1\nNEXT i", TestName = "reads-array")]
  [TestCase("FOR i = 1 TO n\n  a%(i) = i\n  a%(i) = i + 1\nNEXT i", TestName = "writes-twice")]
  [TestCase("FOR i = 1 TO n\n  IF i > 2 THEN a%(i) = i\nNEXT i", TestName = "conditional-write")]
  public void Run_GivenIncompleteOrObservableFill_ThenKeepsZeroingAllocator(string fill) {
    var module = Lower($"""
      DIM n AS INTEGER
      DIM i AS INTEGER
      INPUT "", n
      DIM a%(1 TO n)
      {fill}
      PRINT a%(1)
      END
      """);

    Assert.That(ArrayZeroFillElision.Run(module), Is.Zero);

    var calls = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName).ToList();
    Assert.Multiple(() => {
      Assert.That(calls, Does.Contain("rt_arr_alloc"));
      Assert.That(calls, Does.Not.Contain("rt_arr_alloc_nz"));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenStringArray_ThenKeepsPointerAllocator() {
    var module = Lower("""
      DIM n AS INTEGER
      DIM i AS INTEGER
      INPUT "", n
      DIM a$(1 TO n)
      FOR i = 1 TO n
        a$(i) = "x"
      NEXT i
      PRINT a$(1)
      END
      """);

    Assert.That(ArrayZeroFillElision.Run(module), Is.Zero);

    var calls = module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName).ToList();
    Assert.Multiple(() => {
      Assert.That(calls, Does.Contain("rt_arr_alloc_ptr"));
      Assert.That(calls, Does.Not.Contain("rt_arr_alloc_nz"));
    });
  }

  [TestCase("FOR i% = 0 TO 7\n  a%(i%) = i%\nNEXT i%")]
  [TestCase("FOR i% = 7 TO 0 STEP -1\n  a%(i%) = i%\nNEXT i%")]
  [TestCase("FOR i% = 0 TO 3\n  a%(i%) = i%\n  a%(7 - i%) = i%\nNEXT i%")]
  [TestCase("FOR i% = 0 TO 6 STEP 2\n  a%(i%) = i%\n  a%(i% + 1) = i%\nNEXT i%")]
  [TestCase("FOR i% = 0 TO 7\n  IF i% < 4 THEN\n    a%(i%) = 1\n  ELSE\n    a%(i%) = 2\n  END IF\nNEXT i%")]
  [TestCase("IF flag% THEN\n  FOR i% = 0 TO 7\n    a%(i%) = i%\n  NEXT i%\nELSE\n  FOR i% = 7 TO 0 STEP -1\n    a%(i%) = i%\n  NEXT i%\nEND IF")]
  public void Run_GivenFixedArrayCoverage_ThenFrameAndDynamicZeroingCanBeElided(string fill) {
    var staticModule = Lower($"""
      DIM a%(0 TO 7), i%, flag%, scratch%
      scratch% = 42
      {fill}
      PRINT a%(0); a%(7); scratch%
      END
      """);
    var main = staticModule.FindFunction("main")!;
    var slot = main.AllInstructions.OfType<IrAlloca>().Single(a => a.Count == 8);
    Assert.That(IrSlotInitialization.NeedingZeroStart(main), Does.Contain(slot), "before optimization");
    Assert.That(ArrayZeroFillElision.Run(staticModule), Is.EqualTo(1));
    Assert.That(IrSlotInitialization.NeedingZeroStart(main), Does.Not.Contain(slot));
    Assert.That(ArrayZeroFillElision.Run(staticModule), Is.Zero, "proof is idempotent");
    Assert.That(IrVerifier.Verify(staticModule), Is.Empty);

    var dynamicModule = Lower($"""
      REDIM a%(0 TO 7)
      DIM i%, flag%, scratch%
      scratch% = 42
      {fill}
      PRINT a%(0); a%(7); scratch%
      END
      """);
    Assert.That(ArrayZeroFillElision.Run(dynamicModule), Is.EqualTo(1));
    var calls = dynamicModule.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName);
    Assert.That(calls, Does.Contain("rt_arr_alloc_nz"));
    Assert.That(IrVerifier.Verify(dynamicModule), Is.Empty);
  }

  [TestCase("FOR i% = 0 TO 6\n  a%(i%) = i%\nNEXT i%")]
  [TestCase("FOR i% = 0 TO 7 STEP 2\n  a%(i%) = i%\nNEXT i%")]
  [TestCase("FOR i% = 0 TO 7\n  a%(i%) = a%(i%) + 1\nNEXT i%")]
  [TestCase("IF flag% THEN\n  FOR i% = 0 TO 7\n    a%(i%) = i%\n  NEXT i%\nEND IF")]
  [TestCase("FOR i% = 0 TO 7\n  a%(i%) = i%\n  i% = i% + 1\nNEXT i%")]
  public void Run_GivenFixedArrayWithPossibleUnwrittenRead_ThenKeepsZeroing(string fill) {
    var staticModule = Lower($"""
      DIM a%(0 TO 7), i%, flag%
      {fill}
      PRINT a%(7)
      END
      """);
    var main = staticModule.FindFunction("main")!;
    var slot = main.AllInstructions.OfType<IrAlloca>().Single(a => a.Count == 8);
    Assert.That(ArrayZeroFillElision.Run(staticModule), Is.Zero);
    Assert.That(IrSlotInitialization.NeedingZeroStart(main), Does.Contain(slot));

    var dynamicModule = Lower($"""
      REDIM a%(0 TO 7)
      DIM i%, flag%
      {fill}
      PRINT a%(7)
      END
      """);
    Assert.That(ArrayZeroFillElision.Run(dynamicModule), Is.Zero);
    Assert.That(dynamicModule.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName),
      Does.Contain("rt_arr_alloc"));
  }

  [TestCase("n = n - 1\nFOR i = 1 TO n\n  a%(i) = i\nNEXT i")]
  [TestCase("FOR i = 1 TO n\n  a%(i) = i\n  i = i + 1\nNEXT i")]
  public void Run_GivenRuntimeBoundsOrCounterChanged_ThenKeepsZeroing(string fill) {
    var module = Lower($"""
      DIM n AS INTEGER
      DIM i AS INTEGER
      INPUT "", n
      DIM a%(1 TO n)
      {fill}
      PRINT a%(1)
      END
      """);
    Assert.That(ArrayZeroFillElision.Run(module), Is.Zero);
    Assert.That(module.FindFunction("main")!.AllInstructions.OfType<IrCall>().Select(RuntimeName),
      Does.Contain("rt_arr_alloc"));
  }
}
