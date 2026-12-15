using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0240: validate the actual word-fill kernel, not an unrelated startup STOSD.</summary>
[TestFixture]
public sealed class O0240ConstantLoopFillTests {

  [TestCase(100, 4660)]
  [TestCase(101, -5)]
  [TestCase(100, -32768)]
  [TestCase(101, 0)]
  public void Run_GivenWordPairsAndTail_When386Speed_ThenMatchesScalar(int count, int pattern) {
    var source = $"""
      $CPU 80386
      $OPTIMIZE SPEED
      DIM A%(0 TO 110)
      A%(0) = 17
      A%({count + 1}) = 29
      A%(3) = 99
      FOR I% = 1 TO {count}
        A%(I%) = {pattern}
      NEXT I%
      PRINT I%
      PRINT A%(0)
      FOR J% = 1 TO {count}
        IF A%(J%) <> {pattern} THEN PRINT "BAD"
      NEXT J%
      PRINT A%({count + 1})
      END
      """;
    var (image, generator) = Compile(source, optimize: true);
    var (scalarImage, _) = Compile(source, optimize: false);
    var actual = Cpu8086.Run(image);
    var scalar = Cpu8086.Run(scalarImage);

    Assert.Multiple(() => {
      Assert.That(actual.ExitCode, Is.Zero);
      Assert.That(scalar.ExitCode, Is.Zero);
      Assert.That(actual.Output, Is.EqualTo(scalar.Output));
      Assert.That(actual.Output.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
        Is.EqualTo(new[] { (count + 1).ToString(), "17", "29" }));
      var call = generator.BackendModuleForTesting!.FindFunction("main")!.AllInstructions.OfType<IrCall>()
        .SingleOrDefault(call => call.Callee is IrFunction { Name: "rt_memfill16" });
      Assert.That(call, Is.Not.Null, "the loop must actually call the word-fill kernel");
      if (call is not null) {
        Assert.That(((IrConstantInt)call.Args.ElementAt(1)).Value, Is.EqualTo(pattern));
        Assert.That(((IrConstantInt)call.Args.ElementAt(2)).Value, Is.EqualTo(count));
      }
      var kernel = Kernel(image, generator);
      Assert.That(Contains(kernel, [0xF3, 0x66, 0xAB]), Is.True, "REP STOSD in the fill kernel");
      Assert.That(kernel.Count(value => value == 0xAB), Is.EqualTo(2),
        "the dword store and the separate word tail are both present");
    });
  }

  [TestCase("8086")]
  [TestCase("80286")]
  public void Emit_GivenPre386Cpu_ThenWordFillHasNoDwordStore(string cpu) {
    var source = $"""
      $CPU {cpu}
      $OPTIMIZE SPEED
      DIM A%(0 TO 100)
      FOR I% = 1 TO 100
        A%(I%) = -5
      NEXT I%
      PRINT A%(100)
      END
      """;
    var (image, generator) = Compile(source, optimize: true);
    var kernel = Kernel(image, generator);
    Assert.Multiple(() => {
      Assert.That(Contains(kernel, [0xF3, 0xAB]), Is.True);
      Assert.That(Contains(kernel, [0xF3, 0x66, 0xAB]), Is.False);
      Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo("-5"));
    });
  }

  private static byte[] Kernel(byte[] image, CodeGenerator generator) {
    var listing = generator.DescribeImage();
    var start = listing.RuntimeLabels.Single(label => label.Name == "rt_memfill16").Offset;
    var code = DosImageCode.ByListingOffset(image);
    var end = listing.RuntimeLabels.Where(label => !label.IsConstant && label.Offset > start)
      .Select(label => label.Offset).Append(Math.Min(listing.CodeLength, code.Length)).Min();
    return code[start..Math.Min(end, code.Length)];
  }

  private static bool Contains(byte[] code, byte[] pattern)
    => Enumerable.Range(0, Math.Max(0, code.Length - pattern.Length + 1))
      .Any(i => code.AsSpan(i, pattern.Length).SequenceEqual(pattern));

  private static (byte[] Image, CodeGenerator Generator) Compile(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    return (image, generator);
  }
}
