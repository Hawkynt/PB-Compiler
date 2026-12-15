using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class BranchTailMergeTests {

  [TestCase(true, false, false, true)]
  [TestCase(true, false, true, true)]
  [TestCase(false, false, false, false)]
  [TestCase(true, true, false, false)]
  public void Merge_GivenSiblingArms_ThenOnlyCongruentProfitableTailsShare(
      bool enabled, bool differentFixup, bool fallthrough, bool merged) {
    var asm = new Assembler { EnableBranchTailMerge = enabled };
    var join = asm.DefineLabel();
    var callee = asm.DefineLabel();
    var other = asm.DefineLabel();
    var second = asm.DefineLabel();

    asm.Mov(Reg.BX, 1);
    var firstStart = asm.Position;
    asm.Mov(Reg.AX, 7);
    var firstCall = asm.Position;
    asm.Call(callee);
    var firstBodyEnd = asm.Position;
    asm.JmpNear(join);
    var firstEnd = asm.Position;

    asm.MarkLabel(second);
    asm.Mov(Reg.BX, 2);
    var secondStart = asm.Position;
    asm.Mov(Reg.AX, 7);
    var secondCall = asm.Position;
    asm.Call(differentFixup ? other : callee);
    var secondBodyEnd = asm.Position;
    if (!fallthrough)
      asm.JmpNear(join);
    var secondEnd = asm.Position;
    asm.MarkLabel(join);
    asm.Ret();
    asm.MarkLabel(callee);
    asm.Ret();
    asm.MarkLabel(other);
    asm.Ret();

    var originalSize = asm.Position;
    asm.MergeBranchTails([
      new([firstStart, firstCall], firstBodyEnd, firstEnd, join, true),
      new([secondStart, secondCall], secondBodyEnd, secondEnd, join, !fallthrough),
    ]);

    var image = asm.ToArray();
    Assert.That(image.Length, Is.EqualTo(originalSize - (merged ? 6 : 0)));
    if (!merged)
      return;

    var jump = fallthrough ? firstStart : second.Position + 3;
    Assert.That(image[jump], Is.EqualTo(0xE9));
    var displacement = unchecked((short)(image[jump + 1] | image[jump + 2] << 8));
    Assert.That(jump + 3 + displacement, Is.EqualTo(fallthrough ? second.Position + 3 : firstStart));
  }

  [Test]
  public void Merge_GivenInteriorLabel_ThenTheSuffixIsNotRemoved() {
    var asm = new Assembler { EnableBranchTailMerge = true };
    var join = asm.DefineLabel();
    var first = asm.Position;
    asm.Mov(Reg.AX, 7);
    asm.Mov(Reg.BX, 8);
    var firstBodyEnd = asm.Position;
    asm.JmpNear(join);
    var firstEnd = asm.Position;
    var second = asm.Position;
    asm.Mov(Reg.AX, 7);
    asm.MarkLabel("interior");
    asm.Mov(Reg.BX, 8);
    var secondBodyEnd = asm.Position;
    asm.JmpNear(join);
    var secondEnd = asm.Position;
    asm.MarkLabel(join);
    asm.Ret();

    asm.MergeBranchTails([
      new([first], firstBodyEnd, firstEnd, join, true),
      new([second], secondBodyEnd, secondEnd, join, true),
    ]);
    Assert.That(asm.ToArray().Length, Is.EqualTo(19));
  }

  [Test]
  public void Merge_GivenOneByteFallthroughTail_ThenNoLargerJumpIsInserted() {
    var asm = new Assembler { EnableBranchTailMerge = true };
    var join = asm.DefineLabel();
    asm.Push(Reg.AX);
    var bodyEnd = asm.Position;
    asm.JmpNear(join);
    var firstEnd = asm.Position;
    asm.Push(Reg.AX);
    var secondEnd = asm.Position;
    asm.MarkLabel(join);
    asm.Ret();
    // Two copies and a three-byte jump cost six bytes; sharing with a fallthrough saves one.
    asm.MergeBranchTails([
      new([0], bodyEnd, firstEnd, join, true),
      new([firstEnd], secondEnd, secondEnd, join, false),
    ]);
    Assert.That(asm.ToArray().Length, Is.EqualTo(5));
  }

  private static IEnumerable<TestCaseData> Dialects() {
    foreach (var dialect in Enum.GetValues<Dialect>())
      foreach (var optimize in new[] { false, true })
        yield return new TestCaseData(dialect, optimize);
  }

  [TestCaseSource(nameof(Dialects))]
  public void Run_GivenBothBranchArms_ThenOutputMatchesInBothModes(Dialect dialect, bool optimize) {
    const string source = """
      10 FOR I% = 1 TO 2
      20 IF I% = 1 THEN V% = 10: PRINT V%: PRINT 99 ELSE V% = 20: PRINT V%: PRINT 99
      30 NEXT I%
      40 END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "10", "99", "20", "99" }));
    });
  }
}
