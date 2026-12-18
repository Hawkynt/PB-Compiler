using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class PointerFieldCompressionTests {

  [TestCase(32, false)]
  [TestCase(32, true)]
  [TestCase(64, true)]
  public void PrivateRecord_GivenSameRegionField_ThenShrinksAndPreservesNeighbor(int pointerBits, bool isArray) {
    var (fn, records, scalar) = BuildRecord(pointerBits, isArray, "valid");
    Assert.That(PointerCompression.Run(fn, pointerBits), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.AllInstructions.Contains(records), Is.False);
    var packed = fn.AllInstructions.OfType<IrAlloca>().Single(a => a.Name == "records.compressed");
    Assert.That(packed.Count, Is.EqualTo(isArray ? 16 : 4));
    Assert.That(packed.Allocated, Is.EqualTo(IrType.I8));
    Assert.That(scalar.Pointer, Is.TypeOf<IrGep>());
    Assert.That(((IrGep)scalar.Pointer).BasePtr, Is.SameAs(packed));
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Any(l => l.Type == IrType.U16), Is.True);
    Assert.That(fn.AllInstructions.OfType<IrStore>().Any(s =>
      s.Value is IrConstantInt { ZeroExtended: 0 } c && c.Type == IrType.U16), Is.True);
    Assert.That(fn.AllInstructions.OfType<IrSelect>().Any(s => s.Type == IrType.Ptr), Is.True);
    Assert.That(PointerCompression.Run(fn, pointerBits), Is.Zero);
  }

  [TestCase("overlap")]
  [TestCase("mixed-region")]
  [TestCase("outside-region")]
  [TestCase("unknown-index")]
  [TestCase("escape")]
  [TestCase("unknown-pointer")]
  public void PrivateRecord_GivenUnprovenLayout_ThenLeavesOriginalStorage(string scenario) {
    var (fn, records, _) = BuildRecord(32, true, scenario);
    Assert.That(PointerCompression.Run(fn, 32), Is.Zero);
    Assert.That(fn.AllInstructions.Contains(records), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(fn.AllInstructions.OfType<IrAlloca>().Any(a => a.Name == "records.compressed"), Is.False);
  }

  [Test]
  public void PrivateRecord_GivenNearTarget_ThenLeavesOriginalStorage() {
    var (fn, records, _) = BuildRecord(16, true, "valid");
    Assert.That(PointerCompression.Run(fn, 16), Is.Zero);
    Assert.That(fn.AllInstructions.Contains(records), Is.True);
  }

  private static (IrFunction Function, IrAlloca Records, IrStore Scalar) BuildRecord(
      int pointerBits, bool isArray, string scenario) {
    var index = new IrArgument(IrType.I32, 0, "index");
    var unknown = new IrArgument(IrType.Ptr, 1, "unknown");
    var fn = new IrFunction("f", IrType.Ptr, [index, unknown]);
    var entry = fn.CreateBlock("entry");
    var region = entry.Append(new IrAlloca(IrType.I16) { Count = 16, Name = "nodes" });
    var other = entry.Append(new IrAlloca(IrType.I16) { Count = 16, Name = "other" });
    var width = pointerBits / 8;
    var stride = width + 2;
    var records = entry.Append(new IrAlloca(IrType.I8) { Count = stride * (isArray ? 4 : 1), Name = "records" });
    IrValue offset = new IrConstantInt(IrType.I32, 0);
    if (isArray) {
      IrValue bounded = scenario == "unknown-index" ? index
        : entry.Append(new IrBinary(IrBinaryOp.And, index, new IrConstantInt(IrType.I32, 3)));
      offset = entry.Append(new IrBinary(IrBinaryOp.Mul, bounded, new IrConstantInt(IrType.I32, stride)));
    }
    var slot = entry.Append(new IrGep(records, offset));
    var target = entry.Append(new IrGep(region,
      new IrConstantInt(IrType.I32, scenario == "outside-region" ? 16 : 5), IrType.I16));
    entry.Append(new IrStore(target, slot));
    entry.Append(new IrStore(new IrNullPtr(), slot));
    if (scenario == "mixed-region")
      entry.Append(new IrStore(entry.Append(new IrGep(other, new IrConstantInt(IrType.I32, 1), IrType.I16)), slot));
    if (scenario == "unknown-pointer")
      entry.Append(new IrStore(unknown, slot));
    if (scenario == "overlap")
      entry.Append(new IrStore(new IrConstantInt(IrType.I16, 9), slot));
    if (scenario == "escape")
      entry.Append(new IrStore(records, unknown));
    var scalarOffset = entry.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I32, width)));
    var scalarSlot = entry.Append(new IrGep(records, scalarOffset));
    var scalar = entry.Append(new IrStore(new IrConstantInt(IrType.I16, 42), scalarSlot));
    _ = entry.Append(new IrLoad(IrType.I16, scalarSlot));
    var loaded = entry.Append(new IrLoad(IrType.Ptr, slot));
    entry.Append(new IrRet(loaded));
    return (fn, records, scalar);
  }
}
