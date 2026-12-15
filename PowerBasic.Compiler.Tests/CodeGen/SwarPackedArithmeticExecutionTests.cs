using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class SwarPackedArithmeticExecutionTests {
  [TestCase("8086", "a(i%) + b(i%)", "add")]
  [TestCase("8086", "a(i%) - b(i%)", "sub")]
  [TestCase("8086", "a(i%) AND b(i%)", "and")]
  [TestCase("8086", "a(i%) OR b(i%)", "or")]
  [TestCase("8086", "a(i%) XOR b(i%)", "xor")]
  [TestCase("8086", "NOT a(i%)", "not")]
  [TestCase("80386", "a(i%) + b(i%)", "add")]
  [TestCase("80386", "a(i%) - b(i%)", "sub")]
  [TestCase("80386", "a(i%) XOR b(i%)", "xor")]
  public void Execute_GivenHighBitsAndOddTail_ThenEveryByteMatchesScalar(string cpu, string expression, string kernel) {
    var packed = Compile(Program(cpu, "SPEED", expression));
    var scalar = Compile(Program(cpu, "OFF", expression));
    Assert.That(Calls(packed.Generator), Does.Contain("rt_packed8_" + kernel),
      "the optimized program must exercise the packed kernel:\n" + IrPrinter.Print(packed.Generator.BackendModuleForTesting!));
    Assert.That(Calls(scalar.Generator), Does.Not.Contain("rt_packed8_" + kernel));
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(packed.Image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.Run(scalar.Image))));
  }

  private static string[] Calls(CodeGenerator generator) => generator.BackendModuleForTesting!.Functions
    .SelectMany(function => function.AllInstructions).OfType<IrCall>()
    .Select(call => (call.Callee as IrFunction)?.Name ?? "").ToArray();

  private static (byte[] Image, CodeGenerator Generator) Compile(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendModuleForTesting, Is.Not.Null);
    return (image, generator);
  }

  // Keep the 103-element loop above the full-unroll threshold; sentinels surround it.
  private static string Program(string cpu, string mode, string expression) => $"""
    $CPU {cpu}
    $OPTIMIZE {mode}
    DECLARE FUNCTION Opaque%(BYVAL v%)
    DIM a(0 TO 105) AS BYTE, b(0 TO 105) AS BYTE, c(0 TO 105) AS BYTE
    DIM i%
    FOR i% = 0 TO 105
      a(i%) = Opaque%((i% * 127 + 255) MOD 256)
      b(i%) = Opaque%((i% * 131 + 1) MOD 256)
      c(i%) = Opaque%(77)
    NEXT
    FOR i% = 1 TO 103
      c(i%) = {expression}
    NEXT
    PRINT i%
    FOR i% = 0 TO 105
      PRINT c(i%)
    NEXT
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;
}
