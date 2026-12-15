using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class FsmTransitionCompilationTests {

  [TestCase(false)]
  [TestCase(true)]
  public void DenseMachine_GivenTwoStates_ThenEveryInputAndDefaultMatches(bool usePhi) {
    var (module, fn, head, outer, join) = BuildMachine(usePhi, speed: true);
    var expected = new byte[3 * 256];
    for (var state = 0; state < 3; ++state)
      for (var input = 0; input < 256; ++input) {
        var leaf = outer.TargetFor(state);
        if (leaf.Terminator is IrSwitch row)
          leaf = row.TargetFor(input);
        var value = usePhi ? join!.IncomingFrom(leaf) : ((IrRet)leaf.Terminator!).Value;
        expected[state * 256 + input] = unchecked((byte)((IrConstantInt)value!).Value);
      }

    Assert.That(FsmCompilation.Run(module, fn), Is.EqualTo(1));
    var table = module.Globals.Single(global => global.Name.StartsWith(".fsm.transition.", StringComparison.Ordinal));
    var load = head.Instructions.OfType<IrLoad>().Single();
    Assert.Multiple(() => {
      Assert.That(table.Bytes, Is.EqualTo(expected));
      Assert.That(table.Count, Is.EqualTo(expected.Length));
      Assert.That(load.Pointer, Is.InstanceOf<IrGep>());
      Assert.That(fn.AllInstructions.OfType<IrSwitch>(), Is.Empty);
      Assert.That(head.Instructions.OfType<IrSelect>(), Has.Exactly(1).Items);
      if (usePhi)
        Assert.That(join!.IncomingFrom(head), Is.SameAs(load));
      else
        Assert.That(((IrRet)head.Terminator!).Value, Is.SameAs(load));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
      Assert.That(FsmCompilation.Run(module, fn), Is.Zero);
    });
  }

  [Test]
  public void DenseMachine_GivenSizeObjective_ThenNoTableIsCreated() {
    var (module, fn, head, outer, _) = BuildMachine(usePhi: true, speed: false);
    Assert.Multiple(() => {
      Assert.That(FsmCompilation.Run(module, fn), Is.Zero);
      Assert.That(head.Terminator, Is.SameAs(outer));
      Assert.That(module.Globals, Is.Empty);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void DenseMachine_GivenAnExternalRowEntry_ThenTheTransitionRewriteIsDeclined() {
    var (module, fn, head, outer, _) = BuildMachine(usePhi: false, speed: true);
    var entry = fn.CreateEntryBlock("entry");
    var condition = entry.Append(new IrCmp(IrCmpPred.Eq, fn.Parameters[0], new IrConstantInt(IrType.U8, 0)));
    entry.Append(new IrCondBr(condition, head, outer.TargetFor(0)));

    FsmCompilation.Run(module, fn);
    Assert.Multiple(() => {
      Assert.That(head.Terminator, Is.SameAs(outer));
      Assert.That(module.Globals.Any(global => global.Name.StartsWith(".fsm.transition.", StringComparison.Ordinal)),
        Is.False);
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static (IrModule Module, IrFunction Function, IrBasicBlock Head, IrSwitch Outer, IrPhi? Join)
      BuildMachine(bool usePhi, bool speed) {
    var module = new IrModule("test");
    var state = new IrArgument(IrType.U8, 0, "state");
    var input = new IrArgument(IrType.I8, 1, "input");
    var fn = module.AddFunction(new IrFunction("step", IrType.U8, [state, input]));
    var head = fn.CreateBlock("head");
    var first = fn.CreateBlock("first");
    var second = fn.CreateBlock("second");
    var zero = fn.CreateBlock("zero");
    var one = fn.CreateBlock("one");
    var other = fn.CreateBlock("other");
    var outer = head.Append(new IrSwitch(state, other));
    outer.AddCase(0, first);
    outer.AddCase(1, second);
    var firstRow = first.Append(new IrSwitch(input, zero));
    var secondRow = second.Append(new IrSwitch(input, one));
    for (var value = 0; value < 32; ++value) {
      firstRow.AddCase(value, one);
      secondRow.AddCase(-1 - value, zero);
    }

    IrPhi? phi = null;
    if (usePhi) {
      var join = fn.CreateBlock("join");
      phi = join.AppendPhi(new IrPhi(IrType.U8));
      foreach (var (leaf, value) in new[] { (zero, 0), (one, 1), (other, 255) }) {
        leaf.Append(new IrBr(join));
        phi.AddIncoming(new IrConstantInt(IrType.U8, value), leaf);
      }
      join.Append(new IrRet(phi));
    } else {
      zero.Append(new IrRet(new IrConstantInt(IrType.U8, 0)));
      one.Append(new IrRet(new IrConstantInt(IrType.U8, 1)));
      other.Append(new IrRet(new IrConstantInt(IrType.U8, 255)));
    }

    if (speed)
      new IrPassManager { OptimizeForSpeed = true }.RunOnModule(module);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    return (module, fn, head, outer, phi);
  }
}
