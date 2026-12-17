using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class SafeOverReadVersioningTests {
  private const string _SOURCE = """
    10 FOR I% = 1 TO 10
    20 READ S$, K%
    30 PRINT INSTR(K%, S$, "x")
    40 NEXT I%
    50 END
    60 DATA "",1,"x",1,"a",1,"ax",1,"xa",1
    70 DATA "aax",1,"axa",1,"xxx",2,"abx",3,"abx",4
    """;

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  private static string Run(Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(_SOURCE, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "emit: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return run.Output;
  }

  [TestCaseSource(nameof(_dialects))]
  [Category("Slow")]
  public void Instr_GivenBoundaryLengthsAndStarts_ThenBothModesAgreeWithBytewiseSearch(Dialect dialect) {
    var baseline = Run(dialect, optimize: false);
    var optimized = Run(dialect, optimize: true);
    Assert.That(optimized, Is.EqualTo(baseline));
    Assert.That(optimized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "0", "1", "0", "2", "1", "3", "2", "2", "3", "0" }));
  }

  // Isolate the actual emitted routine, with a stub for its ownership cleanup.
  // Synthetic descriptors let us position the last logical byte at any offset
  // and poison the accessible suffix (or the next block) with the sought byte.
  private static byte[] ScanImage(string payload, int start, int offset, int top, bool optimize) {
    var asm = new Assembler();
    var runtime = new DosRuntime { EnableTargetOptimizations = optimize };
    runtime.BindDeferred(asm);
    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Add(Reg.AX, 0x1000);
    asm.Mov(Reg.ES, Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_strseg")), Reg.AX);
    asm.Mov(Reg.DI, offset);
    foreach (var character in payload) {
      asm.Mov(Mem.Byte(Reg.DI).Es(), (Imm)character);
      asm.Inc(Reg.DI);
    }
    asm.Mov(Mem.Byte(Reg.DI).Es(), (Imm)'x');
    asm.Mov(Reg.AX, payload.Length == 0 ? 0 : 1);
    asm.Mov(Reg.CX, start);
    asm.Mov(Reg.DX, (Imm)'x');
    asm.Call(runtime.ScanChar);
    asm.Mov(Reg.AH, 0x4C);
    asm.Int(0x21);
    runtime.EmitProcedures(asm, name => name == "scanchar");
    asm.MarkLabel("rt_strfree");
    asm.Ret();
    asm.MarkLabel("rt_strseg");
    asm.Dw(0);
    asm.MarkLabel("rt_strtop");
    asm.Dw((ushort)top);
    asm.MarkLabel("rt_strtab");
    asm.Dw(0);
    asm.Dw(0);
    asm.Dw((ushort)offset);
    asm.Dw((ushort)payload.Length);
    return new MzExeWriter(asm.ToArray()) { StackPointer = 0xFFFE, MinExtraParagraphs = 0x2000 }.ToArray();
  }

  [TestCase("", 1, 4, 4, 0)]
  [TestCase("a", 1, 4, 5, 0)]
  [TestCase("x", 1, 4, 5, 1)]
  [TestCase("aax", 1, 4, 7, 3)]
  [TestCase("axx", 1, 4, 7, 2)]
  [TestCase("aaa", 1, 4, 7, 0)]
  [TestCase("aaa", 1, 4, 20, 0)]
  [TestCase("aax", 1, 4, 20, 3)]
  [TestCase("abx", 2, 4, 7, 3)]
  [TestCase("abx", 4, 4, 7, 0)]
  [TestCase("x", 0, 4, 5, 1)]
  [TestCase("a", 1, 0xFFEF, 0xFFF0, 0)]
  [TestCase("a", 1, 0xFFFF, 0, 0)]
  public void Scan_GivenPaddingOrNoProof_ThenOnlyLogicalBytesCanMatch(
      string payload, int start, int offset, int top, int expected) {
    foreach (var optimize in new[] { false, true })
      Assert.That(Cpu8086.Run(ScanImage(payload, start, offset, top, optimize)).ExitCode,
        Is.EqualTo(expected), $"optimize={optimize}");
  }

  [Test]
  public void Scan_WhenOptimized_ThenContainsWideReadAndFaithfulScanDoesNot() {
    // ES: MOV BX,[DI] is the packed read in the emitted scan, not a byte scan.
    byte[] wideRead = [0x26, 0x8B, 0x1D];
    Assert.That(ScanImage("aaa", 1, 4, 7, true).AsSpan().IndexOf(wideRead), Is.GreaterThanOrEqualTo(0));
    Assert.That(ScanImage("aaa", 1, 4, 7, false).AsSpan().IndexOf(wideRead), Is.EqualTo(-1));
  }
}
