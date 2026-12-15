using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class AutomaticGpuOffloadTests {

  internal static (IrModule Module, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Exit) CreateLoop(
      int trips = 65536, int operations = 5, bool alias = false, bool shortArray = false,
      bool counterEscapes = false, bool shifted = false, bool entryAllocas = false) {
    var module = new IrModule("gpu-test");
    var function = module.AddFunction(new IrFunction("f", IrType.Void));
    var entry = function.CreateBlock("entry");
    IrValue Array(string name, int count) => entryAllocas
      ? entry.Append(new IrAlloca(IrType.I32) { Name = name, Count = count })
      : module.AddGlobal(new IrGlobalVariable(name, IrType.I32) { Count = count });
    var a = Array("a", trips);
    var b = Array("b", trips);
    var output = alias ? a : Array("output", shortArray ? trips - 1 : trips);
    var header = function.CreateBlock("head");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    var test = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I32, trips)));
    header.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    IrValue index = shifted ? builder.Add(counter, new IrConstantInt(IrType.I32, 1)) : counter;
    IrValue value = builder.Load(IrType.I32, builder.Gep(a, index, IrType.I32));
    var right = builder.Load(IrType.I32, builder.Gep(b, counter, IrType.I32));
    IrBinaryOp[] ops = [IrBinaryOp.Add, IrBinaryOp.Sub, IrBinaryOp.Mul, IrBinaryOp.And, IrBinaryOp.Xor];
    for (var i = 0; i < operations; ++i)
      value = body.Append(new IrBinary(ops[i % ops.Length], value, right));
    builder.Store(value, builder.Gep(output, counter, IrType.I32));
    var next = builder.Add(counter, new IrConstantInt(IrType.I32, 1));
    builder.Br(header);
    counter.AddIncoming(new IrConstantInt(IrType.I32, 0), entry);
    counter.AddIncoming(next, body);
    if (counterEscapes) {
      var observed = module.AddGlobal(new IrGlobalVariable("observed", IrType.I32));
      exit.Append(new IrStore(counter, observed));
    }
    exit.Append(new IrRet());
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    return (module, entry, header, exit);
  }

  [Test]
  public void ExpensiveIndependentLoop_WhenOffloaded_ThenRetainsCpuFallback() {
    var fixture = CreateLoop();
    Assert.That(AutomaticGpuOffload.Run(fixture.Module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Module), Is.Empty);
    var call = fixture.Entry.Instructions.OfType<IrCall>().Single();
    Assert.That(call.Callee, Is.SameAs(fixture.Module.FindFunction("rt_gpu_try_chain")));
    Assert.That(((IrConstantInt)call.Args.ElementAt(3)).Value, Is.EqualTo(65536));
    Assert.That(((IrConstantInt)call.Args.ElementAt(4)).Value, Is.EqualTo(1L | (2L << 3) | (3L << 6) | (4L << 9) | (6L << 12)));
    Assert.That(fixture.Entry.Terminator, Is.TypeOf<IrCondBr>());
    var branch = (IrCondBr)fixture.Entry.Terminator!;
    Assert.That(branch.IfFalse, Is.SameAs(fixture.Header));
    Assert.That(((IrBr)branch.IfTrue.Terminator!).Target, Is.SameAs(fixture.Exit));
    Assert.That(AutomaticGpuOffload.Run(fixture.Module), Is.Zero);
    Assert.That(LlvmEmitter.Emit(fixture.Module), Does.Contain("call i32 @rt_gpu_try_chain("));
    Assert.That(CEmitter.Emit(fixture.Module), Does.Contain("rt_gpu_try_chain("));
  }

  [Test]
  public void FixedEntryArrays_WhenOffloaded_ThenTransferUsesTheirAddresses() {
    var fixture = CreateLoop(entryAllocas: true);
    Assert.That(AutomaticGpuOffload.Run(fixture.Module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fixture.Module), Is.Empty);
    var call = fixture.Entry.Instructions.OfType<IrCall>().Single();
    Assert.That(call.Args.Take(3), Is.All.InstanceOf<IrAlloca>());
  }

  [TestCase(65535, 15)]
  [TestCase(65536, 4)]
  [TestCase(65536, 16)]
  public void UnprofitableOrUnsupportedLoop_WhenAnalyzed_ThenStaysOnCpu(int trips, int operations) {
    var fixture = CreateLoop(trips, operations);
    Assert.That(AutomaticGpuOffload.Run(fixture.Module), Is.Zero);
    Assert.That(fixture.Module.FindFunction("rt_gpu_try_chain"), Is.Null);
    Assert.That(IrVerifier.Verify(fixture.Module), Is.Empty);
  }

  [TestCase(true, false, false, false)]
  [TestCase(false, true, false, false)]
  [TestCase(false, false, true, false)]
  [TestCase(false, false, false, true)]
  public void UnsafeLoop_WhenAnalyzed_ThenStaysOnCpu(bool alias, bool shortArray, bool counterEscapes, bool shifted) {
    var fixture = CreateLoop(alias: alias, shortArray: shortArray, counterEscapes: counterEscapes, shifted: shifted);
    Assert.That(AutomaticGpuOffload.Run(fixture.Module), Is.Zero);
    Assert.That(fixture.Module.FindFunction("rt_gpu_try_chain"), Is.Null);
    Assert.That(IrVerifier.Verify(fixture.Module), Is.Empty);
  }

  [TestCase(65535, 15, false)]
  [TestCase(65536, 4, false)]
  [TestCase(65536, 5, true)]
  [TestCase(66667, 4, true)]
  [TestCase(1000000, 1, false)]
  public void TransferCost_GivenTripAndOperationCounts_ThenIncludesLaunchAndRoundTrip(
      int trips, int operations, bool expected) {
    Assert.That(AutomaticGpuOffload.IsProfitable(trips, operations), Is.EqualTo(expected));
  }

  [Test]
  public void UnoptimizedHostedPipeline_WhenGpuRequested_ThenDoesNotOffload() {
    var fixture = CreateLoop();
    IrMiddleEndPipeline.RunHostedModule(fixture.Module, optimize: false, gpuOffload: true);
    Assert.That(fixture.Module.FindFunction("rt_gpu_try_chain"), Is.Null);
  }
}
