using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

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

  [TestCase(Dialect.Pb36, "m = MAX%(a, b)")]
  [TestCase(Dialect.Pb36, "IF a > b THEN m = a ELSE m = b")]
  [TestCase(Dialect.Pb36, "SELECT CASE a\nCASE > b\n m = a\nCASE ELSE\n m = b\nEND SELECT")]
  [TestCase(Dialect.Qb45, "SELECT CASE a\nCASE IS > b\n m = a\nCASE ELSE\n m = b\nEND SELECT")]
  [TestCase(Dialect.Pb36, "m = IF(a > b, a, b)")]
  public void Select_GivenPureSourceSpelling_ThenTheP6MaximumUsesCmov(Dialect dialect, string statement) {
    var source = "DIM a AS INTEGER, b AS INTEGER, m AS INTEGER\nINPUT a\nINPUT b\n"
      + statement + "\nPRINT m\nEND\n";
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    IrMiddleEndPipeline.Standard(optimizeForSpeed: true, recoverIntegerArithmetic: true).RunOnModule(module!);
    var target = new SelectionTarget(Optimize: true, OptimizeSpeed: true,
      Cost: TargetCost.For(686, true, false), CpuLevel: 686);
    var machine = InstructionSelector.TrySelect(module!.FindFunction("main")!, target);
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode), Does.Contain(MOpcode.Cmovcc),
      IrPrinter.Print(module!.FindFunction("main")!));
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

  [Test]
  public void Encode_GivenSegmentedCmovSource_ThenOverrideAndWidthArePreserved() {
    var asm = new Assembler();
    asm.Cmovcc(Condition.Below, Reg.AX, Mem.Word(Reg.BX).Es());
    asm.Cmovcc(Condition.Above, Reg.EAX, Mem.Dword(Reg.BX).Es());
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] {
      0x26, 0x0F, 0x42, 0x07,
      0x26, 0x66, 0x0F, 0x47, 0x07
    }));
  }

  [TestCase(486)]
  [TestCase(686)]
  public void Select_GivenWordExtremaAndLiterals_ThenTheSelectedSequenceReturnsTheCorrectBits(int cpu) {
    ushort[] inputs = [0, 1, 0x7fff, 0x8000, 0xfffe, 0xffff];
    foreach (var signed in new[] { false, true })
    foreach (var maximum in new[] { false, true })
    foreach (var swapped in new[] { false, true })
    foreach (var literalSide in new[] { 0, 1, 2 })
    foreach (var x in inputs)
    foreach (var y in inputs) {
      var type = signed ? IrType.I16 : IrType.U16;
      var a = new IrArgument(type, 0);
      var b = new IrArgument(type, 1);
      IrValue lhs = literalSide == 1 ? new IrConstantInt(type, x) : a;
      IrValue rhs = literalSide == 2 ? new IrConstantInt(type, y) : b;
      var fn = new IrFunction("Fold", type, [a, b]);
      var entry = fn.CreateBlock("entry");
      var pred = (signed, maximum) switch {
        (true, true) => IrCmpPred.Sgt,
        (true, false) => IrCmpPred.Slt,
        (false, true) => IrCmpPred.Ugt,
        _ => IrCmpPred.Ult,
      };
      var cmp = entry.Append(new IrCmp(pred, lhs, rhs));
      entry.Append(new IrRet(entry.Append(new IrSelect(cmp, swapped ? rhs : lhs, swapped ? lhs : rhs))));
      var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, OptimizeSpeed: true,
        Cost: TargetCost.For(cpu, true, false), CpuLevel: cpu));
      Assert.That(machine, Is.Not.Null);
      var order = signed ? ((short)x).CompareTo((short)y) : x.CompareTo(y);
      var takeLeft = maximum ? order > 0 : order < 0;
      var expected = takeLeft != swapped ? x : y;
      Assert.That(EvaluateWordFold(machine!, x, y), Is.EqualTo(expected),
        $"cpu={cpu}, signed={signed}, max={maximum}, swapped={swapped}, literal={literalSide}, x={x}, y={y}");
    }
  }

  // Execute just the straight-line selected word fold. Unexpected opcodes fail instead of silently
  // skipping instructions. This runs the actual selector output, independent of DOSBox's CPU tier.
  private static ushort EvaluateWordFold(X86MachineFunction machine, ushort a, ushort b) {
    var registers = new Dictionary<MReg, ushort>();
    foreach (var (id, index, _) in machine.ArgumentLoads)
      registers[MReg.Virtual(id)] = index == 0 ? a : b;
    ushort Read(MOperand operand) => operand switch {
      MOperand.Register r => registers[r.Reg],
      MOperand.Immediate i => unchecked((ushort)i.Value),
      _ => throw new InvalidOperationException($"unexpected operand {operand}"),
    };
    (ushort Left, ushort Right)? comparison = null;
    foreach (var instruction in machine.AllInstructions) {
      if (instruction.Opcode == MOpcode.Ret)
        return registers[MReg.Physical_(Reg.AX)];
      var dest = ((MOperand.Register)instruction.Operands[0]).Reg;
      // The selector's peephole turns MOV r,0 into XOR r,r. A zero idiom does not require the
      // previous register value; the virtual may not have been defined at all yet.
      if (instruction.Opcode == MOpcode.Xor && instruction.Operands[0].Equals(instruction.Operands[1])) {
        registers[dest] = 0;
        comparison = null;
        continue;
      }
      var source = Read(instruction.Operands[1]);
      switch (instruction.Opcode) {
        case MOpcode.Cmp:
          comparison = (registers[dest], source);
          break;
        case MOpcode.Cmovcc:
          var (left, right) = comparison!.Value;
          if (MachineFlags.CompareHolds(instruction.Condition!.Value, left, right, 16)!.Value)
            registers[dest] = source;
          break;
        case MOpcode.Sbb:
          var (cl, cr) = comparison!.Value;
          registers[dest] = cl < cr ? ushort.MaxValue : (ushort)0;
          comparison = null;
          break;
        case MOpcode.Mov:
          registers[dest] = source;
          break;
        case MOpcode.Xor:
          registers[dest] ^= source;
          comparison = null;
          break;
        case MOpcode.And:
          registers[dest] &= source;
          comparison = null;
          break;
        default:
          throw new InvalidOperationException($"unexpected instruction {instruction}");
      }
    }
    throw new InvalidOperationException("missing return");
  }

  // Numbered statements and INTEGER suffixes are shared by every advertised dialect, including
  // interpreters and the first QuickBASIC generations. READ keeps the operands runtime values.
  private const string _portableMinMax = """
    10 FOR I% = 1 TO 5
    20 READ A%, B%
    30 IF A% > B% THEN M% = A% ELSE M% = B%
    40 IF A% < B% THEN N% = A% ELSE N% = B%
    50 PRINT N%; M%
    60 NEXT I%
    70 DATA -32768,32767,32767,-32768,-1,0,0,-1,-1,-1
    80 END
    """;

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableMinMax_ThenEveryDialectAgreesInBothOptimizerModes(Dialect dialect) {
    var faithful = ExecuteMinMax(_portableMinMax, dialect, optimize: false);
    var optimized = ExecuteMinMax(_portableMinMax, dialect, optimize: true);
    Assert.That(optimized, Is.EqualTo(faithful));
    Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "-32768", "32767", "-32768", "32767", "-1", "0", "-1", "0", "-1", "-1" }));
  }

  [TestCase("INTEGER", "MIN%", "MAX%", "-32768,32767,32767,-32768,-1,0,0,-1,-1,-1",
    "-32768 32767 -32768 32767 -1 0 -1 0 -1 -1")]
  [TestCase("LONG", "MIN", "MAX", "-2147483648,2147483647,2147483647,-2147483648,65535,65536,65536,65535,-1,-1",
    "-2147483648 2147483647 -2147483648 2147483647 65535 65536 65535 65536 -1 -1")]
  public void Run_Given486MinMax_ThenEmittedExecutableMatchesTheReference(
      string type, string min, string max, string data, string expected) {
    var source = $"""
      $CPU 80486
      DIM a AS {type}, b AS {type}, i AS INTEGER
      FOR i = 1 TO 5
        READ a, b
        PRINT {min}(a, b); {max}(a, b)
      NEXT i
      DATA {data}
      END
      """;
    var faithful = ExecuteMinMax(source, Dialect.Pb36, optimize: false);
    var optimized = ExecuteMinMax(source, Dialect.Pb36, optimize: true);
    Assert.That(optimized, Is.EqualTo(faithful));
    Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(expected.Split(' ')));
  }

  private static string ExecuteMinMax(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var execution = Cpu8086.Run(image);
    Assert.That(execution.ExitCode, Is.Zero);
    return execution.Output;
  }
}
