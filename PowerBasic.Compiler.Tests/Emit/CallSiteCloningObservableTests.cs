using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class CallSiteCloningObservableTests {

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void Range_GivenMixedCallShapes_ThenOutputRemainsIdentical(Dialect dialect, bool optimize) {
    var source = new StringBuilder();
    for (var index = 0; index < 24; ++index)
      source.AppendLine($"PRINT Pick%({3 + index % 2})");
    source.AppendLine("PRINT Pick%(10)");
    source.AppendLine("PRINT Pick%(30000)");
    source.AppendLine("END");
    source.AppendLine("FUNCTION Pick%(BYVAL n%)");
    source.AppendLine("  IF n% < 10 THEN Pick% = 1 ELSE Pick% = 2");
    source.AppendLine("END FUNCTION");

    var program = source.ToString();
    var expected = Run(program, dialect, false);
    Assert.That(Run(program, dialect, optimize), Is.EqualTo(expected));
    var module = IrLowering.TryLowerModule(Bind(program, dialect), out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    module!.OwnsProcedureAbi = true;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration))
      Mem2Reg.Run(function);

    Assert.That(CallSiteCloning.Run(module), Is.GreaterThan(0));
    Assert.That(module.Functions.Any(function => function.Name.Contains("$o0160$shape", StringComparison.Ordinal)),
      Is.True);
    foreach (var function in module.Functions)
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(Run(IrBasicWriter.Write(module), Dialect.Pb36, optimize), Is.EqualTo(expected));
  }

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output;
  }
}
