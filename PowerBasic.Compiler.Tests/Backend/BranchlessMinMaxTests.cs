using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;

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
  [TestCase(486, "Sbb")]
  [TestCase(686, "Cmovcc")]
  public void Select_GivenLongMinMax_ThenAFullDwordFoldIsBranchless(int cpu, string expected) {
    var a = new IrArgument(IrType.I32, 0);
    var b = new IrArgument(IrType.I32, 1);
    var fn = new IrFunction("FoldLong", IrType.I32, [a, b]);
    var entry = fn.CreateBlock("entry");
    var cmp = entry.Append(new IrCmp(IrCmpPred.Slt, a, b));
    entry.Append(new IrRet(entry.Append(new IrSelect(cmp, b, a))));

    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true,
      Cost: TargetCost.For(cpu, true, false), CpuLevel: cpu);
    var machine = InstructionSelector.TrySelect(fn, target);
    Assert.That(machine, Is.Not.Null);
    var instructions = machine!.AllInstructions.ToArray();
    Assert.That(instructions.Select(i => i.Opcode.ToString()), Does.Contain(expected));
    Assert.That(instructions.Select(i => i.Opcode), Does.Not.Contain(MOpcode.Jcc));
    Assert.That(instructions.Where(i => i.Opcode.ToString() == expected)
      .Select(i => ((MOperand.Register)i.Operands[0]).Reg.Size), Is.All.EqualTo(MRegSize.Dword));
  }
  [TestCase(686, true, true, true)]
  [TestCase(686, true, false, false)]
  [TestCase(586, true, true, false)]
  [TestCase(686, false, true, false)]
  public void Select_GivenFloatingMinMax_ThenOnlyHardwareP6UsesFcmov(
      int cpu, bool optimize, bool hardwareX87, bool expected) {
    foreach (var type in new[] { IrType.F32, IrType.F64 }) {
      var a = new IrArgument(type, 0);
      var b = new IrArgument(type, 1);
      var fn = new IrFunction("FoldFloat", type, [a, b]);
      var entry = fn.CreateBlock("entry");
      var cmp = entry.Append(new IrCmp(IrCmpPred.Foge, a, b));
      entry.Append(new IrRet(entry.Append(new IrSelect(cmp, a, b))));
      var target = new SelectionTarget(Optimize: optimize, OptimizeSpeed: true,
        Cost: TargetCost.For(cpu, true, false), CpuLevel: cpu) with { HardwareX87 = hardwareX87 };
      var machine = InstructionSelector.TrySelect(fn, target);
      Assert.That(machine, Is.Not.Null);
      var ops = machine!.AllInstructions.Select(i => i.Opcode.ToString()).ToArray();
      Assert.That(ops.Contains("Fcmovcc"), Is.EqualTo(expected));
      if (expected)
        Assert.That(ops, Does.Not.Contain("Jcc"));
    }
  }

  [Test]
  public void Encode_GivenP6ConditionalMoves_ThenInstructionBytesMatchIntelEncoding() {
    var asm = new Assembler();
    asm.Cmovcc(Condition.GreaterOrEqual, Reg.AX, Reg.BX);
    asm.Cmovcc(Condition.GreaterOrEqual, Reg.EAX, Reg.EBX);
    asm.Fcmovcc(Condition.AboveOrEqual, St.St1);
    asm.Fcmovcc(Condition.BelowOrEqual, St.St1);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] {
      0x0F, 0x4D, 0xC3,
      0x66, 0x0F, 0x4D, 0xC3,
      0xDB, 0xC1,
      0xDA, 0xD1
    }));
  }

  [TestCase("m = MAX%(a, b)")]
  [TestCase("IF a > b THEN m = a ELSE m = b")]
  [TestCase("SELECT CASE a\nCASE IS > b\n m = a\nCASE ELSE\n m = b\nEND SELECT")]
  [TestCase("m = IF(a > b, a, b)")]
  public void Select_GivenPureSourceSpelling_ThenTheP6MaximumUsesCmov(string statement) {
    var source = "DIM a AS INTEGER, b AS INTEGER, m AS INTEGER\nINPUT a\nINPUT b\n"
      + statement + "\nPRINT m\nEND\n";
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    IrMiddleEndPipeline.Standard(optimizeForSpeed: true, recoverIntegerArithmetic: true).RunOnModule(module!);
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true,
      Cost: TargetCost.For(686, true, false), CpuLevel: 686);
    var machine = InstructionSelector.TrySelect(module!.FindFunction("main")!, target);
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode), Does.Contain(MOpcode.Cmovcc));
  }

  [TestCase("INTEGER", "MIN%", "MAX%", "-32768,32767\r\n32767,-32768\r\n-1,-1\r\n-1,0\r\n0,-1\r\n")]
  [TestCase("LONG", "MIN", "MAX", "-2147483648,2147483647\r\n2147483647,-2147483648\r\n-1,-1\r\n65535,65536\r\n65536,65535\r\n")]
  public void Run_GivenSignedBoundaryPairs_ThenOptimizedOutputMatchesFaithfulOutput(
      string type, string min, string max, string data) {
    var source = $"""
      $CPU 80486
      $OPTIMIZE SPEED
      DIM a AS {type}, b AS {type}, lo AS {type}, hi AS {type}, i AS INTEGER
      OPEN "PAIRS.DAT" FOR INPUT AS #1
      FOR i = 1 TO 5
        INPUT #1, a, b
        lo = {min}(a, b)
        hi = {max}(a, b)
        PRINT lo; hi
      NEXT i
      CLOSE #1
      END
      """;
    string Run(bool optimize) {
      var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
      var model = Binder.Bind(unit, Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var exe = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      return DosBoxRunner.Normalize(DosBoxRunner.RunWithFiles(exe, [],
        extraFiles: new Dictionary<string, string> { ["PAIRS.DAT"] = data }).Output);
    }
    var faithful = Run(false);
    Assert.That(faithful, Is.Not.Empty);
    Assert.That(Run(true), Is.EqualTo(faithful));
  }
}
