using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Execution-level gate for BYREF record parameters, the ABI class whose routing is what lets the
/// "record parameter" row leave the declining list. A record crosses the call as one near pointer,
/// so the two things worth making observable are that members are read at the right offsets and that
/// the pointer really is the caller's storage: the callee writes through it and the caller prints the
/// result afterwards. A second member past the first proves the offsets rather than only the base.
/// </summary>
[TestFixture]
public sealed class BackendRecordParameterRoutingTests {

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private const string _SOURCE = """
    TYPE T
      a AS INTEGER
      b AS INTEGER
    END TYPE
    FUNCTION Sum(p AS T) AS INTEGER NOINLINE
      Sum = p.a + p.b
    END FUNCTION
    SUB Bump(p AS T) NOINLINE
      p.a = p.a + 10
      p.b = p.b + 20
    END SUB
    DIM q AS T
    q.a = 2
    q.b = 3
    PRINT Sum(q)
    Bump q
    PRINT q.a; q.b
    PRINT Sum(q)
    """;

  [TestCase(false)]
  [TestCase(true)]
  public void Procedure_GivenByrefRecordParameter_ThenMembersAreReadAndWrittenInTheCallersRecord(bool optimize) {
    var routed = new CodeGenerator(Bind(_SOURCE)) { Optimize = optimize};
    var routedImage = routed.EmitExecutable();
    Assert.That(routed.Errors, Is.Empty, "routed: " + string.Join("; ", routed.Errors));
    Assert.That(routed.BackendRoutedNames, Does.Contain("Sum"), "the record-taking function did not route");
    Assert.That(routed.BackendRoutedNames, Does.Contain("Bump"), "the record-mutating sub did not route");

    var actual = Cpu8086.Run(routedImage);
    // 2 + 3, then Bump adds 10 and 20 through the pointer, and the sum is read again: 12 + 23
    Assert.That((actual.Output, actual.ExitCode), Is.EqualTo((" 5 \r\n 12  23 \r\n 35 \r\n", 0)));
  }

  private const string _BYVAL_SOURCE = """
    TYPE T
      a AS INTEGER
      b AS INTEGER
      c AS BYTE
    END TYPE
    SUB Bump(p AS T) NOINLINE
      p.b = p.b + 10
      p.c = p.c + 1
    END SUB
    FUNCTION Change(BYVAL n AS INTEGER, BYVAL p AS T, BYVAL m AS INTEGER) AS INTEGER NOINLINE
      PRINT p.a; p.b; p.c
      p.a = p.a + n
      Bump p
      Change = p.a + p.b + p.c + m
    END FUNCTION
    SUB Separate(BYVAL p AS T, q AS T) NOINLINE
      q.a = 40
      p.b = 50
      PRINT p.a; p.b; q.a; q.b
    END SUB
    DIM q AS T
    q.a = 2
    q.b = 3
    q.c = 200
    DIM answer AS INTEGER
    answer = Change(4, q, 7)
    PRINT answer
    PRINT q.a; q.b; q.c
    Separate q, q
    PRINT q.a; q.b; q.c
    """;

  [TestCase("", "INTEGER", false)]
  [TestCase("", "INTEGER", true)]
  [TestCase("PASCAL ", "INTEGER", false)]
  [TestCase("PASCAL ", "INTEGER", true)]
  [TestCase("", "BYTE", false)]
  [TestCase("", "BYTE", true)]
  public void Procedure_GivenByvalRecordParameter_ThenCopyInPreservesTheCallerAndParameterOrder(
      string convention, string scalarType, bool optimize) {
    var source = _BYVAL_SOURCE.Replace("FUNCTION Change(", $"FUNCTION Change {convention}(")
      .Replace("SUB Separate(", $"SUB Separate {convention}(")
      .Replace("BYVAL n AS INTEGER", $"BYVAL n AS {scalarType}");
    var routed = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = routed.EmitExecutable();
    Assert.That(routed.Errors, Is.Empty, "routed: " + string.Join("; ", routed.Errors));
    Assert.That(routed.BackendRoutedNames,
      Does.Contain("main").And.Contain("Change").And.Contain("Separate").And.Contain("Bump"));

    var actual = Cpu8086.Run(image);
    Assert.That((actual.Output, actual.ExitCode), Is.EqualTo((
      " 2  3  200 \r\n 227 \r\n 2  3  200 \r\n 2  50  40  3 \r\n 40  3  200 \r\n", 0)));
  }

  [TestCase("CDECL")]
  [TestCase("STDCALL")]
  public void Procedure_GivenForeignByvalRecordConvention_ThenRoutingDoesNotAssumeCopyIn(string convention) {
    var model = Bind($"""
      TYPE T
        a AS INTEGER
      END TYPE
      SUB S {convention} (BYVAL p AS T)
        PRINT p.a
      END SUB
      """);
    Assert.That(CodeGenerator.BackendFilterReason(model.Procedures["S"]),
      Is.EqualTo("filter: parameter type outside the routed ABI (TYPE)"));
  }
}
