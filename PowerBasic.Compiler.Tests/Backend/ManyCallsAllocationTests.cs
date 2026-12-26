using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A module body that passes one constant to many calls: the constant is one virtual register, and
/// the spiller settles it one use per round. The allocation budget counts those uses, so the body is
/// allocated rather than declined at "the spiller ran out of budget".
/// </summary>
[TestFixture]
public sealed class ManyCallsAllocationTests {

  private static string Program(int calls) {
    var source = new System.Text.StringBuilder();
    for (var i = 0; i < calls; ++i)
      source.Append("DECLARE FUNCTION F").Append(i).Append("&(BYVAL a AS LONG)\n");
    source.Append("DIM t AS LONG\n");
    for (var i = 0; i < calls; ++i)
      source.Append("t = t + F").Append(i).Append("&(1)\n");
    source.Append("PRINT t\nEND\n");
    for (var i = 0; i < calls; ++i)
      source.Append("FUNCTION F").Append(i).Append("&(BYVAL a AS LONG)\n  F").Append(i).Append("& = a * 2\nEND FUNCTION\n");
    return source.ToString();
  }

  [TestCase(20)]
  [TestCase(150)]
  public void ModuleBody_GivenOneConstantPassedToManyCalls_ThenItIsAllocated(int calls) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(Program(calls), "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    var generator = new CodeGenerator(model);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo((2 * calls).ToString()));
  }
}
