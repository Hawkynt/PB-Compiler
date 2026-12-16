using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A float that flows out of a loop or a branch is a PHI, and a phi on this target cannot be a
/// register: floats live in frame cells. So the edge copies that take SSA apart are FLD/FSTP through
/// the phi's cell rather than register moves.
///
/// There is no copy CYCLE to guard against the way there is for registers - each edge copy is a
/// complete load-and-store, so nothing is half-overwritten in between.
/// </summary>
[TestFixture]
public sealed class BackendFloatPhiTests {

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  // the DOUBLE is carried across the back edge, so mem2reg makes it a phi
  private const string _carriesAFloat = """
    DIM t AS DOUBLE
    DIM i AS INTEGER
    t = 1
    FOR i = 1 TO 40
      t = t + 0.5
    NEXT i
    PRINT t
    """;

  [Test]
  public void Phi_GivenAFloatCarriedRoundALoop_ThenItSelectsThroughAFrameCell() {
    var module = IrLowering.TryLowerModule(Bind(_carriesAFloat), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    IrMiddleEndPipeline.Standard().RunOnModule(module!);

    var main = module!.Functions.First(f => f.Name.Equals("main", StringComparison.OrdinalIgnoreCase));
    Assert.That(main.AllInstructions.OfType<IrPhi>().Any(p => p.Type.IsFloat), Is.True,
      "the program should have produced a float phi to begin with");

    var m = InstructionSelector.TrySelect(main, out var reason);
    Assert.That(m, Is.Not.Null, $"selection declined: {reason}");
    Assert.That(m!.AllInstructions.Any(i => i.Opcode == MOpcode.Fstp), "the edge copy stores through the cell");
  }

  [Test]
  public void Phi_GivenSelectedChangingExtendedAccumulator_ThenSchedulingRetainsItAcrossTheLoop() {
    var count = new IrArgument(IrType.I16, 0);
    var fn = new IrFunction("Accumulate", IrType.F80, [count]);
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var latch = fn.CreateBlock("latch");
    var exit = fn.CreateBlock("exit");
    var remaining = header.AppendPhi(new IrPhi(IrType.I16));
    var total = header.AppendPhi(new IrPhi(IrType.F80));
    entry.Append(new IrBr(header));
    remaining.AddIncoming(count, entry);
    total.AddIncoming(new IrConstantFloat(IrType.F80, 10.0), entry);
    var condition = header.Append(new IrCmp(IrCmpPred.Ne, remaining, new IrConstantInt(IrType.I16, 0)));
    header.Append(new IrCondBr(condition, latch, exit));
    var next = latch.Append(new IrBinary(IrBinaryOp.FSub, total, new IrConstantFloat(IrType.F80, 0.5)));
    var decrement = latch.Append(new IrBinary(IrBinaryOp.Sub, remaining, new IrConstantInt(IrType.I16, 1)));
    total.AddIncoming(next, latch);
    remaining.AddIncoming(decrement, latch);
    latch.Append(new IrBr(header));
    exit.Append(new IrRet(total));

    var selected = InstructionSelector.TrySelect(fn, out var reason);
    Assert.That(selected, Is.Not.Null, $"selection declined: {reason}");
    var machine = selected!;
    var phi = (MOperand.StackSlot)machine.Blocks.First(b => b.Label == "entry").Instructions
      .Single(i => i.Opcode == MOpcode.Fstp).Operands[0];
    Assert.That(phi.Size, Is.EqualTo(MRegSize.Tbyte));
    Peephole.Run(machine);
    MachineScheduler.Schedule(machine);

    Assert.Multiple(() => {
      Assert.That(machine.Blocks.Where(b => b.Label != "exit").SelectMany(b => b.Instructions)
        .Any(i => i.Operands.Contains(phi)), Is.False);
      Assert.That(machine.Blocks.First(b => b.Label == "latch").Instructions
        .Any(i => i.Opcode == MOpcode.FldSt), Is.True);
      Assert.That(machine.Blocks.First(b => b.Label == "exit").Instructions
        .Any(i => i.Opcode == MOpcode.Fstp && i.Operands.Contains(phi)), Is.True);
      Assert.That(LinearScanAllocator.Allocate(machine), Is.Not.Null);
    });
  }

  /// <summary>And it prints the right number, which is the only claim that matters: 1 + 40 * 0.5.</summary>
  [Test]
  public void Phi_GivenAFloatCarriedRoundALoop_ThenItPrintsTheAccumulatedValue() {
    var cg = new CodeGenerator(Bind(_carriesAFloat)) { Optimize = true};
    var image = cg.EmitExecutable();
    Assert.That(cg.Errors, Is.Empty, string.Join("; ", cg.Errors));

    Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo("21"));
  }
}
