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

  // ---- SegmentReloadFolding: a dynamic array's segment out of its cell ----

  private static readonly MReg _SEGMENT = MReg.Virtual(0), _SECOND = MReg.Virtual(1);

  private static MInstr Reload(MReg segment, MOperand cell)
    => new(MOpcode.Mov, [new MOperand.Register(segment), cell], new([0], [], false, false, true, false));

  private static MOperand.Memory Element(MReg segment, int offset)
    => new(MReg.Physical_(Reg.SI), null, 1, offset, MRegSize.Word, Segment: segment);

  /// <summary>How often the body loads ES at all, and how many instructions read a segment out of a cell.</summary>
  private static (int EsLoads, int Folded) Fold(params MInstr[] body) {
    var function = new X86MachineFunction("segment");
    var block = new MBlock("block0");
    block.Instructions.AddRange(body);
    function.Blocks.Add(block);
    MachineOptimizationState.Mark(function);                // slots from here on are the spiller's
    function.StackSlots.AddRange([2, 2]);
    var folded = SegmentReloadFolding.Run(function);
    var asm = new Assembler();
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg> { [0] = Reg.AX, [1] = Reg.CX }, [], 0,
      resolveData: name => Mem.Word(asm.Lbl(name)));
    asm.MarkLabel("cell");
    asm.Dw(0);
    return (asm.ToArray().Count(value => value == 0x8E), folded);
  }

  private static readonly MOperand.StackSlot _slot = new(0, MRegSize.Word), _otherSlot = new(1, MRegSize.Word);
  private static readonly MOperand.DataCell _cell = new("cell", 0, MRegSize.Word);

  [Test]
  public void Fold_GivenTwoReloadsOfOneSpilledSegment_ThenEsIsLoadedOnceFromTheSlot()
    => Assert.That(Fold(Reload(_SEGMENT, _slot), Load(Reg.DX, Element(_SEGMENT, 0)),
      Reload(_SECOND, _slot), Store(Element(_SECOND, 2))), Is.EqualTo((1, 2)));

  [Test]
  public void Fold_GivenTheSlotIsWrittenInBetween_ThenEsIsLoadedAgain()
    => Assert.That(Fold(Reload(_SEGMENT, _slot), Load(Reg.DX, Element(_SEGMENT, 0)), Store(_slot),
      Reload(_SECOND, _slot), Load(Reg.DX, Element(_SECOND, 2))), Is.EqualTo((2, 2)));

  [Test]
  public void Fold_GivenAnotherSegmentInBetween_ThenEsIsLoadedAgain()
    => Assert.That(Fold(Reload(_SEGMENT, _slot), Load(Reg.DX, Element(_SEGMENT, 0)),
      Reload(_SECOND, _otherSlot), Load(Reg.DX, Element(_SECOND, 2))), Is.EqualTo((2, 2)));

  [Test]
  public void Fold_GivenADataCellAndAStoreThroughMemory_ThenTheCellIsReadAgain()
    => Assert.That(Fold(Reload(_SEGMENT, _cell), Store(Element(_SEGMENT, 0)),
      Reload(_SECOND, _cell), Load(Reg.DX, Element(_SECOND, 2))), Is.EqualTo((2, 2)));

  [Test]
  public void Fold_GivenTheCellIsWrittenBeforeTheAccess_ThenTheReloadStays()
    => Assert.That(Fold(Reload(_SEGMENT, _slot), Store(_slot), Load(Reg.DX, Element(_SEGMENT, 0))), Is.EqualTo((1, 0)));

  [Test]
  public void Fold_GivenAValueUsedForMoreThanTheSegment_ThenTheReloadStays()
    => Assert.That(Fold(Reload(_SEGMENT, _slot), Load(Reg.DX, new MOperand.Register(_SEGMENT)),
      Load(Reg.DX, Element(_SEGMENT, 0))), Is.EqualTo((1, 0)));

  // The capacity append (O0294) writes no block header inside the append, so the unoptimized path
  // loads rt_strseg once too: O0071's saving is subsumed there.
  [TestCase(false, 1)]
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

  [TestCase(true, false, 1, 2)]
  [TestCase(true, true, 0, 0)]
  [TestCase(false, false, 0, 0)]
  public void Emit_GivenAStringCallRun_ThenOnlyProvenRunsUseResidentEntries(
      bool enabled, bool barrier, int expectedLoads, int expectedCalls) {
    var function = new X86MachineFunction("string_run");
    var block = new MBlock("entry");
    MInstr Call(string name) => new(MOpcode.Call, [new MOperand.LabelRef(name)], MInstrEffect.None);
    block.Instructions.Add(Call("rt_strdup"));
    block.Instructions.Add(Set(Reg.CX));
    if (barrier)
      block.Instructions.Add(Call("unknown"));
    block.Instructions.Add(Call("rt_strcatlit"));
    function.Blocks.Add(block);
    MachineOptimizationState.Mark(function);
    var asm = new Assembler { EnableSegmentCallResidency = enabled };
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0,
      resolveData: name => Mem.Word(asm.Lbl(name)), allowFrameElision: true);
    var names = asm.LabelReferences().Select(reference => reference.Target.Name).ToArray();
    Assert.Multiple(() => {
      Assert.That(names.Count(name => name == "rt_strseg"), Is.EqualTo(expectedLoads));
      Assert.That(names.Count(name => name?.EndsWith("_resident", StringComparison.Ordinal) == true),
        Is.EqualTo(expectedCalls));
    });
  }

  [Test]
  public void Emit_GivenTwoProvenVideoAccesses_ThenTheyShareThePackedSegment() {
    var function = new X86MachineFunction("video_run");
    var block = new MBlock("entry");
    MInstr Call(string name) => new(MOpcode.Call, [new MOperand.LabelRef(name)], MInstrEffect.None);
    block.Instructions.Add(Call("rt_pset_mode13_offset"));
    block.Instructions.Add(Set(Reg.CX));
    block.Instructions.Add(Call("rt_peek_vga"));
    function.Blocks.Add(block);
    MachineOptimizationState.Mark(function);
    var asm = new Assembler { EnableSegmentCallResidency = true };
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0,
      resolveData: name => Mem.Word(asm.Lbl(name)), allowFrameElision: true);
    var names = asm.LabelReferences().Select(reference => reference.Target.Name).ToArray();
    Assert.Multiple(() => {
      Assert.That(names, Does.Contain("rt_pset_mode13_offset_resident"));
      Assert.That(names, Does.Contain("rt_peek_vga_resident"));
      Assert.That(names, Does.Not.Contain("rt_strseg"));
    });
  }

  [Test]
  public void Run_GivenDefSegVideoReadsAndWrites_ThenBothModesAgree() {
    const string source = """
      DEF SEG = &HA000
      POKE 100, &H34
      POKE 101, &H12
      PRINT PEEKI(100)
      PRINT PEEK(100); PEEK(101)
      DEF SEG
      END
      """;
    var plain = Run(source, Dialect.Pb36, false);
    Assert.That(Run(source, Dialect.Pb36, true), Is.EqualTo(plain));
    Assert.That(plain.Trim().Replace("\r\n", "|"), Is.EqualTo("4660 | 52  18"));
  }

  [Test]
  public void Runtime_GivenPrivateEntries_ThenTheyUseResidentAllocationAndFree() {
    var asm = new Assembler();
    var runtime = new DosRuntime { EnableTargetOptimizations = true };
    runtime.EmitEntry(asm, asm.DefineLabel());
    runtime.EmitProcedures(asm);
    var start = asm.Lbl("rt_strcat_resident").Position;
    var end = asm.Lbl("rt_strcatlit_resident").Position;
    Assert.That(start, Is.GreaterThanOrEqualTo(0));
    Assert.That(end, Is.GreaterThan(start));
    var names = asm.LabelReferences().Where(reference => reference.Position >= start && reference.Position < end)
      .Select(reference => reference.Target.Name).ToArray();
    Assert.Multiple(() => {
      Assert.That(names, Does.Contain("rt_stralloc_resident"));
      Assert.That(names, Does.Contain("rt_strfree_resident"));
      Assert.That(names, Does.Not.Contain("rt_strseg"));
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
    Assert.That(plain.Replace("\r\n", "|"), Is.EqualTo(" 42 |axb|"));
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
