using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class PartialEvaluationObservableTests {

  private const string _SOURCE = """
    FOR n% = 1 TO 3
      PRINT Pick%(1, n%)
      PRINT Pick%(2, n%)
      PRINT Pick%(n%, n%)
    NEXT n%
    END
    FUNCTION Pick%(BYVAL mode%, BYVAL value%)
      IF mode% = 1 THEN
        PRINT "one";
        Pick% = value% + mode% * 10
      ELSE
        PRINT "other";
        Pick% = value% - mode% * 10
      END IF
    END FUNCTION
    """;

  [TestCase(false)]
  [TestCase(true)]
  public void MixedModes_GivenObservableEffects_ThenResidualProgramPrintsIdenticalBytes(bool optimize) {
    var expected = Run(_SOURCE, optimize: false);
    var module = IrLowering.TryLowerModule(Bind(_SOURCE), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    module!.OwnsProcedureAbi = true;
    foreach (var function in module.Functions)
      if (!function.IsDeclaration)
        Mem2Reg.Run(function);

    Assert.That(PartialEvaluation.Run(module), Is.GreaterThan(0));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(Run(IrBasicWriter.Write(module), optimize), Is.EqualTo(expected));
    Assert.That(Run(_SOURCE, optimize), Is.EqualTo(expected));
  }

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static string Run(string source, bool optimize) {
    var generator = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
