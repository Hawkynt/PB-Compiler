using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StorageNarrowingLayoutTests {

  [TestCase(8, -128, 127, 8, true)]
  [TestCase(8, 0, 255, 8, false)]
  [TestCase(16, 0, 255, 16, false)]
  [TestCase(8, -129, 127, 16, true)]
  public void O0057_PrivateArray_NarrowsEveryElementWithoutChangingArithmetic(
      int floor, int first, int second, int bits, bool signed) {
    var fn = new IrFunction("f", IrType.I32);
    var entry = fn.CreateBlock("entry");
    var array = entry.Append(new IrAlloca(IrType.I32) { Count = 4, Name = "values" });
    var a = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 0), IrType.I32));
    var b = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 12)));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, first), a));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, second), b));
    var load = entry.Append(new IrLoad(IrType.I32, b));
    var sum = entry.Append(new IrBinary(IrBinaryOp.Add, load, new IrConstantInt(IrType.I32, 1)));
    entry.Append(new IrRet(sum));

    Assert.That(StorageNarrowing.Run(fn, floor), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var narrowed = entry.Instructions.OfType<IrAlloca>().Single();
    Assert.That(narrowed.Count, Is.EqualTo(4));
    Assert.That(narrowed.Allocated, Is.EqualTo(IrType.Integer(bits, signed)));
    Assert.That(entry.Instructions.OfType<IrGep>().All(g => g.ElementType == narrowed.Allocated), Is.True);
    Assert.That(sum.Lhs, Is.TypeOf<IrCast>());
    Assert.That(((IrCast)sum.Lhs).Op, Is.EqualTo(signed ? IrCastOp.SExt : IrCastOp.ZExt));
    Assert.That(sum.Type, Is.EqualTo(IrType.I32));
  }

  [TestCase("out-of-bounds")]
  [TestCase("unaligned")]
  [TestCase("escape")]
  [TestCase("mixed-width")]
  [TestCase("unknown-value")]
  public void O0057_UnprovenLayoutOrValue_LeavesArrayUnchanged(string reason) {
    var input = new IrArgument(IrType.I32, 0, "input");
    var fn = new IrFunction("f", IrType.I32, [input]);
    var entry = fn.CreateBlock("entry");
    var array = entry.Append(new IrAlloca(IrType.I32) { Count = 4 });
    var offset = reason == "out-of-bounds" ? 16 : reason == "unaligned" ? 1 : 4;
    var element = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, offset)));
    entry.Append(new IrStore(reason == "unknown-value" ? input : new IrConstantInt(IrType.I32, 7), element));
    if (reason == "escape")
      entry.Append(new IrCast(IrCastOp.PtrToInt, element, IrType.I32));
    if (reason == "mixed-width")
      entry.Append(new IrLoad(IrType.I16, element));
    var load = entry.Append(new IrLoad(IrType.I32, element));
    entry.Append(new IrRet(load));

    Assert.That(StorageNarrowing.Run(fn, 8), Is.Zero);
    Assert.That(array.Allocated, Is.EqualTo(IrType.I32));
    Assert.That(entry.Instructions.OfType<IrAlloca>().Single(), Is.SameAs(array));
  }

  [TestCase(false, false)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void O0057_GlobalLayout_RequiresOwnershipAndEveryStoreToFit(bool ownsLayout, bool unknownStore) {
    var module = new IrModule("test") { OwnsGlobalStorageLayout = ownsLayout };
    var global = module.AddGlobal(new IrGlobalVariable("shared", IrType.I32));
    var writer = module.AddFunction(new IrFunction("writer", IrType.Void));
    var write = writer.CreateBlock("entry");
    write.Append(new IrStore(new IrConstantInt(IrType.I32, -128), global));
    write.Append(new IrRet());
    var input = new IrArgument(IrType.I32, 0, "input");
    var reader = module.AddFunction(new IrFunction("reader", IrType.I32, [input]));
    var read = reader.CreateBlock("entry");
    read.Append(new IrStore(unknownStore ? input : new IrConstantInt(IrType.I32, 127), global));
    var load = read.Append(new IrLoad(IrType.I32, global));
    read.Append(new IrRet(load));

    var expected = ownsLayout && !unknownStore;
    Assert.That(StorageNarrowing.RunGlobals(module, 8), Is.EqualTo(expected ? 1 : 0));
    Assert.That(module.Globals.Single().ValueType, Is.EqualTo(expected ? IrType.I8 : IrType.I32));
    Assert.That(IrVerifier.Verify(writer), Is.Empty);
    Assert.That(IrVerifier.Verify(reader), Is.Empty);
  }

  [TestCase(1.5, true)]
  [TestCase(16777217.0, false)]
  public void O0057_FloatArray_RequiresExactRoundTrip(double value, bool expected) {
    var fn = new IrFunction("f", IrType.F64);
    var entry = fn.CreateBlock("entry");
    var array = entry.Append(new IrAlloca(IrType.F64) { Count = 2 });
    var element = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 1), IrType.F64));
    entry.Append(new IrStore(new IrConstantFloat(IrType.F64, value), element));
    var load = entry.Append(new IrLoad(IrType.F64, element));
    entry.Append(new IrRet(load));

    Assert.That(StorageNarrowing.Run(fn), Is.EqualTo(expected ? 1 : 0));
    Assert.That(entry.Instructions.OfType<IrAlloca>().Single().Allocated,
      Is.EqualTo(expected ? IrType.F32 : IrType.F64));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
