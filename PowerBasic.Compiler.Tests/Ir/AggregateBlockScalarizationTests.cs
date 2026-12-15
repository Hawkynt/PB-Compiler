using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AggregateBlockScalarizationTests {

  private static IrModule Lower(string source, Dialect dialect = Dialect.Pb35) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  private static IrModule Optimize(string source, Dialect dialect = Dialect.Pb35) {
    var module = Lower(source, dialect);
    var pipeline = IrMiddleEndPipeline.Standard();
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module!);
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  [Test]
  public void Pipeline_GivenByValRecordAliasedByAnotherParameter_WhenCopyScalarizes_ThenSnapshotLoadsStayAtEntry() {
    // Given a BYVAL record whose incoming pointer aliases a separate BYREF parameter at the call site.
    // The callee mutates the BYREF object before reading the BYVAL fields, so replacing the entry copy
    // with loads at the later field-use sites would be observably wrong.
    var module = Optimize("""
      TYPE Point
        X AS INTEGER
        Y AS INTEGER
      END TYPE
      SUB Change(q AS Point)
        q.X = 99
      END SUB
      DIM r AS Point
      r.X = 3
      r.Y = 4
      PRINT Snapshot%(r, r)
      END
      FUNCTION Snapshot%(BYVAL p AS Point, q AS Point)
        CALL Change(q)
        Snapshot% = p.X + p.Y
      END FUNCTION
      """);
    var snapshot = module.Functions.Single(f => f.Name.Equals("Snapshot", StringComparison.OrdinalIgnoreCase));
    var incoming = snapshot.Parameters[0];
    var instructions = snapshot.AllInstructions.ToList();
    var mutation = instructions.OfType<IrCall>().Single(c => c.Callee is IrFunction { Name: "Change" });
    var mutationIndex = instructions.IndexOf(mutation);
    var snapshotLoads = instructions.OfType<IrLoad>()
      .Where(load => ReferencesBase(load.Pointer, incoming))
      .ToList();

    // Then the block copy itself is gone, but its semantics are not: all four bytes are captured from
    // the incoming record before Change can mutate the aliased caller object, and the local packed
    // temporary is eliminated after those entry-point loads become SSA values.
    Assert.Multiple(() => {
      Assert.That(snapshot.AllInstructions.OfType<IrCall>().Any(c => c.Callee is IrFunction { Name: "llvm.memcpy.p0.p0.i32" }), Is.False);
      Assert.That(snapshot.AllInstructions.OfType<IrAlloca>().Any(a => a.Allocated == IrType.I8 && a.Count == 4), Is.False);
      Assert.That(snapshotLoads, Has.Count.EqualTo(2));
      Assert.That(snapshotLoads.All(load => instructions.IndexOf(load) < mutationIndex), Is.True);
    });
  }

  [Test]
  public void Pipeline_GivenAlignedLocalRecords_WhenOptimized_ThenPaddingDoesNotKeepBackingMaterialized() {
    var module = Optimize("""
      TYPE Aligned ALIGN 4
        A AS BYTE
        B AS LONG
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y&)
        DIM a AS Aligned
        DIM b AS Aligned
        a.A = x%
        a.B = y&
        b = a
        IF a = b THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """, Dialect.Pb36);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    Assert.Multiple(() => {
      Assert.That(probe.AllInstructions.OfType<IrCall>().Any(c => c.Callee is IrFunction {
        Name: "llvm.memcpy.p0.p0.i32" or "rt_mem_compare"
      }), Is.False);
      Assert.That(probe.AllInstructions.OfType<IrAlloca>()
        .Any(a => a.Allocated == IrType.I8 && a.Count == 8), Is.False);
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [Test]
  public void BlockScalarization_GivenByValAlignedRecord_WhenFieldsAreOverwritten_ThenPaddingStillSnapshots() {
    var module = Lower("""
      TYPE Aligned ALIGN 4
        A AS BYTE
        B AS LONG
      END TYPE
      DIM r AS Aligned
      PRINT Probe%(r, r, 3, 4)
      END
      FUNCTION Probe%(BYVAL p AS Aligned, q AS Aligned, BYVAL x%, BYVAL y&)
        p.A = x%
        p.B = y&
        IF p = q THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """, Dialect.Pb36);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var incoming = probe.Parameters[0];

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(2));
    var snapshotLoads = probe.AllInstructions.OfType<IrLoad>()
      .Where(load => ReferencesBase(load.Pointer, incoming)).ToList();
    Assert.Multiple(() => {
      Assert.That(snapshotLoads.Select(load => load.Type), Is.EqualTo(new[] { IrType.U8, IrType.U8, IrType.U8 }));
      Assert.That(snapshotLoads.Select(load => ((IrConstantInt)((IrGep)load.Pointer).ByteOffset).Value),
        Is.EqualTo(new long[] { 1, 2, 3 }));
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [Test]
  public void BlockScalarization_GivenNestedAlignedRecord_WhenCompared_ThenPaddingIsPreserved() {
    var module = Lower("""
      TYPE Inner ALIGN 4
        A AS BYTE
        B AS LONG
      END TYPE
      TYPE Outer
        Tag AS BYTE
        Item AS Inner
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y&)
        DIM a AS Outer
        DIM b AS Outer
        a.Tag = x%
        a.Item.A = x%
        a.Item.B = y&
        b = a
        IF a = b THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """, Dialect.Pb36);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var records = probe.AllInstructions.OfType<IrAlloca>().Where(a => a.Count == 9).ToList();
    Assert.That(records, Has.Count.EqualTo(2));
    Assert.That(records.All(a => a.AggregatePadding.SequenceEqual(new[] { (2, 5) })), Is.True);
    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(probe), Is.Empty);
    Assert.That(ScalarReplaceAggregates.Run(probe), Is.EqualTo(2));
    Assert.That(probe.AllInstructions.OfType<IrAlloca>().Any(a => a.Count == 9), Is.False);
    Assert.That(IrVerifier.Verify(probe), Is.Empty);
  }

  [Test]
  public void BlockScalarization_GivenOverlaidNestedPadding_WhenCompared_ThenGapIsNotAssumed() {
    var module = Lower("""
      TYPE Inner ALIGN 4
        A AS BYTE
        B AS LONG
      END TYPE
      TYPE Outer
        Item AS Inner
        AliasByte AS BYTE AT 1
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y&)
        DIM a AS Outer
        DIM b AS Outer
        a.Item.A = x%
        a.Item.B = y&
        b = a
        IF a = b THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """, Dialect.Pb36);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var records = probe.AllInstructions.OfType<IrAlloca>().Where(a => a.Count == 8).ToList();
    Assert.That(records, Has.Count.EqualTo(2));
    Assert.That(records.All(a => a.AggregatePadding.Count == 0), Is.True);
    Assert.That(AggregateBlockScalarization.Run(probe), Is.Zero);
    Assert.That(IrVerifier.Verify(probe), Is.Empty);
  }

  [TestCase(2)]
  [TestCase(6)]
  public void Lower_GivenNestedRecordArray_WhenPaddingIsBounded_ThenAdjacentGapsMerge(int count) {
    var size = 4 + 4 * count;
    var module = Lower($$"""
      TYPE Cell SIZE 4
        A AS BYTE AT 1
      END TYPE
      TYPE Container SIZE {{size}}
        Marker AS BYTE
        Items(0 TO {{count - 1}}) AS Cell AT 2
      END TYPE
      PRINT Probe%(3)
      END
      FUNCTION Probe%(BYVAL x%)
        DIM a AS Container
        a.Marker = x%
        Probe% = a.Marker
      END FUNCTION
      """, Dialect.Pb36);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var record = probe.AllInstructions.OfType<IrAlloca>().Single(a => a.Count == size);
    var expected = count == 2 ? new[] { (1, 3), (4, 7), (8, 12) } : new[] { (1, 2), (26, 28) };
    Assert.That(record.AggregatePadding, Is.EqualTo(expected));
  }

  [Test]
  public void BlockScalarization_GivenUnobservedNumericByValField_WhenCompared_ThenEntrySnapshotsItsBytes() {
    var module = Lower("""
      TYPE Pair
        A AS INTEGER
        B AS INTEGER
      END TYPE
      DIM r AS Pair
      PRINT Probe%(r, r, 3)
      END
      FUNCTION Probe%(BYVAL p AS Pair, q AS Pair, BYVAL x%)
        p.A = x%
        IF p = q THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    var incoming = probe.Parameters[0];

    Assert.That(AggregateBlockScalarization.Run(probe), Is.EqualTo(2));
    var snapshots = probe.AllInstructions.OfType<IrLoad>()
      .Where(load => ReferencesBase(load.Pointer, incoming)).ToList();
    Assert.Multiple(() => {
      Assert.That(snapshots.Select(load => load.Type), Is.EqualTo(new[] { IrType.U8, IrType.U8 }));
      Assert.That(snapshots.Select(load => ((IrConstantInt)((IrGep)load.Pointer).ByteOffset).Value),
        Is.EqualTo(new long[] { 2, 3 }));
      Assert.That(IrVerifier.Verify(probe), Is.Empty);
    });
  }

  [Test]
  public void BlockScalarization_GivenLargeDeclaredGap_WhenCompared_ThenBlockOperationRemains() {
    var module = Lower("""
      TYPE Reserved SIZE 64
        A AS INTEGER
      END TYPE
      PRINT Probe%(3, 4)
      END
      FUNCTION Probe%(BYVAL x%, BYVAL y%)
        DIM a AS Reserved
        DIM b AS Reserved
        a.A = x%
        b.A = y%
        IF a = b THEN Probe% = 1 ELSE Probe% = 0
      END FUNCTION
      """, Dialect.Pb36);
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));

    Assert.That(AggregateBlockScalarization.Run(probe), Is.Zero);
    Assert.That(probe.AllInstructions.OfType<IrCall>()
      .Any(c => c.Callee is IrFunction { Name: "rt_mem_compare" }), Is.True);
  }

  private static bool ReferencesBase(IrValue pointer, IrValue expected)
    => ReferenceEquals(pointer, expected)
       || pointer is IrGep gep && ReferenceEquals(gep.BasePtr, expected);
}
