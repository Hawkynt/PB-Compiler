using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class UnrolledLoadWideningTests {
  private static TargetCost Speed => new(CpuTier.I80386, CostObjective.Speed);

  private static IrFunction Create(int bits, int count, IrBinaryOp? op = null,
      int shift = 0, bool gap = false, bool barrier = false, bool extraUse = false, bool inPlace = false) {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var type = IrType.Integer(bits);
    var a = b.Block!.Append(new IrAlloca(type) { Count = count + 1 });
    var right = b.Block!.Append(new IrAlloca(type) { Count = count + 1 });
    var dest = shift == 0 && !inPlace ? b.Block!.Append(new IrAlloca(type) { Count = count + 1 }) : a;
    var opaque = new IrFunction("opaque", IrType.Void);
    IrValue At(IrValue root, int lane) => b.Gep(root, new IrConstantInt(IrType.I32, lane * bits / 8));
    for (var i = 0; i < count; ++i) {
      var index = gap && i == count - 1 ? i + 1 : i;
      var left = b.Load(type, At(a, index));
      var value = op is { } operation ? (IrValue)b.Binary(operation, left, b.Load(type, At(right, i))) : left;
      b.Store(value, At(dest, i + shift));
      if (extraUse && i == 0)
        b.Store(left, At(right, i));
      if (barrier && i == 0)
        b.Call(IrType.Void, opaque);
    }
    b.Ret();
    return fn;
  }

  [TestCase(8, 4)]
  [TestCase(16, 2)]
  public void Run_GivenFullCopyPacket_ThenOneNativeDwordLoadAndStore(int bits, int lanes) {
    var fn = Create(bits, lanes);
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Single().Type.Bits, Is.EqualTo(32));
    Assert.That(fn.AllInstructions.OfType<IrStore>().Single().Value.Type.Bits, Is.EqualTo(32));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var machine = InstructionSelector.TrySelect(fn, out var decline,
      new SelectionTarget(Optimize: true, CpuLevel: 386, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null, decline);
    Assert.That(machine!.AllInstructions.Count(i => i.Opcode == MOpcode.Mov
      && i.Operands is [MOperand.Register, MOperand.Memory { Size: MRegSize.Dword }]), Is.EqualTo(1));
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.Zero);
  }

  [TestCase(IrBinaryOp.And)]
  [TestCase(IrBinaryOp.Or)]
  [TestCase(IrBinaryOp.Xor)]
  public void Run_GivenBitwisePacketAndTail_ThenKeepsLanesPacked(IrBinaryOp op) {
    var fn = Create(8, 5, op);
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Select(x => x.Type.Bits),
      Is.EqualTo(new[] { 32, 32, 8, 8 }));
    Assert.That(fn.AllInstructions.OfType<IrBinary>().Select(x => x.Type.Bits), Is.EqualTo(new[] { 32, 8 }));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [TestCase(1, false, false, false)]
  [TestCase(0, true, false, false)]
  [TestCase(0, false, true, false)]
  [TestCase(0, false, false, true)]
  public void Run_GivenUnprovenPacket_ThenLeavesScalar(int shift, bool gap, bool barrier, bool extraUse) {
    var fn = Create(8, 4, shift: shift, gap: gap, barrier: barrier, extraUse: extraUse);
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrLoad>().All(x => x.Type.Bits == 8), Is.True);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenCarryOrShortPacketOrUnsupportedTarget_ThenLeavesScalar() {
    Assert.That(UnrolledLoadWidening.Run(Create(8, 4, IrBinaryOp.Add), Speed), Is.Zero);
    Assert.That(UnrolledLoadWidening.Run(Create(8, 3), Speed), Is.Zero);
    Assert.That(UnrolledLoadWidening.Run(Create(8, 4),
      new TargetCost(CpuTier.I8086, CostObjective.Speed)), Is.Zero);
    Assert.That(UnrolledLoadWidening.Run(Create(8, 4),
      new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
  }

  [Test]
  public void Run_GivenAnActualUnrolledLoop_ThenPacksTheClonedBodies() {
    var fn = new IrFunction("f", IrType.Void);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    var b = new IrBuilder(entry);
    var a = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    var dest = entry.Append(new IrAlloca(IrType.I8) { Count = 4 });
    b.Br(header);
    b.Position(header);
    var counter = b.Phi(IrType.I16);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), entry);
    b.CondBr(b.Cmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 4)), body, exit);
    b.Position(body);
    b.Store(b.Load(IrType.I8, b.Gep(a, counter, IrType.I8)), b.Gep(dest, counter, IrType.I8));
    var next = b.Binary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1));
    counter.AddIncoming(next, body);
    b.Br(header);
    b.Position(exit);
    b.Ret();

    Assert.That(LoopUnroll.Run(fn, runtimeUnrolling: false), Is.EqualTo(1));
    Dce.Run(fn);
    SimplifyCfg.Run(fn);
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(4));
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.EqualTo(1));
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Single().Type.Bits, Is.EqualTo(32));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenExactInPlaceXor_ThenMayPack() {
    var fn = Create(8, 4, IrBinaryOp.Xor, inPlace: true);
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_GivenAnEscapedObject_ThenDeclinesEvenWithoutAnInterveningCall() {
    var fn = Create(8, 4);
    var block = fn.Entry!;
    var source = block.Instructions.OfType<IrAlloca>().First();
    var opaque = new IrFunction("opaque", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    block.InsertBefore(new IrCall(IrType.Void, opaque, [source]), block.Terminator!);
    Assert.That(UnrolledLoadWidening.Run(fn, Speed), Is.Zero);
    Assert.That(fn.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(4));
  }

  [Test]
  public void Execute_GivenShortWordLoop_ThenBothOptimizerModesPrintIdenticalBytes() {
    const string source = """
      $CPU 80386
      DECLARE FUNCTION Opaque%(BYVAL v%)
      DIM a%(0 TO 3), b%(0 TO 3), c%(0 TO 3), i%
      FOR i% = 0 TO 3
        a%(i%) = Opaque%(i% * 1234 - 32000)
        b%(i%) = Opaque%(i% * 2345 + 300)
      NEXT
      FOR i% = 0 TO 3
        c%(i%) = a%(i%) XOR b%(i%)
      NEXT
      FOR i% = 0 TO 3
        PRINT c%(i%);
      NEXT
      PRINT
      END
      FUNCTION Opaque%(BYVAL v%) NOINLINE
        ! nop
        Opaque% = v%
      END FUNCTION
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize((optimize ? "$OPTIMIZE SPEED\n" : "$OPTIMIZE OFF\n") + source, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var compiler = new CodeGenerator(model) { Optimize = optimize };
      var image = compiler.EmitExecutable();
      Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
      return Cpu8086.Run(image).Output;
    }
    Assert.That(Run(true), Is.EqualTo(Run(false)));
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Execute_GivenPortableWordLoop_ThenBothModesAgreeForEveryDialect(Dialect dialect) {
    const string source = """
      10 DIM A%(4), B%(4), C%(4)
      20 FOR I% = 1 TO 4
      30 READ A%(I%), B%(I%)
      40 NEXT I%
      50 FOR I% = 1 TO 4
      60 C%(I%) = A%(I%) XOR B%(I%)
      70 NEXT I%
      80 FOR I% = 1 TO 4
      90 PRINT C%(I%)
      100 NEXT I%
      110 END
      120 DATA 1,2,3,4,5,6,7,8
      """;
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var compiler = new CodeGenerator(model) { Optimize = optimize };
      var image = compiler.EmitExecutable();
      Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
      var execution = Cpu8086.Run(image);
      Assert.That(execution.ExitCode, Is.Zero);
      return execution.Output;
    }
    var faithful = Run(false);
    Assert.That(faithful.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "3", "7", "3", "15" }));
    Assert.That(Run(true), Is.EqualTo(faithful));
  }
}
