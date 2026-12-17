using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class JumpTableCompressionTests {

  [TestCase(false, false)]
  [TestCase(false, true)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void Select_GivenGroupedDominatingSwitch_WhenDenseNestedTable_ThenOnlyProvenGuardIsRemoved(
      bool wide, bool changedSubject) {
    var type = wide ? IrType.I32 : IrType.I16;
    var subject = new IrArgument(type, 0, "subject");
    var other = new IrArgument(type, 1, "other");
    var fn = new IrFunction("NestedDispatch", IrType.Void, [subject, other]);
    var entry = fn.CreateBlock("entry");
    var inner = fn.CreateBlock("inner");
    var fallback = fn.CreateBlock("fallback");
    new IrBuilder(fallback).Ret();
    var outer = new IrSwitch(subject, fallback);
    var nested = new IrSwitch(changedSubject ? other : subject, fallback);
    for (var value = -4; value <= 3; ++value) {
      outer.AddCase(value, inner);
      var arm = fn.CreateBlock($"arm{value + 4}");
      nested.AddCase(value, arm);
      new IrBuilder(arm).Ret();
    }
    entry.Append(outer);
    inner.Append(nested);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null);
    var instructions = machine!.Blocks.Where(block => block.Label == inner.Label
      || block.Label.StartsWith(inner.Label + ".", StringComparison.Ordinal))
      .SelectMany(block => block.Instructions).ToArray();
    Assert.Multiple(() => {
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.JmpIndexed), Is.True);
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.Sub), Is.True, "normalization is not a guard");
      Assert.That(instructions.Count(i => i.Opcode == MOpcode.Cmp), Is.EqualTo(changedSubject ? 1 : 0));
      if (wide)
        Assert.That(instructions.Count(i => i.Opcode == MOpcode.Test), Is.EqualTo(changedSubject ? 1 : 0));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Select_GivenAdjacentSwitches_WhenCasesRejoin_ThenDefaultMustNotReachSecondDispatch(bool defaultRejoins) {
    var subject = new IrArgument(IrType.I16, 0, "subject");
    var fn = new IrFunction("AdjacentDispatch", IrType.Void, [subject]);
    var entry = fn.CreateBlock("entry");
    var left = fn.CreateBlock("left");
    var right = fn.CreateBlock("right");
    var fallback = fn.CreateBlock("fallback");
    var second = fn.CreateBlock("second");
    var done = fn.CreateBlock("done");
    new IrBuilder(left).Br(second);
    new IrBuilder(right).Br(second);
    if (defaultRejoins)
      new IrBuilder(fallback).Br(second);
    else
      new IrBuilder(fallback).Ret();
    new IrBuilder(done).Ret();

    var outer = new IrSwitch(subject, fallback);
    var inner = new IrSwitch(subject, done);
    for (var value = -4; value <= 3; ++value) {
      outer.AddCase(value, value < 0 ? left : right);
      var arm = fn.CreateBlock($"arm{value + 4}");
      inner.AddCase(value, arm);
      new IrBuilder(arm).Ret();
    }
    entry.Append(outer);
    second.Append(inner);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null);
    // a guarded dispatch continues in "<label>.table.index<n>" split blocks (O0098)
    var instructions = machine!.Blocks
      .Where(block => block.Label == second.Label || block.Label.StartsWith(second.Label + ".", System.StringComparison.Ordinal))
      .SelectMany(block => block.Instructions).ToList();
    Assert.Multiple(() => {
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.JmpIndexed), Is.True);
      Assert.That(instructions.Count(i => i.Opcode == MOpcode.Cmp), Is.EqualTo(defaultRejoins ? 1 : 0));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Select_GivenUnsignedHighBitCases_WhenNested_ThenSignedTableCoordinatesAreProven(bool wide) {
    var type = wide ? IrType.U32 : IrType.U16;
    var subject = new IrArgument(type, 0, "subject");
    var fn = new IrFunction("UnsignedDispatch", IrType.Void, [subject]);
    var entry = fn.CreateBlock("entry");
    var nested = fn.CreateBlock("nested");
    var fallback = fn.CreateBlock("fallback");
    new IrBuilder(fallback).Ret();
    var outer = new IrSwitch(subject, fallback);
    var inner = new IrSwitch(subject, fallback);
    var limit = 1L << type.Bits;
    for (var value = limit - 4; value < limit; ++value) {
      outer.AddCase(value, nested);
      var arm = fn.CreateBlock($"arm{value}");
      inner.AddCase(value, arm);
      new IrBuilder(arm).Ret();
    }
    entry.Append(outer);
    nested.Append(inner);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);

    var machine = InstructionSelector.TrySelect(fn, new SelectionTarget(Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null);
    // a guarded dispatch continues in "<label>.table.index<n>" split blocks (O0098)
    var instructions = machine!.Blocks
      .Where(block => block.Label == nested.Label || block.Label.StartsWith(nested.Label + ".", System.StringComparison.Ordinal))
      .SelectMany(block => block.Instructions).ToList();
    Assert.Multiple(() => {
      Assert.That(instructions.Any(i => i.Opcode == MOpcode.JmpIndexed), Is.True);
      Assert.That(instructions.Any(i => i.Opcode is MOpcode.Cmp or MOpcode.Test), Is.False);
    });
  }

  [Test]
  public void Assemble_GivenTableBetweenArms_WhenOwnShrinkMakesOffsetsFit_ThenCompresses() {
    var asm = new Assembler { EnableJumpTableCompression = true };
    var first = asm.DefineLabel();
    var last = asm.DefineLabel();
    asm.MarkLabel(first);
    asm.Db(new byte[237]);
    asm.EmitDenseJumpTable([first, last, first, last, first, last, first, last], null);
    asm.MarkLabel(last);
    asm.Ret();

    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(last.Position, Is.EqualTo(255));
      Assert.That(image[247..255], Is.EqualTo(new byte[] { 0, 255, 0, 255, 0, 255, 0, 255 }));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Assemble_GivenByteIndexTable_WhenFinalOrPostLink_ThenOnlyFinalImageUsesOffsets(bool postLink) {
    var asm = new Assembler { EnableJumpTableCompression = true };
    var first = asm.DefineLabel();
    var last = asm.DefineLabel();
    asm.EmitDenseJumpTable([first, last], [0, 1, 0, 1, 0, 1, 0, 1]);
    asm.MarkLabel(first);
    asm.Nop();
    asm.MarkLabel(last);
    asm.Ret();

    var image = postLink ? asm.ToPostLinkRelocatable() : asm.ToRelocatable();
    Assert.Multiple(() => {
      Assert.That(first.Position, Is.EqualTo(postLink ? 22 : 18));
      Assert.That(image.Relocations.Count(r => r.Kind == AsmRelocationKind.Absolute), Is.EqualTo(postLink ? 4 : 2));
      if (!postLink)
        Assert.That(image.Image[10..18], Is.EqualTo(new byte[] { 0, 1, 0, 1, 0, 1, 0, 1 }));
    });
  }

  [TestCase(255, true)]
  [TestCase(256, false)]
  public void Assemble_GivenTargetDistance_WhenRelaxing_ThenOffsetsFitExactlyOneByte(int distance, bool compressed) {
    var asm = new Assembler { EnableJumpTableCompression = true };
    var first = asm.DefineLabel();
    var last = asm.DefineLabel();
    asm.EmitDenseJumpTable([first, last, first, last, first, last, first, last], null);
    asm.MarkLabel(first);
    asm.Db(new byte[distance]);
    asm.MarkLabel(last);
    asm.Ret();
    var image = asm.ToArray();
    if (compressed) {
      Assert.Multiple(() => {
        Assert.That(image[..2], Is.EqualTo(new byte[] { 0x8A, 0x9F }));
        Assert.That(image[8..10], Is.EqualTo(new byte[] { 0xFF, 0xE3 }));
        Assert.That(image[10..18], Is.EqualTo(new byte[] { 0, 255, 0, 255, 0, 255, 0, 255 }));
        Assert.That(first.Position, Is.EqualTo(18));
      });
    } else {
      Assert.That(image[2..4], Is.EqualTo(new byte[] { 0xFF, 0xA7 }));
      Assert.That(first.Position, Is.EqualTo(22));
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenGroupedCasesAndHoles_WhenSizeOrSpeed_ThenOutputMatchesUnoptimized(bool size) {
    const string source = """
      DIM x AS INTEGER
      FOR i% = 1 TO 19
        READ x
        SELECT CASE x
          CASE -4, 0, 4, 8
            PRINT "a"
          CASE -3, 1, 5, 9
            PRINT "b"
          CASE -2, 2, 6, 10
            PRINT "c"
          CASE ELSE
            PRINT "z"
        END SELECT
      NEXT
      DATA -32768,-6,-5,-4,-3,-2,-1,0,1,2,3,4,5,6,7,8,9,10,32767
      END
      """;
    byte[] Compile(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty);
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSize = size, OptimizeSpeed = !size };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty);
      return image;
    }
    Assert.That(Cpu8086.Run(Compile(true)).Output, Is.EqualTo(Cpu8086.Run(Compile(false)).Output));
  }
}
