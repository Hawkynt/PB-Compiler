using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0136AdjacentAccessMergingTests {
  [TestCase(8, 4, CpuTier.I8086, 2, 16)]
  [TestCase(8, 4, CpuTier.I80386, 1, 32)]
  [TestCase(16, 2, CpuTier.I80386, 1, 32)]
  [TestCase(16, 2, CpuTier.I80286, 2, 16)]
  [TestCase(8, 3, CpuTier.I80386, 2, 16)]
  public void Merge_GivenPrivateScalarCopies_ThenUsesWidestLegalTransfer(
      int bits, int count, CpuTier cpu, int remaining, int firstWidth) {
    var (fn, builder, source, target) = Create(bits);
    for (var i = 0; i < count; ++i)
      Copy(builder, source, target, i * (bits / 8), i * (bits / 8), bits);
    builder.Ret();

    AdjacentAccessMerging.Run(fn, new TargetCost(cpu, CostObjective.Balanced));

    Assert.Multiple(() => {
      Assert.That(fn.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(remaining));
      Assert.That(fn.AllInstructions.OfType<IrStore>().Count(), Is.EqualTo(remaining));
      Assert.That(fn.AllInstructions.OfType<IrLoad>().First().Type.Bits, Is.EqualTo(firstWidth));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Merge_GivenTwoDifferentConstantWords_ThenPreservesLittleEndianBytes() {
    var (fn, builder, _, target) = Create(16);
    builder.Store(new IrConstantInt(IrType.U16, 0x1234), target);
    builder.Store(new IrConstantInt(IrType.U16, 0xABCD), Address(builder, target, 2));
    builder.Ret();

    Assert.That(AdjacentAccessMerging.Run(fn, new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.EqualTo(1));
    var store = fn.AllInstructions.OfType<IrStore>().Single();
    Assert.Multiple(() => {
      Assert.That(store.Value.Type, Is.EqualTo(IrType.U32));
      Assert.That(((IrConstantInt)store.Value).ZeroExtended, Is.EqualTo(0xABCD1234u));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase("gap")]
  [TestCase("unaligned")]
  [TestCase("same-object")]
  [TestCase("escaped")]
  [TestCase("barrier")]
  [TestCase("extra-use")]
  [TestCase("out-of-bounds")]
  [TestCase("device")]
  public void Merge_GivenUnprovenOrObservableMemory_ThenLeavesScalarCopies(string obstacle) {
    var (fn, builder, source, target) = Create(8);
    var firstOffset = obstacle == "unaligned" ? 1 : obstacle == "out-of-bounds" ? 8 : 0;
    IrValue destination = obstacle == "same-object" ? source : target;
    var first = Copy(builder, source, destination, firstOffset, firstOffset, 8);
    if (obstacle == "device")
      first.IsDeviceRead = true;
    if (obstacle is "escaped" or "barrier") {
      var opaque = obstacle == "escaped"
        ? new IrFunction("opaque", IrType.Void, [new IrArgument(IrType.Ptr, 0)])
        : new IrFunction("opaque", IrType.Void);
      if (obstacle == "escaped")
        builder.Call(IrType.Void, opaque, source);
      else
        builder.Call(IrType.Void, opaque);
    }
    var nextOffset = firstOffset + (obstacle == "gap" ? 2 : 1);
    Copy(builder, source, destination, nextOffset, nextOffset, 8);
    if (obstacle == "extra-use")
      builder.Store(first, Address(builder, target, 4));
    builder.Ret();

    Assert.Multiple(() => {
      Assert.That(AdjacentAccessMerging.Run(fn,
        new TargetCost(CpuTier.I80386, CostObjective.Balanced)), Is.Zero);
      Assert.That(fn.AllInstructions.OfType<IrLoad>().Count(), Is.EqualTo(2));
    });
  }

  [Test]
  public void Select_GivenMerged386Copy_ThenUsesOneNativeDwordLoadAndStore() {
    var (fn, builder, source, target) = Create(8);
    for (var i = 0; i < 4; ++i)
      Copy(builder, source, target, i, i, 8);
    builder.Ret();
    var cost = new TargetCost(CpuTier.I80386, CostObjective.Balanced);
    var selection = new SelectionTarget(CpuLevel: 386, Optimize: true);
    Assert.That(AdjacentAccessMerging.Run(fn, cost), Is.EqualTo(1));
    var machine = InstructionSelector.TrySelect(fn, out var reason, selection);
    Assert.That(machine, Is.Not.Null, reason);
    MachineScheduler.Schedule(machine!, selection);
    Assert.Multiple(() => {
      Assert.That(machine!.AllInstructions.Count(i => i.Opcode == MOpcode.Mov
        && i.Operands is [MOperand.Register { Reg.Size: MRegSize.Dword }, var cell]
        && cell.IsMemoryAccess()), Is.EqualTo(1));
      Assert.That(machine!.AllInstructions.Count(i => i.Opcode == MOpcode.Mov
        && i.Operands is [var cell, MOperand.Register { Reg.Size: MRegSize.Dword }]
        && cell.IsMemoryAccess()), Is.EqualTo(1));
    });
    Assert.That(LinearScanAllocator.Allocate(machine!, selection, out reason), Is.Not.Null, reason);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Execute_GivenAdjacentIntegerCopies_ThenBothOptimizerModesPreserveOutput(Dialect dialect) {
    const string source = """
      10 DIM A%(3), B%(3)
      20 READ A%(0), A%(1), A%(2), A%(3)
      30 B%(0) = A%(0)
      40 B%(1) = A%(1)
      50 B%(2) = A%(2)
      60 B%(3) = A%(3)
      70 PRINT B%(0)
      80 PRINT B%(1)
      90 PRINT B%(2)
      100 PRINT B%(3)
      110 END
      120 DATA 4660,-123,257,-32768
      """;

    string Observe(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "COPY.BAS", dialect),
        "COPY.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var compiler = new CodeGenerator(model) { Optimize = optimize };
      var image = compiler.EmitExecutable();
      Assert.That(compiler.Errors, Is.Empty, string.Join("; ", compiler.Errors));
      Assert.That(compiler.BackendRoutedNames, Does.Contain("main"));
      var cpu = Cpu8086.Run(image);
      Assert.That(cpu.ExitCode, Is.Zero);
      return cpu.Output;
    }

    var baseline = Observe(false);
    Assert.Multiple(() => {
      Assert.That(baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "4660", "-123", "257", "-32768" }));
      Assert.That(Observe(true), Is.EqualTo(baseline));
    });
  }

  private static (IrFunction Function, IrBuilder Builder, IrAlloca Source, IrAlloca Target) Create(int bits) {
    var fn = new IrFunction("copy", IrType.Void);
    var builder = new IrBuilder(fn.CreateBlock("entry"));
    var source = builder.Block!.Append(new IrAlloca(IrType.Integer(bits)) { Count = 8 });
    var target = builder.Block!.Append(new IrAlloca(IrType.Integer(bits)) { Count = 8 });
    source.IsSourceVariable = target.IsSourceVariable = true;
    return (fn, builder, source, target);
  }

  private static IrValue Address(IrBuilder builder, IrValue root, int offset)
    => offset == 0 ? root : builder.Gep(root, new IrConstantInt(IrType.I32, offset));

  private static IrLoad Copy(IrBuilder builder, IrValue source, IrValue target,
      int sourceOffset, int targetOffset, int bits) {
    var load = builder.Load(IrType.Integer(bits), Address(builder, source, sourceOffset));
    builder.Store(load, Address(builder, target, targetOffset));
    return load;
  }
}
