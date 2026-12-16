using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class OverlappingLoadCombiningTests {

  private static (IrFunction Function, IrBasicBlock Entry, IrBasicBlock Header, IrBasicBlock Body,
      IrLoad Current, IrLoad Previous) Create(int bits = 16, int start = 1, int limit = 20,
      int step = 1, bool alias = false, int displacement = 1, bool device = false) {
    var type = bits == 8 ? IrType.I8 : IrType.I16;
    var fn = new IrFunction("window", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("head");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var source = entry.Append(new IrAlloca(type) { Count = 32 });
    var dest = entry.Append(new IrAlloca(type) { Count = 32 });
    entry.Append(new IrBr(header));
    var i = header.AppendPhi(new IrPhi(IrType.I16));
    var test = header.Append(new IrCmp(step > 0 ? IrCmpPred.Slt : IrCmpPred.Sgt,
      i, new IrConstantInt(IrType.I16, limit)));
    header.Append(new IrCondBr(test, body, exit));
    var builder = new IrBuilder(body);
    var offset = builder.Mul(i, new IrConstantInt(IrType.I16, bits / 8));
    var earlier = builder.Add(offset, new IrConstantInt(IrType.I16, -step * displacement * (bits / 8)));
    var current = builder.Load(type, builder.Gep(source, offset));
    var previous = builder.Load(type, builder.Gep(source, earlier));
    previous.IsDeviceRead = device;
    builder.Store(builder.Sub(current, previous), builder.Gep(alias ? source : dest, offset));
    var next = builder.Add(i, new IrConstantInt(IrType.I16, step));
    builder.Br(header);
    new IrBuilder(exit).Ret();
    i.AddIncoming(new IrConstantInt(IrType.I16, start), entry);
    i.AddIncoming(next, body);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (fn, entry, header, body, current, previous);
  }

  [TestCase(8, 1, 20, 1)]
  [TestCase(16, 1, 20, 1)]
  [TestCase(16, 30, 0, -1)]
  public void Run_GivenSlidingWindow_ThenCarriesPreviousElement(int bits, int start, int limit, int step) {
    var (fn, entry, header, body, current, previous) = Create(bits, start, limit, step);
    Assert.That(OverlappingLoadCombining.Run(fn), Is.EqualTo(1));
    var carry = header.Phis.Last();
    Assert.Multiple(() => {
      Assert.That(body.Instructions.OfType<IrLoad>().Single(), Is.SameAs(current));
      Assert.That(previous.Parent, Is.Null);
      Assert.That(carry.IncomingFrom(entry), Is.SameAs(entry.Instructions.OfType<IrLoad>().Single()));
      Assert.That(carry.IncomingFrom(body), Is.SameAs(current));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(OverlappingLoadCombining.Run(fn), Is.Zero);
    });
  }

  [TestCase(1, 1, false, 1, false)] // zero trips
  [TestCase(1, 2, false, 1, false)] // one trip
  [TestCase(0, 20, false, 1, false)] // first previous read is out of bounds
  [TestCase(1, 33, false, 1, false)] // last current read is out of bounds
  [TestCase(1, 20, true, 1, false)] // loop writes its source
  [TestCase(2, 20, false, 2, false)] // distance two, not one
  [TestCase(1, 20, false, 1, true)] // device observation
  public void Run_GivenUnsafeOrUnprofitableWindow_ThenLeavesLoads(int start, int limit, bool alias,
      int displacement, bool device) {
    var (fn, entry, _, body, _, _) = Create(start: start, limit: limit, alias: alias,
      displacement: displacement, device: device);
    Assert.Multiple(() => {
      Assert.That(OverlappingLoadCombining.Run(fn), Is.Zero);
      Assert.That(entry.Instructions.OfType<IrLoad>(), Is.Empty);
      Assert.That(body.Instructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_dialects))]
  public void Execute_GivenInitializedSlidingWindow_ThenBothModesPrintSameBytes(Dialect dialect) {
    const string source = """
      10 DIM A%(32), D%(32)
      20 FOR I% = 0 TO 32
      30 A%(I%) = I% * I%
      40 NEXT I%
      50 FOR I% = 1 TO 32
      60 D%(I%) = A%(I%) - A%(I%-1)
      70 NEXT I%
      80 FOR I% = 1 TO 32
      90 PRINT D%(I%)
      100 NEXT I%
      110 END
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "WINDOW.BAS", dialect),
        "WINDOW.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      var result = Cpu8086.Run(image);
      Assert.That(result.ExitCode, Is.Zero);
      return result.Output;
    }

    var baseline = Run(false);
    Assert.That(baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse),
      Is.EqualTo(Enumerable.Range(1, 32).Select(i => 2 * i - 1)));
    Assert.That(Run(true), Is.EqualTo(baseline));
  }
}
