using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0227: a repeated word is not a repeated byte, and a fill must preserve its neighbors and counter.</summary>
[TestFixture]
public sealed class O0227ConstantFillTests {

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  private const string _SOURCE = """
    10 DIM A%(103)
    20 A%(1) = 17
    30 A%(103) = 29
    40 FOR I% = 2 TO 102
    50 A%(I%) = 4660
    60 NEXT I%
    70 PRINT I%
    80 PRINT A%(1)
    90 FOR J% = 2 TO 102
    100 IF A%(J%) <> 4660 THEN PRINT "BAD"
    110 NEXT J%
    120 PRINT A%(103)
    130 END
    """;

  [TestCaseSource(nameof(_allDialects))]
  public void Run_GivenWordFill_WhenSpeedOptimized_ThenMatchesScalarOutput(Dialect dialect) {
    var plain = Compile(dialect, _SOURCE, optimize: false, speed: false);
    var optimized = Compile(dialect, _SOURCE, optimize: true, speed: true);
    var baseline = Cpu8086.Run(plain.Image);
    var actual = Cpu8086.Run(optimized.Image);
    Assert.Multiple(() => {
      Assert.That(baseline.ExitCode, Is.Zero);
      Assert.That(actual.ExitCode, Is.Zero);
      Assert.That(actual.Output, Is.EqualTo(baseline.Output));
      Assert.That(actual.Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { "103", "17", "29" }));
    });
  }

  [TestCase(8086, true, true, true)]
  [TestCase(386, true, true, true)]
  [TestCase(8086, true, false, false)]
  [TestCase(8086, false, true, false)]
  public void Emit_GivenConstantFill_ThenOnlySpeedOptimizationUsesWordFill(int cpu, bool optimize, bool speed,
      bool expected) {
    var (image, generator) = Compile(Dialect.Pb36, _SOURCE, optimize, speed, cpu);
    var main = generator.BackendModuleForTesting!.FindFunction("main")!;
    var calls = main.AllInstructions.OfType<IrCall>()
      .Where(call => call.Callee is IrFunction { Name: "rt_memfill16" }).ToList();
    Assert.That(calls.Count, Is.EqualTo(expected ? 1 : 0));
    if (!expected)
      return;
    var listing = generator.DescribeImage();
    var start = listing.RuntimeLabels.Single(label => label.Name == "rt_memfill16").Offset;
    var code = DosImageCode.ByListingOffset(image);
    var end = listing.RuntimeLabels.Where(label => !label.IsConstant && label.Offset > start)
      .Select(label => label.Offset).Append(Math.Min(listing.CodeLength, code.Length)).Min();
    var kernel = code[start..Math.Min(end, code.Length)];
    var opcode = cpu == 386 ? new byte[] { 0xF3, 0x66, 0xAB } : new byte[] { 0xF3, 0xAB };
    Assert.That(Enumerable.Range(0, Math.Max(0, kernel.Length - opcode.Length + 1))
      .Any(i => kernel.AsSpan(i, opcode.Length).SequenceEqual(opcode)), Is.True);
    Assert.That(Cpu8086.Run(image).Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "103", "17", "29" }));
  }

  private static (byte[] Image, CodeGenerator Generator) Compile(Dialect dialect, string source, bool optimize,
      bool speed, int cpu = 8086) {
    if (cpu == 386)
      source = "$CPU 80386\n" + source;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    return (image, generator);
  }
}
