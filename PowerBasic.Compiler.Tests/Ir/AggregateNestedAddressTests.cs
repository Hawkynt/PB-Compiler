using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AggregateNestedAddressTests {

  [Test]
  public void Run_GivenIndependentNestedConstantAddresses_WhenScalarized_ThenTypedSlotsReplaceBacking() {
    var fn = new IrFunction("probe", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var backing = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    var nested = builder.Gep(backing, IrBuilder.ConstI32(2));
    var field = builder.Gep(nested, IrBuilder.ConstI32(2));
    builder.Store(new IrConstantInt(IrType.I16, 7), field);
    builder.Store(new IrConstantInt(IrType.I32, 9), backing);
    builder.Ret(builder.Load(IrType.I16, field));

    Assert.That(ScalarReplaceAggregates.Run(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrGep>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrAlloca>().Select(a => a.Allocated),
        Is.EquivalentTo(new[] { IrType.I16, IrType.I32 }));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenFixedStrideAndIdentityCast_WhenScalarized_ThenBothPathsNameOneSlot() {
    var fn = new IrFunction("probe", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var backing = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    var cast = builder.Cast(IrCastOp.BitCast, backing, IrType.Ptr);
    var indexed = builder.Gep(cast, IrBuilder.ConstI32(2), IrType.I16);
    var bytes = builder.Gep(backing, IrBuilder.ConstI32(4));
    builder.Store(new IrConstantInt(IrType.I16, 7), indexed);
    builder.Ret(builder.Load(IrType.I16, bytes));

    Assert.That(ScalarReplaceAggregates.Run(fn), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrGep>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrCast>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrAlloca>().Single().Allocated, Is.EqualTo(IrType.I16));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase("unknown-stride")]
  [TestCase("overflow")]
  [TestCase("address-space")]
  public void Run_GivenUnprovenAddressTransformation_WhenScalarized_ThenBackingRemains(string reason) {
    var fn = new IrFunction("probe", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var backing = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    IrValue address = reason switch {
      "unknown-stride" => builder.Gep(backing, IrBuilder.ConstI32(1), IrType.Ptr),
      "overflow" => builder.Gep(backing, new IrConstantInt(IrType.I64, long.MaxValue), IrType.I16),
      _ => builder.Cast(IrCastOp.BitCast, backing, IrType.FarPtr),
    };
    builder.Store(new IrConstantInt(IrType.I16, 7), address);
    builder.Ret(builder.Load(IrType.I16, address));

    Assert.That(ScalarReplaceAggregates.Run(fn), Is.Zero);
    Assert.That(fn.AllInstructions.Contains(backing), Is.True);
  }

  [TestCase("escape")]
  [TestCase("overlap")]
  [TestCase("outside")]
  public void Run_GivenUnprovenNestedAddress_WhenScalarized_ThenBackingRemains(string reason) {
    var fn = new IrFunction("probe", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var backing = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    var nested = builder.Gep(backing, IrBuilder.ConstI32(reason == "outside" ? 9 : 2));
    var field = builder.Gep(nested, IrBuilder.ConstI32(reason == "outside" ? -5 : 2));
    builder.Store(new IrConstantInt(IrType.I16, 7), field);
    if (reason == "escape") {
      var observer = new IrFunction("observe", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
      builder.Call(IrType.Void, observer, field);
    }
    if (reason == "overlap")
      builder.Store(new IrConstantInt(IrType.I32, 9), builder.Gep(backing, IrBuilder.ConstI32(3)));
    builder.Ret(builder.Load(IrType.I16, field));

    Assert.That(ScalarReplaceAggregates.Run(fn), Is.Zero);
    Assert.That(fn.AllInstructions.Contains(backing), Is.True);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenTransitiveOverlapAndSeparateField_WhenScalarized_ThenOnlyIndependentFieldMoves(bool escapes) {
    var fn = new IrFunction("probe", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var backing = entry.Append(new IrAlloca(IrType.I8) { Count = 12 });
    var middle = builder.Gep(backing, IrBuilder.ConstI32(2));
    var last = builder.Gep(backing, IrBuilder.ConstI32(5));
    var separate = builder.Gep(backing, IrBuilder.ConstI32(8));
    builder.Store(new IrConstantInt(IrType.I32, 7), backing);
    builder.Store(new IrConstantInt(IrType.I32, 9), middle);
    builder.Store(new IrConstantInt(IrType.I16, 11), last);
    builder.Store(new IrConstantInt(IrType.I16, 13), separate);
    if (escapes) {
      var observer = new IrFunction("observe", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
      builder.Call(IrType.Void, observer, middle);
    }
    var load = builder.Load(IrType.I16, separate);
    builder.Ret(load);

    Assert.That(ScalarReplaceAggregates.Run(fn), Is.EqualTo(escapes ? 0 : 1));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.Contains(backing), Is.True);
      Assert.That(fn.AllInstructions.Contains(middle), Is.True);
      Assert.That(fn.AllInstructions.Contains(last), Is.True);
      Assert.That(fn.AllInstructions.Contains(separate), Is.EqualTo(escapes));
      if (!escapes)
        Assert.That(load.Pointer, Is.TypeOf<IrAlloca>().And.Property("Allocated").EqualTo(IrType.I16));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(ScalarReplaceAggregates.Run(fn), Is.Zero);
    });
  }

  [Test]
  public void BlockScalarization_GivenNestedDestinationRead_WhenRun_ThenOnlyThatRegionIsCopied() {
    var fn = new IrFunction("probe", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var source = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    var destination = entry.Append(new IrAlloca(IrType.I8) { Count = 8 });
    var copy = new IrFunction("llvm.memcpy.p0.p0.i32", IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    builder.Store(new IrConstantInt(IrType.I16, 7), builder.Gep(source, IrBuilder.ConstI32(4)));
    builder.Call(IrType.Void, copy, destination, source, IrBuilder.ConstI32(8), IrBuilder.ConstBool(false));
    var nested = builder.Gep(destination, IrBuilder.ConstI32(1), IrType.I16);
    var cast = builder.Cast(IrCastOp.BitCast, nested, IrType.Ptr);
    var field = builder.Gep(cast, IrBuilder.ConstI32(2));
    builder.Ret(builder.Load(IrType.I16, field));

    Assert.That(ScalarReplaceAggregates.Run(fn), Is.EqualTo(3));
    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrCall>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrGep>(), Is.Empty);
      Assert.That(fn.AllInstructions.OfType<IrAlloca>().All(a => a.Allocated == IrType.I16 && a.Count == 1),
        Is.True);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }
}
