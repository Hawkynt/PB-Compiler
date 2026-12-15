using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class MicroOpSelectionTests {
  [TestCase(CpuTier.I8086, true, true)]
  [TestCase(CpuTier.I80286, true, true)]
  [TestCase(CpuTier.I80386, true, true)]
  [TestCase(CpuTier.I80486, false, false)]
  [TestCase(CpuTier.Pentium, false, false)]
  [TestCase(CpuTier.P6, false, true)]
  public void GivenSpeedObjective_WhenPriced_ThenSelectsTargetSpecificForms(
      CpuTier tier, bool compactLoop, bool compactXlat) {
    var speed = new TargetCost(tier, CostObjective.Speed);
    var size = new TargetCost(tier, CostObjective.Size);
    Assert.Multiple(() => {
      Assert.That(speed.PreferLoopInstruction, Is.EqualTo(compactLoop));
      Assert.That(speed.PreferXlatInstruction, Is.EqualTo(compactXlat));
      Assert.That(size.PreferLoopInstruction, Is.True);
      Assert.That(size.PreferXlatInstruction, Is.True);
    });
  }

  [Test]
  public void GivenExplicitInstructions_WhenAssembled_ThenKeepTheirExactEncoding() {
    var asm = new Assembler { Allow386Jcc = true };
    var top = asm.MarkLabel("top");
    asm.Xlat();
    asm.Loop(top);
    Assert.That(asm.ToArray(), Is.EqualTo(new byte[] { 0xD7, 0xE2, 0xFD }));
  }

  private const string _BODY = """
    DIM s AS STRING, needle AS STRING
    READ s, needle
    PRINT "["; REMOVE$(s, needle); "]"
    READ s, needle
    PRINT "["; REMOVE$(s, needle); "]"
    READ s, needle
    PRINT "["; REMOVE$(s, needle); "]"
    DATA "banana", "an", "xxab", "abc", "abc", ""
    END
    """;

  private static byte[] Compile(string cpu, string objective, bool optimize, string body) {
    var source = $"$CPU {cpu}\n$OPTIMIZE {objective}\n" + body;
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return image;
  }

  private static bool Contains(ReadOnlySpan<byte> image, ReadOnlySpan<byte> sequence)
    => image.IndexOf(sequence) >= 0;

  [TestCase("8086", "SPEED", true, false)]
  [TestCase("80386", "SPEED", true, false)]
  [TestCase("80486", "SPEED", true, true)]
  [TestCase("80586", "SPEED", true, true)]
  [TestCase("80486", "SIZE", true, false)]
  [TestCase("80486", "SPEED", false, false)]
  public void GivenRemoveComparison_WhenCompiled_ThenSelectsEquivalentCountedBranch(
      string cpu, string objective, bool optimize, bool expanded) {
    var image = Compile(cpu, objective, optimize, _BODY);
    Assert.Multiple(() => {
      Assert.That(Contains(image, [0x46, 0x43, 0x49, 0x75]), Is.EqualTo(expanded),
        "INC SI / INC BX / DEC CX / JNZ");
      Assert.That(Contains(image, [0x46, 0x43, 0xE2]), Is.EqualTo(!expanded),
        "INC SI / INC BX / LOOP");
      Assert.That(Cpu8086.Run(image).Output.Trim().Replace("\r\n", "|"), Is.EqualTo("[ba]|[xxab]|[abc]"));
    });
  }

  [TestCase("8086", false)]
  [TestCase("80486", true)]
  [TestCase("80586", true)]
  [TestCase("80686", false)]
  public void GivenHorspoolLookup_WhenCompiledForSpeed_ThenPricesIndexSetup(string cpu, bool expanded) {
    var image = Compile(cpu, "SPEED", true, """
      DIM s AS STRING
      READ s
      PRINT INSTR(s, "BEGIN")
      READ s
      PRINT INSTR(s, "BEGIN")
      DATA "xxBEGINyy", "xxBEGIXyy"
      END
      """);
    Assert.That(Contains(image, [0x30, 0xE4, 0x89, 0xC7, 0x8A, 0x01]), Is.EqualTo(expanded), "MOV AL,[BX+DI]");
    var output = Cpu8086.Run(image).Output.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    Assert.That(output, Is.EqualTo(new[] { "3", "0" }));
  }
}
