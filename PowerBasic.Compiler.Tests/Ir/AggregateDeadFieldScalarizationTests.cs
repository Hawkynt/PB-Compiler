using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AggregateDeadFieldScalarizationTests {

  private static IrModule Lower(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  private static IrModule Optimize(string source) {
    var module = Lower(source);
    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    return module;
  }

  [Test]
  public void Pipeline_GivenWholeRecordCopyWithUnobservedField_WhenOptimized_ThenDeadFieldDoesNotKeepCopyMaterialized() {
    var module = Optimize("""
      TYPE Trio
        A AS INTEGER
        B AS INTEGER
        C AS INTEGER
      END TYPE
      PRINT CopyLive%(3, 4)
      END
      FUNCTION CopyLive%(BYVAL x%, BYVAL z%)
        DIM source AS Trio
        DIM destination AS Trio
        source.A = x%
        source.C = z%
        destination = source
        CopyLive% = destination.A + destination.C
      END FUNCTION
      """);
    var copyLive = module.Functions.Single(f => f.Name.Equals("CopyLive", StringComparison.OrdinalIgnoreCase));

    Assert.Multiple(() => {
      Assert.That(copyLive.AllInstructions.OfType<IrCall>()
        .Any(c => c.Callee is IrFunction { Name: "llvm.memcpy.p0.p0.i32" }), Is.False);
      Assert.That(copyLive.AllInstructions.OfType<IrAlloca>()
        .Any(a => a.Allocated == IrType.I8 && a.Count == 6), Is.False);
      Assert.That(copyLive.AllInstructions.OfType<IrGep>(), Is.Empty);
      Assert.That(IrVerifier.Verify(copyLive), Is.Empty);
    });
  }

  [Test]
  public void BlockScalarization_GivenIncompleteLayoutAndEscapingDestination_WhenRun_ThenCopyRemainsWhole() {
    var module = Lower("""
      TYPE Trio
        A AS INTEGER
        B AS INTEGER
        C AS INTEGER
      END TYPE
      PRINT KeepCopy%(3, 4)
      END
      SUB Observe(r AS Trio)
        PRINT r.B
      END SUB
      FUNCTION KeepCopy%(BYVAL x%, BYVAL z%)
        DIM source AS Trio
        DIM destination AS Trio
        source.A = x%
        source.C = z%
        destination = source
        CALL Observe(destination)
        KeepCopy% = destination.A + destination.C
      END FUNCTION
      """);
    var keepCopy = module.Functions.Single(f => f.Name.Equals("KeepCopy", StringComparison.OrdinalIgnoreCase));

    var changes = AggregateBlockScalarization.Run(keepCopy);

    Assert.Multiple(() => {
      Assert.That(changes, Is.Zero);
      Assert.That(keepCopy.AllInstructions.OfType<IrCall>()
        .Any(c => c.Callee is IrFunction { Name: "llvm.memcpy.p0.p0.i32" }), Is.True);
      Assert.That(keepCopy.AllInstructions.OfType<IrAlloca>()
        .Count(a => a.Allocated == IrType.I8 && a.Count == 6), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(keepCopy), Is.Empty);
    });
  }

  [TestCase(true, 1)]
  [TestCase(false, 2)]
  public void BlockScalarization_GivenConditionalOverwrite_WhenRun_ThenOnlyMayLiveFieldsAreCopied(
      bool overwriteBothArms, int expectedLoads) {
    var otherArm = overwriteBothArms ? "destination.B = 8" : "destination.A = 8";
    var module = Lower($"""
      TYPE Pair
        A AS INTEGER
        B AS INTEGER
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y%)
        DIM source AS Pair
        DIM destination AS Pair
        source.A = x%
        source.B = y%
        destination = source
        IF x% = 0 THEN
          destination.B = 7
        ELSE
          {otherArm}
        END IF
        Probe% = destination.A + destination.B
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var copy = probe.AllInstructions.OfType<IrCall>().Single(IsCopy);
    var source = copy.Args.ToArray()[1];

    // Given a complete layout, B is dead at the copy only if both arms overwrite it.
    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(CountSourceLoads(probe, source), Is.EqualTo(expectedLoads));
      Assert.That(probe.AllInstructions.OfType<IrCall>().Any(IsCopy), Is.False);
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [Test]
  public void BlockScalarization_GivenTwoCopiesWithIncompleteLayout_WhenRun_ThenFirstSnapshotIsDead() {
    var module = Lower("""
      TYPE Pair
        A AS INTEGER
        B AS INTEGER
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y%)
        DIM first AS Pair
        DIM second AS Pair
        DIM destination AS Pair
        first.A = x%
        second.A = y%
        destination = first
        destination = second
        Probe% = destination.A
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var copies = probe.AllInstructions.OfType<IrCall>().Where(IsCopy).ToArray();
    Assert.That(copies, Has.Length.EqualTo(2));
    var first = copies[0].Args.ToArray()[1];
    var second = copies[1].Args.ToArray()[1];

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(2));
    Assert.Multiple(() => {
      Assert.That(CountSourceLoads(probe, first), Is.Zero);
      Assert.That(CountSourceLoads(probe, second), Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [Test]
  public void BlockScalarization_GivenReadOnBackedge_WhenRun_ThenPreviousSnapshotSurvives() {
    var module = Lower("""
      TYPE Pair
        A AS INTEGER
        B AS INTEGER
      END TYPE
      PRINT Probe%(3)
      END
      FUNCTION Probe%(BYVAL x%)
        DIM source AS Pair
        DIM destination AS Pair
        DIM i AS INTEGER
        source.A = x%
        destination.A = 0
        FOR i = 1 TO 3
          Probe% = Probe% + destination.A
          destination = source
        NEXT i
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var source = probe.AllInstructions.OfType<IrCall>().Single(IsCopy).Args.ToArray()[1];

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(CountSourceLoads(probe, source), Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [TestCase(true, 1)]
  [TestCase(false, 2)]
  public void BlockScalarization_GivenWholeRecordReader_WhenRun_ThenOnlyLiveOriginalFieldsAreCopied(
      bool overwrite, int expectedLoads) {
    var store = overwrite ? "destination.B = 7" : "";
    var module = Lower($"""
      TYPE Pair
        A AS INTEGER
        B AS INTEGER
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y%)
        DIM source AS Pair
        DIM destination AS Pair
        DIM expected AS Pair
        source.A = x%
        source.B = y%
        expected.A = x%
        expected.B = 7
        destination = source
        {store}
        IF destination = expected THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var source = probe.AllInstructions.OfType<IrCall>().Single(IsCopy).Args.ToArray()[1];

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(2));
    Assert.Multiple(() => {
      Assert.That(CountSourceLoads(probe, source), Is.EqualTo(expectedLoads));
      Assert.That(probe.AllInstructions.OfType<IrCall>()
        .Any(c => IsCopy(c) || c.Callee is IrFunction { Name: "rt_mem_compare" }), Is.False);
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void BlockScalarization_GivenUnprovenStringStorageAndWholeRecordReader_WhenRun_ThenOnlyUnreadSnapshotsDisappear(
      bool overwriteBeforeReader) {
    var laterCopy = overwriteBeforeReader ? "destination = second" : "";
    var module = Lower($"""
      TYPE Pair
        A AS INTEGER
        B AS STRING * 2
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y%)
        DIM first AS Pair
        DIM second AS Pair
        DIM destination AS Pair
        DIM expected AS Pair
        first.A = x%
        second.A = y%
        expected.A = y%
        destination = first
        {laterCopy}
        IF destination = expected THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var firstCopy = probe.AllInstructions.OfType<IrCall>().First(IsCopy);

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(overwriteBeforeReader ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(probe.AllInstructions.Contains(firstCopy), Is.EqualTo(!overwriteBeforeReader));
      Assert.That(probe.AllInstructions.OfType<IrCall>().Count(IsCopy), Is.EqualTo(1));
      Assert.That(probe.AllInstructions.OfType<IrCall>()
        .Any(c => c.Callee is IrFunction { Name: "rt_mem_compare" }), Is.True);
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void BlockScalarization_GivenUnobservedNumericFieldAndWholeReader_WhenRun_ThenLiveBytesAreCopied(
      bool overwriteBeforeReader) {
    var laterCopy = overwriteBeforeReader ? "destination = second" : "";
    var module = Lower($"""
      TYPE Pair
        A AS INTEGER
        B AS INTEGER
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y%)
        DIM first AS Pair
        DIM second AS Pair
        DIM destination AS Pair
        DIM expected AS Pair
        first.A = x%
        second.A = y%
        expected.A = y%
        destination = first
        {laterCopy}
        IF destination = expected THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var first = probe.AllInstructions.OfType<IrCall>().First(IsCopy).Args.ToArray()[1];

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(overwriteBeforeReader ? 3 : 2));
    Assert.Multiple(() => {
      Assert.That(CountSourceLoads(probe, first), Is.EqualTo(overwriteBeforeReader ? 0 : 3));
      Assert.That(probe.AllInstructions.OfType<IrCall>().Count(IsCopy), Is.Zero);
      Assert.That(probe.AllInstructions.OfType<IrCall>()
        .Any(c => c.Callee is IrFunction { Name: "rt_mem_compare" }), Is.False);
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  private static bool IsCopy(IrCall call) => call.Callee is IrFunction { Name: "llvm.memcpy.p0.p0.i32" };

  private static int CountSourceLoads(IrFunction fn, IrValue source)
    => fn.AllInstructions.OfType<IrLoad>().Count(load => ReferenceEquals(load.Pointer, source)
      || load.Pointer is IrGep gep && ReferenceEquals(gep.BasePtr, source));
}
