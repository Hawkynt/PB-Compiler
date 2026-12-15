using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendTailCallLayoutTests {

  [TestCase(true)]
  [TestCase(false)]
  public void Order_GivenSeparatedMutualTailTransfers_ThenClustersOnlyWhenOptimized(bool optimize) {
    var a = Body("A", "B");
    var padding = Body("Padding");
    var b = Body("B", "A");
    X86MachineFunction[] original = [a, padding, b];

    var order = TailCallLayout.Order(original, f => f, optimize);

    Assert.That(order, Is.EqualTo(optimize ? new[] { a, b, padding } : original));
    Assert.That(original, Is.EqualTo(new[] { a, padding, b }), "placement must not mutate the input");
  }

  [TestCase("ordinary")]
  [TestCase("unknown")]
  [TestCase("self")]
  [TestCase("opaque")]
  public void Order_GivenUnusableEdge_ThenPreservesOrder(string kind) {
    var a = Body("A", kind == "unknown" ? "External" : kind == "self" ? "A" : "B");
    if (kind == "ordinary")
      a.Blocks[0].Instructions[0] = new(MOpcode.Call, [new MOperand.LabelRef("B")], MInstrEffect.None);
    var padding = Body("Padding");
    if (kind == "opaque")
      padding.Blocks[0].Instructions.Insert(0, new(MOpcode.InlineAsm, [], MInstrEffect.None));
    X86MachineFunction[] original = [a, padding, Body("B")];

    Assert.That(TailCallLayout.Order(original, f => f, true), Is.EqualTo(original));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenDistantTailTarget_ThenPlacementEnablesShortOrElidedJump(bool optimize) {
    var a = Body("A", "B");
    var padding = Body("Padding");
    var b = Body("B");
    X86MachineFunction[] original = [a, padding, b];
    for (var i = 0; i < 256; ++i)
      padding.Blocks[0].Instructions.Insert(i, new(MOpcode.Mov,
        [new MOperand.Register(MReg.Physical_(Reg.AX)), new MOperand.Immediate(i)], MInstrEffect.None));
    var asm = new Assembler { EnableJumpRelaxation = true };
    var labels = original.ToDictionary(f => f.Name, f => asm.DefineLabel(f.Name));
    foreach (var function in TailCallLayout.Order(original, f => f, optimize)) {
      asm.MarkLabel(labels[function.Name]);
      MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0, name => labels[name]);
    }

    var bytes = asm.ToArray();
    var target = labels["B"].Position;
    if (optimize) {
      Assert.That(target, Is.LessThan(labels["Padding"].Position));
      Assert.That(asm.LabelReferences().Any(r => ReferenceEquals(r.Target, labels["B"])
        && bytes[r.Position - 1] == 0xE9), Is.False, "no near jump should remain");
    } else {
      Assert.That(target, Is.GreaterThan(labels["Padding"].Position));
      Assert.That(asm.LabelReferences().Any(r => ReferenceEquals(r.Target, labels["B"])
        && bytes[r.Position - 1] == 0xE9), Is.True);
    }
  }

  private static X86MachineFunction Body(string name, string? target = null) {
    var function = new X86MachineFunction(name);
    var block = new MBlock("entry");
    block.Instructions.Add(new(MOpcode.Ret,
      target is null ? [] : [new MOperand.LabelRef(target), new MOperand.Immediate(0)], MInstrEffect.None));
    function.Blocks.Add(block);
    return function;
  }
}
