using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class SegmentRegisterAllocationTests {

  private static MOperand.Register R(Reg register, MRegSize size = MRegSize.Word)
    => new(MReg.Physical_(register, size));

  private static MOperand.Memory Heap(int offset, string cell = "rt_arrseg")
    => new(MReg.Physical_(Reg.SI), null, 1, offset, MRegSize.Word, SegmentCell: cell);

  private static MOperand.Memory Far(int offset)
    => new(MReg.Physical_(Reg.SI), null, 1, offset, MRegSize.Word, Segment: MReg.Physical_(Reg.BX));

  private static MInstr Load(Reg destination, MOperand source)
    => new(MOpcode.Mov, [R(destination), source], new([0], [], false, false, true, false));

  private static MInstr Store(MOperand destination)
    => new(MOpcode.Mov, [destination, R(Reg.AX)], new([], [1], false, false, false, true));

  private static MInstr Set(Reg register, MRegSize size = MRegSize.Word)
    => new(MOpcode.Mov, [R(register, size), new MOperand.Immediate(9)], new([0], [], false, false, false, false));

  private static byte[] Emit(bool optimize, bool schedule, params MInstr[][] bodies) {
    var function = new X86MachineFunction("segment");
    for (var i = 0; i < bodies.Length; ++i) {
      var block = new MBlock("block" + i);
      block.Instructions.AddRange(bodies[i]);
      function.Blocks.Add(block);
    }
    if (optimize)
      MachineOptimizationState.Mark(function);
    var asm = new Assembler { EnableSchedule = schedule, EnableLoadForwarding = schedule };
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0,
      resolveData: name => Mem.Word(asm.Lbl(name)), allowFrameElision: true);
    asm.Ret();
    asm.MarkLabel("callee");
    asm.Ret();
    asm.MarkLabel("rt_arrseg");
    asm.Dw(0x2000);
    asm.MarkLabel("rt_strseg");
    asm.Dw(0x3000);
    asm.MarkLabel("rt_defseg");
    asm.Dw(0);
    return asm.ToArray();
  }

  private static int Count(byte[] image, byte first, byte second) {
    var count = 0;
    for (var i = 0; i + 1 < image.Length; ++i)
      if (image[i] == first && image[i + 1] == second)
        ++count;
    return count;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenSameHeapAcrossLoadsAndStores_WhenOptimized_ThenEsLoadsOnce(bool schedule) {
    MInstr[] body = [Load(Reg.AX, Heap(0)), Set(Reg.CX), Store(Heap(2)), Load(Reg.DX, Heap(4))];
    var optimized = Emit(true, schedule, body);
    var plain = Emit(false, false, body);
    Assert.Multiple(() => {
      Assert.That(Count(optimized, 0x8E, 0x06), Is.EqualTo(1));
      Assert.That(Count(plain, 0x8E, 0x06), Is.EqualTo(3));
      Assert.That(optimized.Count(value => value == 0x26), Is.EqualTo(3), "every ES prefix remains");
    });
  }

  [Test]
  public void Emit_GivenAComputedSegment_WhenItsRegisterIsUnchanged_ThenEsLoadsOnce() {
    var code = Emit(true, false, [Load(Reg.AX, Far(0)), Set(Reg.CX), Load(Reg.DX, Far(2))]);
    Assert.That(Count(code, 0x8E, 0xC3), Is.EqualTo(1));
  }

  [TestCase(Reg.BX, MRegSize.Word)]
  [TestCase(Reg.BL, MRegSize.Byte)]
  [TestCase(Reg.BH, MRegSize.Byte)]
  [TestCase(Reg.EBX, MRegSize.Dword)]
  public void Emit_GivenAWriteToTheSegmentRegisterAlias_ThenReloadsEs(Reg register, MRegSize size) {
    var code = Emit(true, false, [Load(Reg.AX, Far(0)), Set(register, size), Load(Reg.DX, Far(2))]);
    Assert.That(Count(code, 0x8E, 0xC3), Is.EqualTo(2));
  }

  [Test]
  public void Emit_GivenAHeapSwitchOrPossiblyAliasingStore_ThenReloadsEs() {
    var code = Emit(true, false, [
      Load(Reg.AX, Heap(0)), Load(Reg.CX, Heap(2, "rt_strseg")), Load(Reg.DX, Heap(4)),
      Store(new MOperand.Memory(MReg.Physical_(Reg.BX), null, 1, 0, MRegSize.Word)),
      Load(Reg.AX, Heap(6))
    ]);
    Assert.That(Count(code, 0x8E, 0x06), Is.EqualTo(4));
  }

  [Test]
  public void Emit_GivenCallOrInlineAsmOrBlockEntry_ThenReloadsEs() {
    var call = new MInstr(MOpcode.Call, [new MOperand.LabelRef("callee")], MInstrEffect.None);
    var inline = new MInstr(MOpcode.InlineAsm,
      [new MOperand.InlineAsmText("MOV ES, AX", [], AsmRegisterEffect.Opaque)], MInstrEffect.None);
    var code = Emit(true, false,
      [Load(Reg.AX, Heap(0)), call, Load(Reg.DX, Heap(2)), inline, Load(Reg.AX, Heap(4))],
      [Load(Reg.DX, Heap(6))]);
    Assert.That(Count(code, 0x8E, 0x06), Is.EqualTo(4));
  }

  [Test]
  public void Emit_GivenDefSegOrExplicitSegmentWrite_ThenTheNextAccessReloadsEs() {
    var segmentWrite = new MInstr(MOpcode.Mov, [R(Reg.ES), R(Reg.AX)],
      new([0], [1], false, false, false, false));
    var code = Emit(true, false, [
      Load(Reg.AX, Far(0)), Store(new MOperand.DataCell("rt_defseg", 0, MRegSize.Word)),
      Load(Reg.DX, Far(2)), segmentWrite, Load(Reg.AX, Far(4))
    ]);
    Assert.That(Count(code, 0x8E, 0xC3), Is.EqualTo(3));
  }

  [TestCase(false, 2)]
  [TestCase(true, 1)]
  public void Runtime_GivenSelfAppendFastPaths_ThenHeapSegmentIsLoadedOnlyAsRequired(bool optimize, int expected) {
    var asm = new Assembler();
    var runtime = new DosRuntime { EnableTargetOptimizations = optimize };
    runtime.EmitEntry(asm, asm.DefineLabel());
    runtime.EmitProcedures(asm);
    int Loads(Label start, Label end) => asm.LabelReferences().Count(reference =>
      reference.Target.Name == "rt_strseg" && reference.Position >= start.Position && reference.Position < end.Position);
    Assert.Multiple(() => {
      Assert.That(Loads(runtime.StrCatLit, runtime.StrCatVar), Is.EqualTo(expected), "literal append");
      Assert.That(Loads(runtime.StrCatVar, runtime.StrCatN), Is.EqualTo(expected), "variable append");
    });
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenPortableArrayAndStringStatements_ThenBothModesPrintTheSameValues(Dialect dialect) {
    const string source = """
      10 DIM N%(2)
      20 N%(1) = 17
      30 N%(2) = 25
      40 PRINT N%(1) + N%(2)
      50 A$ = "a"
      60 B$ = "b"
      70 A$ = A$ + "x"
      80 A$ = A$ + B$
      90 PRINT A$
      100 END
      """;
    var plain = Run(source, dialect, false);
    Assert.That(Run(source, dialect, true), Is.EqualTo(plain));
    Assert.That(plain.Replace("\\r\\n", "|"), Is.EqualTo(" 42 |axb|"));
  }

  [Test]
  public void Run_GivenHeapAccessesAndStringAppends_ThenBothModesAgreeWithExpectedOutput() {
    const string source = """
      DIM DYNAMIC a%(0 TO 7)
      a%(0) = 17
      a%(1) = 25
      PRINT a%(0) + a%(1)
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "b"
      PRINT #1, "a"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, b$
      LINE INPUT #1, a$
      CLOSE #1
      a$ = a$ + "x"
      a$ = a$ + b$
      PRINT a$
      END
      """;
    var plain = Run(source, Dialect.Pb36, false);
    Assert.That(Run(source, Dialect.Pb36, true), Is.EqualTo(plain));
    Assert.That(plain.Replace("\r\n", "|"), Is.EqualTo(" 42 |axb|"));
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect),
      "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
