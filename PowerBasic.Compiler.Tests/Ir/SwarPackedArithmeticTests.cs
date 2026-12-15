using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class SwarPackedArithmeticTests {
  [TestCase(IrBinaryOp.Add, "add")]
  [TestCase(IrBinaryOp.Sub, "sub")]
  [TestCase(IrBinaryOp.And, "and")]
  [TestCase(IrBinaryOp.Or, "or")]
  [TestCase(IrBinaryOp.Xor, "xor")]
  public void Run_GivenContiguousByteLoop_ThenUsesPackedKernel(IrBinaryOp operation, string name) {
    var function = Loop(operation);
    Assert.That(PackedLoopVectorization.Run(function, 0, enableSwar: true), Is.EqualTo(1));
    var call = function.AllInstructions.OfType<IrCall>().Single();
    Assert.That(((IrFunction)call.Callee).Name, Is.EqualTo("rt_packed8_" + name));
    Assert.That(((IrConstantInt)call.Args[3]).Value, Is.EqualTo(9));
    Assert.That(((IrConstantInt)function.Blocks.Last().Terminator!.Operands[0]).Value, Is.EqualTo(9));
    Assert.That(IrVerifier.Verify(function.Module!), Is.Empty);
  }

  [TestCase(1, 0, 9, true, true)]
  [TestCase(0, 0, 9, true, false)]
  [TestCase(0, 1, 9, false, false)]
  [TestCase(0, 0, 7, false, false)]
  public void Run_GivenAliasOrBoundsOrShortTrip_ThenOnlySafeLoopsPack(int destinationOffset,
      int sourceOffset, int trip, bool alias, bool reject) {
    var function = Loop(IrBinaryOp.Xor, destinationOffset, sourceOffset, trip, alias);
    // Offset one on a disjoint source is also in range; a short loop stays scalar.
    var expected = reject || trip < 8 ? 0 : 1;
    Assert.That(PackedLoopVectorization.Run(function, 0, enableSwar: true), Is.EqualTo(expected));
  }

  [Test]
  public void Run_GivenUnprovenEnd_ThenKeepsScalarLoop() {
    var function = Loop(IrBinaryOp.Add, destinationOffset: 3);
    Assert.That(PackedLoopVectorization.Run(function, 0, enableSwar: true), Is.Zero);
  }

  private static IrFunction Loop(IrBinaryOp operation, int destinationOffset = 0,
      int sourceOffset = 0, int trip = 9, bool alias = false) {
    var module = new IrModule("swar");
    var a = module.AddGlobal(new IrGlobalVariable("a", IrType.U8) { Count = 11 });
    var b = module.AddGlobal(new IrGlobalVariable("b", IrType.U8) { Count = 11 });
    var c = alias ? a : module.AddGlobal(new IrGlobalVariable("c", IrType.U8) { Count = 11 });
    var function = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    new IrBuilder(entry).Br(header);
    var h = new IrBuilder(header);
    var counter = h.Phi(IrType.I16);
    h.CondBr(h.Cmp(IrCmpPred.Slt, counter, IrBuilder.ConstInt(IrType.I16, trip)), body, exit);
    var loop = new IrBuilder(body);
    IrValue At(IrValue array, int offset) => loop.Gep(array,
      loop.Add(loop.SExt(counter, IrType.I32), IrBuilder.ConstI32(offset)));
    var left = loop.Load(IrType.U8, At(a, sourceOffset));
    var right = loop.Load(IrType.U8, At(b, 0));
    loop.Store(loop.Binary(operation, left, right), At(c, destinationOffset));
    var next = loop.Add(counter, IrBuilder.ConstInt(IrType.I16, 1));
    loop.Br(header);
    counter.AddIncoming(IrBuilder.ConstInt(IrType.I16, 0), entry);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret(counter);
    return function;
  }
}
