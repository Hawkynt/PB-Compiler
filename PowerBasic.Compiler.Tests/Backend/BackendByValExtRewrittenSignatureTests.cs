using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A procedure whose signature an interprocedural pass rewrote takes its frame from the IR signature,
/// and that layout had no slot for a BYVAL EXT: the procedure declined in the first routing pass, and
/// when the program also had shared dynamic arrays the re-decision failed with errors naming only
/// the arrays (#952).
/// </summary>
[TestFixture]
public sealed class BackendByValExtRewrittenSignatureTests {

  // The issue's program reduced with a delta debugger, keeping "the compiler before the fix fails
  // with the shared dynamic array error, the fixed one builds". The optimizer rewrites PlyRest's
  // signature and keeps a BYVAL EXT in it; its decline stranded the module body, which split the
  // users of Shorts().
  private const string _PROGRAM = """
    DIM Shorts() AS SHARED INTEGER
    FUNCTION Scaled#(BYVAL a AS LONG)
      IF NOT PlyReady THEN
        CALL PlyInit
        choice = PlyAddD#(PlyAddD#(PlyMulD#(PlyWrap32&(a + 3), 0.5#), 1099511627776#), 0.1#)
      END IF
    END FUNCTION
    SUB PlyInit()
      REDIM One(0 TO 0)
      DO WHILE PlyIndex < 1
        PlyIndex = PlyIndex + 1
      LOOP
      DO WHILE PlyIndex < 4
        READ PlyHigh
      LOOP
      REDIM Shorts(0 TO 2)
      DO WHILE PlyIndex < 3
        READ Shorts(PlyIndex)
        PlyIndex = PlyIndex + 1
      LOOP
    END SUB
    FUNCTION PlyWrap32&(BYVAL x AS EXT)
      LOCAL d AS DWORD, r AS LONG
      d = x
      r = d
      PlyWrap32& = r
    END FUNCTION
    FUNCTION PlyIsNaN%(BYVAL d AS DOUBLE)
      LOCAL s AS STRING, h AS DWORD, r AS INTEGER
      IF h > 2146435072 THEN
      END IF
    END FUNCTION
    FUNCTION PlyIsInf%(BYVAL d AS DOUBLE)
    END FUNCTION
    FUNCTION PlyHalf%(BYVAL e AS EXT, od AS DOUBLE)
      IF PlyIsInf%(d) THEN
      END IF
      IF PlyIsNaN%(d) = 0 AND PlyIsInf%(d) = 0 THEN
        t = e - d
        IF t <> 0 THEN
          IF od = o THEN
            r = -1
            od = o * s
          END IF
        END IF
      END IF
      PlyHalf% = r
    END FUNCTION
    FUNCTION PlyRest%(BYVAL c AS EXT, BYVAL x AS EXT, BYVAL y AS EXT)
      PlyRest% = SGN(c - p)
    END FUNCTION
    FUNCTION PlySide#(BYVAL d AS DOUBLE, BYVAL od AS DOUBLE, BYVAL side AS INTEGER)
      IF side > 0 AND od > d THEN
        r = od
      END IF
      PlySide# = r
    END FUNCTION
    FUNCTION PlyAddD#(BYVAL a AS DOUBLE, BYVAL b AS DOUBLE)
      x = a
      e = x + y
      IF PlyHalf%(e, od) THEN
      END IF
    END FUNCTION
    FUNCTION PlyMulD#(BYVAL a AS DOUBLE, BYVAL b AS DOUBLE)
      LOCAL e AS EXT, d AS DOUBLE, od AS DOUBLE
      e = a * b
      IF PlyHalf%(e, od) THEN
        d = PlySide#(d, od, -PlyRest%(e, a, b))
      END IF
      PlyMulD# = d
    END FUNCTION
    SUB PlyF4()
      LOCAL r AS DOUBLE
      r = Scaled#(3)
      PRINT r
    END SUB
    CALL PlyF4
    END
    """;

  [Test]
  public void Route_GivenARewrittenSignatureWithByValExt_ThenTheProgramBuilds() {
    var unit = Parser.Parse(Lexer.Tokenize(_PROGRAM, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = true, Container = DosContainer.Exe };
    _ = generator.EmitExecutable();

    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
  }

  [Test]
  public void Report_GivenAFirstPassDeclineThatSplitTheData_ThenNamesItsProcedureAndReason() {
    (string, string)[] earlier = [
      ("PlyRest", "filter: parameter 0 has no routed x86-16 ABI slot (f80)"),
      ("Scaled", "routing: calls 'PlyRest', which is not routed"),
    ];
    (string, string)[] final = [
      ("PlyInit", "routing: the shared dynamic array behind '.dyn.g.Squares.lo0' is the direct emitter's"),
    ];

    Assert.That(CodeGenerator.EarlierRoutingDeclineMessages(earlier, final), Is.EqualTo(new[] {
      "routing is mandatory and 'PlyRest' was not taken by the x86-16 back end in an earlier routing attempt, "
      + "which split the program's shared data between the back ends: "
      + "filter: parameter 0 has no routed x86-16 ABI slot (f80)",
    }));
  }

  [Test]
  public void Report_GivenOnlyStrandedCallersExternalsAndRepeats_ThenAddsNothing() {
    (string, string)[] earlier = [
      ("main", "routing: calls 'F', which is not routed"),
      ("Ext", "filter: external declaration - there is no body here to route"),
      ("G", "selection: unknown"),
      ("G", "selection: unknown"),
    ];
    (string, string)[] final = [("G", "selection: unknown")];

    Assert.That(CodeGenerator.EarlierRoutingDeclineMessages(earlier, final), Is.Empty);
  }
}
