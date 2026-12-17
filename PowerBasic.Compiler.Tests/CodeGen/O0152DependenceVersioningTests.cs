using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class O0152DependenceVersioningTests {

  private const string _program = """
    $CPU 80586 MMX
    $OPTIMIZE SPEED
    DECLARE FUNCTION Opaque%(BYVAL v%)
    SUB Work(a%(), b%(), c%(), BYVAL n%) NOINLINE
      DIM i%
      FOR i% = 0 TO n%
        c%(i% + 1) = a%(i%) + b%(i%)
      NEXT
      PRINT i%
    END SUB
    DIM a%(0 TO 31), b%(0 TO 31), c%(0 TO 31)
    DIM i%
    FOR i% = 0 TO 31
      a%(i%) = Opaque%(i% + 1)
      b%(i%) = Opaque%(i% * 3 + 2)
    NEXT
    Work a%(), b%(), c%(), Opaque%(16)
    FOR i% = 0 TO 17
      PRINT c%(i%);
    NEXT
    PRINT
    Work a%(), b%(), a%(), Opaque%(16)
    FOR i% = 0 TO 17
      PRINT a%(i%);
    NEXT
    PRINT
    Work a%(), b%(), c%(), Opaque%(2)
    PRINT c%(1); c%(2); c%(3)
    Work a%(), b%(), c%(), Opaque%(-1)
    PRINT c%(1); c%(2); c%(3)
    DIM x%(), y%(), z%()
    REDIM x%(0 TO 31), y%(0 TO 31), z%(0 TO 31)
    FOR i% = 0 TO 31
      x%(i%) = Opaque%(i% + 4)
      y%(i%) = Opaque%(i% * 2 + 5)
    NEXT
    Work x%(), y%(), z%(), Opaque%(16)
    FOR i% = 0 TO 17
      PRINT z%(i%);
    NEXT
    PRINT
    Work x%(), b%(), z%(), Opaque%(16)
    FOR i% = 0 TO 17
      PRINT z%(i%);
    NEXT
    PRINT
    END
    FUNCTION Opaque%(BYVAL v%) NOINLINE
      ! nop
      Opaque% = v%
    END FUNCTION
    """;

  private static (byte[] Image, CodeGenerator Generator) Compile(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return (image, generator);
  }

  [Test]
  public void GivenByRefArrays_WhenDisjointOrOverlapping_ThenPackedAndScalarPathsAgreeWithOracle() {
    var (image, generator) = Compile(_program);
    var (scalar, _) = Compile(_program.Replace("$OPTIMIZE SPEED", "$OPTIMIZE OFF", StringComparison.Ordinal));
    var module = generator.BackendModuleForTesting;
    Assert.That(module, Is.Not.Null);
    Assert.That(generator.BackendRoutedNames, Does.Contain("Work"), "the guarded procedure must route natively");
    Assert.That(module!.Functions.SelectMany(fn => fn.AllInstructions).OfType<IrCall>().Any(call =>
      call.Callee is IrFunction { Name: "rt_packed16_add_segment" }), Is.True,
      "the descriptor-backed loop must actually have a packed path");
    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(image)),
      Is.EqualTo(DosBoxRunner.Normalize(DosBoxRunner.RunMmx(scalar))));
  }
}
