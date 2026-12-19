using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Execution-level gate for the register-argument conventions. FASTCALL takes its leading arguments
/// in AX,DX,BX and WATCALL in AX,DX,BX,CX; the routed prologue pushes them into the negative frame
/// cells <c>LayoutFrame</c> assigned, after which they are ordinary frame parameters.
///
/// <para>
/// FIVE parameters is the deliberate count: it overflows both register files, so the test observes
/// the boundary between register arguments and the stack arguments behind them - the place where a
/// wrong register order and a wrong overflow push order produce different answers. Every argument is
/// a different value for the same reason, and the two call sites pass different ones so IPCP cannot
/// prove either set constant and fold the parameters away before selection.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendRegisterConventionRoutingTests {

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  /// <summary>Runs the program and reads each printed line with its padding trimmed, joined by '|'.</summary>
  private static void AssertRoutedPrints(string source, string procedure, bool optimize, string expected) {
    var routed = new CodeGenerator(Bind(source)) { Optimize = optimize};
    var routedImage = routed.EmitExecutable();
    Assert.That(routed.Errors, Is.Empty, "routed: " + string.Join("; ", routed.Errors));
    Assert.That(routed.BackendRoutedNames, Does.Contain(procedure),
      $"{procedure} did not route, so the register convention under test was never selected");

    var actual = Cpu8086.Run(routedImage);
    var lines = actual.Output.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim());
    Assert.That((string.Join("|", lines), actual.ExitCode), Is.EqualTo((expected, 0)));
  }

  private static string ByValSource(string convention) => $$"""
    SUB S {{convention}} (BYVAL a%, BYVAL b%, BYVAL c%, BYVAL d%, BYVAL e%) NOINLINE
      PRINT a%; b%; c%; d%; e%
      PRINT a% - b% - c% - d% - e%
    END SUB
    S 1, 2, 3, 4, 5
    S -6, 7, -8, 9, -10
    PRINT 99
    """;

  [TestCase("FASTCALL", false)]
  [TestCase("FASTCALL", true)]
  [TestCase("WATCALL", false)]
  [TestCase("WATCALL", true)]
  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Procedure_GivenRegisterConvention_ThenEveryArgumentArrivesInItsPlace(string convention, bool optimize)
    => AssertRoutedPrints(ByValSource(convention), "S", optimize,
      "1  2  3  4  5|-13|-6  7 -8  9 -10|-4|99");

  /// <summary>
  /// A BYREF argument crosses a register convention as one near pointer, so the write-back has to
  /// reach the caller's own storage. Doing the spill wrong would leave the callee dereferencing
  /// whatever the frame happened to hold, which prints plausibly rather than crashing.
  /// </summary>
  private static string ByRefSource(string convention) => $$"""
    SUB S {{convention}} (a%, b%, BYVAL c%) NOINLINE
      a% = a% + c%
      b% = b% - c%
    END SUB
    DIM p%, q%
    p% = 100 : q% = 200
    S p%, q%, 7
    PRINT p%; q%
    S p%, q%, -3
    PRINT p%; q%
    """;

  [TestCase("FASTCALL", false)]
  [TestCase("FASTCALL", true)]
  [TestCase("WATCALL", false)]
  [TestCase("WATCALL", true)]
  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Procedure_GivenRegisterConventionByRef_ThenTheCallersStorageIsUpdated(string convention, bool optimize)
    => AssertRoutedPrints(ByRefSource(convention), "S", optimize, "107  193|104  196");

  /// <summary>
  /// The register arguments share [BP-2], [BP-4], ... with whatever frame storage the routed body
  /// needs, and the two layouts are computed by different code. A local array forces real stack
  /// slots to exist alongside the spilled parameters, so an overlap shows up as a wrong number.
  /// </summary>
  private static string FrameSharingSource(string convention) => $$"""
    FUNCTION F {{convention}} (BYVAL n%, BYVAL m%) AS INTEGER NOINLINE
      DIM t%(0 TO 7)
      FOR i% = 0 TO 7
        t%(i%) = n% * i% + m%
      NEXT i%
      DIM s%
      FOR i% = 0 TO 7
        s% = s% + t%(i%)
      NEXT i%
      F = s% + n% - m%
    END FUNCTION
    PRINT F(3, 5)
    PRINT F(-2, 11)
    """;

  [TestCase("FASTCALL", false)]
  [TestCase("FASTCALL", true)]
  [TestCase("WATCALL", false)]
  [TestCase("WATCALL", true)]
  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Procedure_GivenRegisterConventionWithFrameStorage_ThenLocalsDoNotOverlapTheSpilledArguments(
      string convention, bool optimize)
    => AssertRoutedPrints(FrameSharingSource(convention), "F", optimize, "122|19");   // 29n + 7m

  [TestCase(false)]
  [TestCase(true)]
  public void Procedure_GivenWatcallLongPair_ThenBothWordsReachTheCallee(bool optimize) {
    const string source = """
      FUNCTION F WATCALL (BYVAL a AS LONG, BYVAL b AS INTEGER) AS LONG NOINLINE
        F = a - b
      END FUNCTION
      PRINT F(65538, 7)
      PRINT F(-131073, -9)
      """;
    AssertRoutedPrints(source, "F", optimize, "65531|-131064");
  }

  /// <summary>
  /// Every value class at once - a LONG, a BYREF pointer, floats, words - so each allocator places some
  /// in registers and some on the stack, and for the vendor FASTCALLs a register argument follows a
  /// stacked one. Definition and call site are both compiled here, so this proves they agree; the
  /// placements themselves are pinned against hand-assembled objects in VendorRegisterConventionTests.
  /// </summary>
  private static string MixedSource(string convention) => $$"""
    FUNCTION F {{convention}} (BYVAL a AS LONG, b AS INTEGER, BYVAL c AS SINGLE, BYVAL d AS INTEGER, BYVAL e AS DOUBLE, BYVAL g AS LONG) AS LONG NOINLINE
      b = b + 1
      F = a - b * 1000 + c * 10 - d + e * 100 + g
    END FUNCTION
    DIM n AS INTEGER
    n = 4
    PRINT F(100000, n, 1.5, 3, 0.25, 7)
    PRINT n
    PRINT F(-70000, n, -2.5, -8, 1.5, 65536)
    PRINT n
    """;

  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  [TestCase("WATCALL", false)]
  [TestCase("WATCALL", true)]
  public void Procedure_GivenEveryValueClass_ThenDefinitionAndCallSiteAgree(string convention, bool optimize)
    => AssertRoutedPrints(MixedSource(convention), "F", optimize, "95044|5|-10331|6");
}
