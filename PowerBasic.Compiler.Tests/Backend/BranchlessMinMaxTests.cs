using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BranchlessMinMaxTests {
  [TestCase(86, true, false, "Jcc")]
  [TestCase(386, true, false, "Jcc")]
  [TestCase(486, true, false, "Sbb")]
  [TestCase(586, true, false, "Sbb")]
  [TestCase(686, true, false, "Cmovcc")]
  [TestCase(686, true, true, "Jcc")]
  [TestCase(686, false, false, "Jcc")]
  public void Select_GivenWordMinMax_ThenTargetAndObjectiveChooseTheFold(
      int cpu, bool optimize, bool size, string expected) {
    foreach (var pred in new[] { IrCmpPred.Sge, IrCmpPred.Sle, IrCmpPred.Uge, IrCmpPred.Ule }) {
      var a = new IrArgument(IrType.I16, 0);
      var b = new IrArgument(IrType.I16, 1);
      var fn = new IrFunction("Fold", IrType.I16, [a, b]);
      var entry = fn.CreateBlock("entry");
      var cmp = entry.Append(new IrCmp(pred, a, b));
      var select = entry.Append(new IrSelect(cmp, a, b));
      entry.Append(new IrRet(select));

      var target = new SelectionTarget(Optimize: optimize, OptimizeSpeed: !size, OptimizeSize: size,
        Cost: TargetCost.For(cpu, !size, size), CpuLevel: cpu);
      var machine = InstructionSelector.TrySelect(fn, target);
      Assert.That(machine, Is.Not.Null);
      var opcodes = machine!.AllInstructions.Select(i => i.Opcode.ToString()).ToArray();
      Assert.That(opcodes, Does.Contain(expected), pred.ToString());
      if (expected != "Jcc")
        Assert.That(opcodes, Does.Not.Contain("Jcc"), pred.ToString());
    }
  }
}
