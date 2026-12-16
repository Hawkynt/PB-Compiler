using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class O0255OverlappingVectorTailTests {

  private static (byte[] Image, string[] Calls) Compile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var main = generator.BackendModuleForTesting?.FindFunction("main");
    Assert.That(main, Is.Not.Null);
    var calls = main!.Blocks.SelectMany(block => block.Instructions).OfType<IrCall>()
      .Select(call => call.Callee).OfType<IrFunction>().Select(function => function.Name).ToArray();
    return (image, calls);
  }

  private static string Loop(string feature, int n, string op = "+", bool inPlace = false) {
    var source = AutoVectorizeTests.Loop($"$CPU 80586 {feature}\n$OPTIMIZE SPEED", op, n,
      inPlace ? "a%(i%) = a%(i%) {0} b%(i%)" : "c%(i%) = a%(i%) {0} b%(i%)");
    var result = inPlace ? "a%" : "c%";
    return source.Replace("  s% = (s% XOR c%(i%)) + i%",
      $"  PRINT {result}(i%)\n  s% = (s% XOR {result}(i%)) + i%")
      .Replace($"NEXT\nFOR i% = 1 TO {n}\n  PRINT", $"NEXT\nPRINT i%\nFOR i% = 1 TO {n}\n  PRINT")
      .Replace($"PRINT s%; c%(1); c%({n})", $"PRINT s%; {result}(1); {result}({n})");
  }

  [TestCase("MMX")]
  [TestCase("SSE2")]
  [TestCase("AVX2")]
  [TestCase("AVX512")]
  public void Compile_GivenDisjointArraysAndRemainder_ThenSelectsOverlappingKernel(string feature) {
    var (_, calls) = Compile(Loop(feature, 103));
    Assert.That(calls, Does.Contain("rt_packed16_add_overlap"));
  }

  [TestCase(96)]
  [TestCase(4)]
  public void Compile_GivenNoRemainderOrTooFewElements_ThenDoesNotOverlap(int n) {
    var (_, calls) = Compile(Loop("MMX", n));
    Assert.That(calls, Does.Not.Contain("rt_packed16_add_overlap"));
  }

  [Test]
  public void Compile_GivenCheckedAdd_ThenDoesNotOverlap() {
    var source = Loop("MMX", 103).Replace("$OPTIMIZE SPEED", "$OPTIMIZE SPEED\n$ERROR OVERFLOW ON");
    var (_, calls) = Compile(source);
    Assert.That(calls, Does.Not.Contain("rt_packed16_add_overlap"));
  }

  [TestCase(101, "+")]
  [TestCase(102, "+")]
  [TestCase(103, "+")]
  [TestCase(103, "-")]
  [TestCase(103, "AND")]
  [TestCase(103, "OR")]
  [TestCase(103, "XOR")]
  [TestCase(103, "*")]
  public void Execute_GivenOverlappingTail_ThenEveryElementMatchesScalar(int n, string op) {
    var source = Loop("MMX", n, op);
    var (image, calls) = Compile(source);
    Assert.That(calls.Any(name => name.StartsWith("rt_packed16_") && name.EndsWith("_overlap")), Is.True);
    var (scalar, _) = Compile(source.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF"));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }

  [Test]
  public void Execute_GivenNonzeroStart_ThenBothSentinelsAndEveryElementMatchScalar() {
    var source = Loop("MMX", 105)
      .Replace("FOR i% = 1 TO 105\n  c%(i%) = a%(i%) + b%(i%)",
        "c%(1) = Opaque%(1234)\nc%(105) = Opaque%(-4321)\nFOR i% = 2 TO 104\n  c%(i%) = a%(i%) + b%(i%)");
    Assert.That(source, Does.Contain("FOR i% = 2 TO 104"), "the fixture must use a subrange");
    var (image, calls) = Compile(source);
    Assert.That(calls, Does.Contain("rt_packed16_add_overlap"));
    var (scalar, _) = Compile(source.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF"));
    var output = DosBoxRunner.Normalize(DosBoxRunner.RunMmx(image));
    Assert.That(output, Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
    Assert.That(output, Does.Contain("1234").And.Contain("-4321"));
  }

  [Test]
  public void Execute_GivenInPlaceAdd_ThenKeepsScalarTailAndMatchesScalar() {
    var source = Loop("MMX", 103, inPlace: true);
    var (image, calls) = Compile(source);
    Assert.That(calls, Does.Contain("rt_packed16_add"));
    Assert.That(calls, Does.Not.Contain("rt_packed16_add_overlap"));
    var (scalar, _) = Compile(source.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF"));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
}
