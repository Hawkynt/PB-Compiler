using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class TypeBasedAliasAnalysisTests {

  private static IrGep Address(IrValue root, IrType? element) =>
    new(root, new IrArgument(IrType.I32, 2, "index")) { CheckedArrayElementType = element };

  [Test]
  public void Alias_GivenIncompatibleCheckedElementsWithUnknownRoots_ThenNoAliasInEitherOrder() {
    var first = Address(new IrArgument(IrType.Ptr, 0), IrType.I16);
    var second = Address(new IrArgument(IrType.Ptr, 1), IrType.F32);
    var identities = new IrPointerIdentityAnalysis();

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, second, IrType.F32), Is.EqualTo(IrAliasResult.NoAlias));
      Assert.That(IrAliasAnalysis.Alias(second, IrType.F32, first, IrType.I16, identities),
        Is.EqualTo(IrAliasResult.NoAlias));
    });
  }

  [Test]
  public void Alias_GivenCompatibleOrUnprovenElements_ThenMayAlias() {
    var first = Address(new IrArgument(IrType.Ptr, 0), IrType.I16);
    var root = new IrArgument(IrType.Ptr, 1);
    var unsigned = Address(root, IrType.U16);
    var unknown = Address(root, null);
    var floats = Address(root, IrType.F32);
    var rawBytes = Address(root, IrType.I8);
    var scaled = new IrGep(root, IrBuilder.ConstI32(1), IrType.F32);
    var far = new IrFarPtr(IrBuilder.ConstI32(1), IrBuilder.ConstI32(2));

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, unsigned, IrType.U16), Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, unknown, IrType.F32), Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, scaled, IrType.F32), Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, rawBytes, IrType.I8), Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, floats, IrType.I32), Is.EqualTo(IrAliasResult.MayAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, far, IrType.F32), Is.EqualTo(IrAliasResult.MayAlias));
    });
  }

  [Test]
  public void Alias_GivenKnownOverlappingRanges_ThenAddressFactsTakePrecedence() {
    var root = new IrAlloca(IrType.I8) { Count = 8 };
    var first = new IrGep(root, IrBuilder.ConstI32(0)) { CheckedArrayElementType = IrType.I16 };
    var second = new IrGep(root, IrBuilder.ConstI32(1)) { CheckedArrayElementType = IrType.F32 };

    Assert.Multiple(() => {
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, second, IrType.F32), Is.EqualTo(IrAliasResult.PartialAlias));
      Assert.That(IrAliasAnalysis.Alias(first, IrType.I16, first, IrType.F32), Is.EqualTo(IrAliasResult.MustAlias));
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Lower_GivenOrdinaryDynamicArrays_ThenOnlyCheckedAccessesProveTheirType(bool checkBounds) {
    var source = (checkBounds ? "$ERROR BOUNDS ON\n" : "") + """
      REDIM a%(1 TO 5)
      REDIM b!(1 TO 5)
      i% = 2
      a%(i%) = 7
      b!(i%) = 2.0
      END
      """;
    var module = IrLowering.TryLowerModule(Bind(Dialect.Pb35, source), out var why);
    Assert.That(module, Is.Not.Null, why);
    var stores = module!.Functions.First(f => f.Name == "main").AllInstructions
      .OfType<IrStore>().Where(s => s.Pointer is IrGep { Type.IsFarPointer: true }).ToArray();
    Assert.That(stores, Has.Length.EqualTo(2));

    var first = stores[0];
    var second = stores[1];
    Assert.That(IrAliasAnalysis.Alias(first.Pointer, first.Value.Type, second.Pointer, second.Value.Type),
      Is.EqualTo(checkBounds ? IrAliasResult.NoAlias : IrAliasResult.MayAlias));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void ClobberWalker_GivenTypedOrOpaqueStore_ThenOnlyDisjointStoreIsSkipped(bool marked) {
    var first = new IrArgument(IrType.Ptr, 0);
    var second = new IrArgument(IrType.Ptr, 1);
    var index = new IrArgument(IrType.I32, 2);
    var fn = new IrFunction("f", IrType.I16, [first, second, index]);
    var entry = fn.CreateBlock("entry");
    var b = new IrBuilder(entry);
    var a = entry.Append(new IrGep(first, index) { CheckedArrayElementType = IrType.I16 });
    var f = entry.Append(new IrGep(second, index) { CheckedArrayElementType = marked ? IrType.F32 : null });
    var initial = b.Store(IrBuilder.ConstInt(IrType.I16, 7), a);
    var intervening = b.Store(new IrConstantFloat(IrType.F32, 2), f);
    var read = b.Load(IrType.I16, a);
    b.Ret(read);

    var memory = IrMemorySsa.Build(fn);

    Assert.That(memory.GetClobberingAccess(read), Is.SameAs(memory.AccessFor(marked ? initial : intervening)));
  }

  private static SemanticModel Bind(Dialect dialect, string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  [Category("Slow")]
  public void Run_GivenMixedArrayTypes_ThenOptimizerModesAgree(Dialect dialect) {
    const string source = """
      10 DIM A%(3), B!(3)
      20 FOR I% = 1 TO 3
      30 A%(I%) = I% + 19
      40 B!(I%) = I%
      50 NEXT I%
      60 PRINT A%(1) + A%(3)
      70 PRINT B!(2)
      80 END
      """;
    var baseline = new CodeGenerator(Bind(dialect, source)) { Optimize = false };
    var optimized = new CodeGenerator(Bind(dialect, source)) { Optimize = true };
    var baselineImage = baseline.EmitExecutable();
    var optimizedImage = optimized.EmitExecutable();
    Assert.That(baseline.Errors, Is.Empty);
    Assert.That(optimized.Errors, Is.Empty);
    var expected = Cpu8086.Run(baselineImage);
    var actual = Cpu8086.Run(optimizedImage);

    Assert.Multiple(() => {
      Assert.That(expected.ExitCode, Is.Zero);
      Assert.That(actual.ExitCode, Is.Zero);
      Assert.That(expected.Output, Does.Contain("42"));
      Assert.That(actual.Output, Is.EqualTo(expected.Output));
    });
  }
}
