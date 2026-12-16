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
  public void Merge_GivenOneByteTailAndExistingNearJump_ThenSharingStillSavesOneByte() {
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

  [Test]
  public void Merge_GivenShortJumpAndOneByteTail_ThenEqualCostKeepsBoth() {
    var asm = new Assembler { EnableBranchTailMerge = true };
    var join = asm.DefineLabel();
    asm.Push(Reg.AX);
    var firstBodyEnd = asm.Position;
    asm.JmpShort(join);
    var firstEnd = asm.Position;
    asm.Push(Reg.AX);
    var secondEnd = asm.Position;
    asm.MarkLabel(join);
    asm.Ret();
    asm.MergeBranchTails([
      new([0], firstBodyEnd, firstEnd, join, true),
      new([firstEnd], secondEnd, secondEnd, join, false),
    ]);
    Assert.That(asm.ToArray().Length, Is.EqualTo(5));
  }

  [Test]
  public void Emit_GivenThreeMachineArms_ThenTwoCopiesOfTheCommonTailDisappear() {
    byte[] Emit(bool enabled) {
      var asm = new Assembler { EnableBranchTailMerge = enabled };
      var fn = new X86MachineFunction("arms");
      var ax = new MOperand.Register(MReg.Physical_(Reg.AX));
      var bx = new MOperand.Register(MReg.Physical_(Reg.BX));
      var pushEffect = new MInstrEffect([], [0], false, false, false, true);
      for (var index = 0; index < 3; ++index) {
        var arm = new MBlock("arm" + index);
        arm.Instructions.Add(new(MOpcode.Mov, [bx, new MOperand.Immediate(index + 1)],
          new MInstrEffect([0], [], false, false, false, false)));
        // A distinct prefix and four identical one-byte instructions.
        for (var count = 0; count < 4; ++count)
          arm.Instructions.Add(new(MOpcode.Push, [ax], pushEffect));
        if (index != 2)
          arm.Instructions.Add(new(MOpcode.Jmp, [new MOperand.LabelRef("join")], MInstrEffect.None));
        arm.Successors.Add("join");
        fn.Blocks.Add(arm);
      }
      var join = new MBlock("join");
      join.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
      fn.Blocks.Add(join);
      MachineEmitter.Emit(asm, fn, new Dictionary<int, Reg>());
      return asm.ToArray();
    }

    var plain = Emit(false);
    var merged = Emit(true);
    Assert.Multiple(() => {
      Assert.That(merged.Length, Is.EqualTo(plain.Length - 8));
      Assert.That(merged.Count(b => b == 0x50), Is.EqualTo(4));
    });
  }

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_dialects))]
  public void Run_GivenBothBranchArms_ThenOutputMatchesInBothModes(Dialect dialect) {
    const string source = """
      10 FOR I% = 1 TO 2
      20 IF I% = 1 THEN V% = 10: PRINT V%: PRINT 99 ELSE V% = 20: PRINT V%: PRINT 99
      30 NEXT I%
      40 END
      """;
    AssertOutputInBothModes(source, dialect, ["10", "99", "20", "99"]);
  }

  [Test]
  public void Run_GivenThreeCaseArmsAndUnmatchedInput_ThenOnlyMatchingArmsExecuteTheTail() {
    const string source = """
      FOR I% = 1 TO 4
        SELECT CASE I%
          CASE 1
            PRINT 10
            PRINT 99
          CASE 2
            PRINT 20
            PRINT 99
          CASE 3
            PRINT 30
            PRINT 99
        END SELECT
      NEXT I%
      END
      """;
    AssertOutputInBothModes(source, Dialect.Pb36, ["10", "99", "20", "99", "30", "99"]);
  }

  private static void AssertOutputInBothModes(string source, Dialect dialect, string[] expected) {
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
      var run = Cpu8086.Run(image);
      Assert.That(run.ExitCode, Is.Zero);
      return run.Output;
    }

    var plain = Run(false);
    var optimized = Run(true);
    Assert.Multiple(() => {
      Assert.That(plain.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(expected));
      Assert.That(optimized, Is.EqualTo(plain), "the optimizer must preserve every output character");
    });
  }
}
