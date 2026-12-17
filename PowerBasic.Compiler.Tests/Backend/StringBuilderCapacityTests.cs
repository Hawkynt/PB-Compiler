using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class StringBuilderCapacityTests {

  private const string _SOURCE = """
    10 DIM p$(2)
    20 p$(1) = "ab"
    30 p$(2) = "xyz"
    40 s$ = "start:"
    50 FOR i% = 1 TO 120
    60 j% = 1 + (i% MOD 2)
    70 t$ = SPACE$(200)
    80 s$ = s$ + p$(j%) + ","
    90 NEXT i%
    100 PRINT LEN(s$)
    110 PRINT LEFT$(s$, 20)
    120 PRINT RIGHT$(s$, 14)
    130 PRINT p$(1); p$(2)
    140 PRINT LEN(t$)
    150 END
    """;

  private static IEnumerable<TestCaseData> Cases()
    => from dialect in Enum.GetValues<Dialect>()
       from optimize in new[] { false, true }
       select new TestCaseData(dialect, optimize);

  [TestCaseSource(nameof(Cases))]
  [Category("Slow")]
  public void Run_GivenDisplacedBuilderAndVariableSuffixes_ThenBytesAndBorrowedSourcesSurvive(
      Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    var expected = "start:" + string.Concat(Enumerable.Repeat("xyz,ab,", 60));
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Replace("\r\n", "\n"), Is.EqualTo(
        $" {expected.Length} \n{expected[..20]}\n{expected[^14..]}\nabxyz\n 200 \n"));
    });
  }

  [Test]
  public void Run_GivenSpareCapacityAndALaterAllocation_ThenAppendsKeepHandleAndCompactionReclaimsCapacity() {
    var asm = new Assembler();
    var runtime = new DosRuntime();
    var main = asm.DefineLabel("builder_main");
    var failure = asm.DefineLabel("builder_failure");
    var target = asm.DefineLabel("builder_target");
    var source = asm.DefineLabel("builder_source");
    var hole = asm.DefineLabel("builder_hole");
    var abc = asm.DefineLabel("builder_abc");
    var d = asm.DefineLabel("builder_d");
    var e = asm.DefineLabel("builder_e");

    runtime.EmitEntry(asm, main);
    runtime.EmitProcedures(asm);
    asm.MarkLabel(main);
    asm.Mov(Reg.CX, 10);
    asm.Call(runtime.StrAlloc);
    asm.Mov(Mem.Word(hole), Reg.AX);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Mov(Reg.SI, Imm.OffsetOf(abc));
    asm.Mov(Reg.CX, 3);
    asm.Call(runtime.StrCatLit);
    asm.Mov(Mem.Word(target), Reg.AX);

    asm.Mov(Reg.SI, Imm.OffsetOf(e));
    asm.Mov(Reg.CX, 1);
    asm.Push(Reg.DS);
    asm.Pop(Reg.DX);
    asm.Call(runtime.StrMem); // displace the target from the heap top
    asm.Mov(Mem.Word(source), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(target));
    asm.Mov(Reg.SI, Imm.OffsetOf(d));
    asm.Mov(Reg.CX, 1);
    asm.Call(runtime.StrCatLit);
    asm.Cmp(Reg.AX, Mem.Word(target));
    asm.Jne(failure);
    asm.Mov(Reg.DX, Mem.Word(source));
    asm.Call(runtime.StrCatVar);
    asm.Cmp(Reg.AX, Mem.Word(target));
    asm.Jne(failure);

    // Reclaim a hole before both strings and the target's one unused capacity byte.
    asm.Mov(Reg.AX, Mem.Word(hole));
    asm.Call(runtime.StrFree);
    asm.Call(asm.Lbl("rt_strcompact"));
    asm.Cmp(Mem.Word(asm.Lbl("rt_strtop")), (Imm)14);
    asm.Jne(failure);
    asm.Mov(Reg.AX, Mem.Word(target));
    asm.Call(runtime.StrPrint);
    asm.Mov(Reg.AX, Mem.Word(source));
    asm.Call(runtime.StrPrint);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(failure);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    asm.MarkLabel(target); asm.Dw(0);
    asm.MarkLabel(source); asm.Dw(0);
    asm.MarkLabel(hole); asm.Dw(0);
    asm.MarkLabel(abc); asm.Db((byte)'a', (byte)'b', (byte)'c');
    asm.MarkLabel(d); asm.Db((byte)'d');
    asm.MarkLabel(e); asm.Db((byte)'e');

    var run = ExecuteRuntime(asm, runtime);
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero, "an append reallocated despite having capacity, or compaction retained spare bytes");
      Assert.That(run.Output, Is.EqualTo("abcdee"));
    });
  }

  private static Cpu8086 ExecuteRuntime(Assembler asm, DosRuntime runtime) {
    runtime.EmitConstants(asm);
    runtime.EmitData(asm);
    asm.MarkLabel("rt_stackmin");
    asm.Dw(0);
    asm.MarkLabel("rt_memend");
    asm.MarkLabel("rt_dataptr");
    asm.Dw(asm.Lbl("rt_datapool"));
    asm.MarkLabel("rt_datapool");
    asm.MarkLabel("rt_dataend");
    var image = asm.ToArray();
    var writer = new MzExeWriter(image) {
      StackPointer = 0xFFFE,
      MinExtraParagraphs = (ushort)((0x10000 - image.Length + 15) / 16 + DosRuntime.ExtraHeapParagraphs),
    };
    writer.AddRelocations(asm.SegmentRelocations);
    return Cpu8086.Run(writer.ToArray());
  }

}
