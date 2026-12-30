using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #965: <c>RESUME</c>, <c>RESUME NEXT</c> and <c>ON ERROR RESUME NEXT</c> go back to the statement
/// that failed also when it is in a procedure the handler's body called. The frames between the handler and
/// that statement stay until the handler gives them up with <c>RESUME label</c> or returns.
/// The first program and its output are PBC 3.50's, from the issue; the others follow from that rule.
/// </summary>
[TestFixture]
public sealed class ResumeInProcedureTests {

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("resume-next-in-sub", """
      ON ERROR GOTO Trap
      Show 0
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Show(BYVAL x%)
        IF x% = 0 THEN ERROR 5
        PRINT "show"; x%
      END SUB
      """, "trap 5\nshow 0\nend"),
    ("resume-retries-in-sub", """
      DIM ready AS SHARED INTEGER
      ON ERROR GOTO Trap
      Work 7
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      ready = 1
      RESUME
      SUB Work(BYVAL x%)
        LOCAL quotient AS INTEGER
        quotient = 10 \ ready
        PRINT "work"; x%; quotient
      END SUB
      """, "trap 11\nwork 7  10\nend"),
    ("inline-mode-in-sub", """
      ON ERROR RESUME NEXT
      Show 3
      PRINT "end"; ERR
      END
      SUB Show(BYVAL x%)
        ERROR 5
        PRINT "show"; x%
      END SUB
      """, "show 3\nend 5"),
    ("nested-procedures-keep-their-locals", """
      ON ERROR GOTO Trap
      total% = 100 + Outer%(5)
      PRINT "sum"; total%
      END
      Trap:
      PRINT "trap"; Twice%(ERR)
      RESUME NEXT
      FUNCTION Twice%(BYVAL n%)
        LOCAL a AS INTEGER, b AS INTEGER, c AS INTEGER
        a = n%: b = n%: c = a + b
        Twice% = c
      END FUNCTION
      FUNCTION Outer%(BYVAL n%)
        LOCAL kept AS INTEGER
        kept = n% * 10
        Outer% = kept + Inner%(n%) + kept
      END FUNCTION
      FUNCTION Inner%(BYVAL n%)
        LOCAL kept AS INTEGER, s AS STRING
        kept = n% + 1
        s = "in" + STR$(kept)
        ERROR 5
        PRINT s
        Inner% = kept
      END FUNCTION
      """, "trap 10\nin 6\nsum 206"),
    ("recursion", """
      ON ERROR GOTO Trap
      Down 3
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Down(BYVAL n%)
        IF n% > 0 THEN Down n% - 1
        ERROR 10 + n%
        PRINT "up"; n%
      END SUB
      """, "trap 10\nup 0\ntrap 11\nup 1\ntrap 12\nup 2\ntrap 13\nup 3\nend"),
    ("fault-after-a-call-in-the-same-statement", """
      DIM zero AS INTEGER, r AS INTEGER
      ON ERROR GOTO Trap
      r = 1
      r = One%(zero) \ zero
      PRINT "next"; r
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      FUNCTION One%(BYVAL n%)
        One% = n% + 1
      END FUNCTION
      """, "trap 11\nnext 1"),
    ("handler-of-the-procedure-in-between", """
      ON ERROR GOTO Outer
      Middle
      ERROR 6
      PRINT "end"
      END
      Outer:
      PRINT "outer"; ERR
      RESUME NEXT
      SUB Middle()
        ON ERROR GOTO Inner
        Leaf 1
        PRINT "middle"
        EXIT SUB
      Inner:
        PRINT "inner"; ERR
        RESUME NEXT
      END SUB
      SUB Leaf(BYVAL n%)
        ERROR 5
        PRINT "leaf"; n%
      END SUB
      """, "inner 5\nleaf 1\nmiddle\nouter 6\nend"),
    ("resume-label-gives-the-frames-up", """
      DIM rounds AS LONG, hits AS LONG
      ON ERROR GOTO Trap
      FOR rounds = 1 TO 3000
        Fail rounds
      Again:
      NEXT rounds
      PRINT "end"; hits
      END
      Trap:
      hits = hits + 1
      IF ERR = 6 THEN RESUME NEXT
      RESUME Again
      SUB Fail(BYVAL n AS LONG)
        LOCAL a AS LONG, b AS LONG, c AS LONG, d AS LONG
        a = n: b = a: c = b: d = c
        ERROR 5
        PRINT "never"; d
      END SUB
      """, "end 3000"),
    ("procedure-returns-out-of-its-handler", """
      DIM i AS INTEGER, total AS INTEGER
      FOR i = 1 TO 500
        total = total + Guarded%(1)
      NEXT i
      PRINT "end"; total
      END
      FUNCTION Guarded%(BYVAL n%)
        LOCAL kept AS INTEGER
        kept = n%
        ON ERROR GOTO Trap
        Fail 5
        Guarded% = 9
        EXIT FUNCTION
      Trap:
        Guarded% = kept + ERR - 5
        IF ERR = 5 THEN EXIT FUNCTION
        RESUME NEXT
      END FUNCTION
      SUB Fail(BYVAL n%)
        ERROR n%
      END SUB
      """, "end 500"),
    ("try-in-a-program-that-resumes", """
      ON ERROR GOTO Trap
      TRY
        Fail 5
        PRINT "not reached"
      CATCH
        PRINT "catch"; ERR
      END TRY
      TRY
        Fail 6
        PRINT "not reached"
      FINALLY
        PRINT "finally"
      END TRY
      PRINT "after"
      Fail 7
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Fail(BYVAL n%)
        ERROR n%
        PRINT "failed"; n%
      END SUB
      """, "catch 5\nfinally\ntrap 6\nafter\ntrap 7\nfailed 7\nend"),
    ("exit-far-then-resume", """
      ON ERROR GOTO Trap
      EXIT FAR AT Landed
      Leave 1
      PRINT "not reached"
      Landed:
      ERROR 5
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Leave(BYVAL n%)
        IF n% = 0 THEN EXIT FAR
        Leave n% - 1
      END SUB
      """, "trap 5\nend"),
    ("file-number-in-a-long", """
      ON ERROR GOTO Trap
      Work 9
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Work(BYVAL n AS LONG)
        LOCAL f AS LONG, s AS STRING
        f = FREEFILE
        OPEN "T.TXT" FOR OUTPUT AS #f
        PRINT #f, "text"
        PRINT #n, "nowhere"
        CLOSE #f
        OPEN "T.TXT" FOR INPUT AS #f
        LINE INPUT #f, s
        CLOSE #f
        KILL "T.TXT"
        PRINT s
      END SUB
      """, "trap 52\ntext\nend"),
    // the optimizer proves that these LONGs fit a word, and it leaves a procedure that publishes its statements alone
    ("long-counters-where-a-word-is-wanted", """
      ON ERROR GOTO Trap
      Work "abc"
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Work(BYVAL s AS STRING)
        LOCAL n AS LONG
        FOR n = 1 TO 3
          MID$(s, n, 1) = CHR$(ASC(s, n) + 1)
          PRINT REPEAT$(n, s)
          ERROR 10 + n
        NEXT n
      END SUB
      """, "bbc\ntrap 11\nbccbcc\ntrap 12\nbcdbcdbcd\ntrap 13\nend"),
    ("handler-armed-again-in-the-handler", """
      ON ERROR GOTO First
      Fail 5
      Fail 6
      PRINT "end"
      END
      First:
      PRINT "first"; ERR
      ON ERROR GOTO Second
      RESUME NEXT
      Second:
      PRINT "second"; ERR
      RESUME NEXT
      SUB Fail(BYVAL n%)
        ERROR n%
        PRINT "failed"; n%
      END SUB
      """, "first 5\nfailed 5\nsecond 6\nfailed 6\nend"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in FlatTargets.Platforms
       from program in _programs
       select new TestCaseData(platform, program.Name)
         .SetName($"Run_GivenAnErrorInAProcedure_ThenResumeGoesBackIntoIt({platform}, {program.Name})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenAnErrorInAProcedure_ThenResumeGoesBackIntoIt(string platform, string name) {
    var (_, source, expected) = _programs.Single(program => program.Name == name);

    var output = FlatTargets.Run(platform, source);

    Assert.That(Vice.Normalize(output), Is.EqualTo(expected));
  }

  private static IEnumerable<TestCaseData> DosBuilds()
    => from program in _programs
       from dialect in new[] { Dialect.Pb35, Dialect.Pb36 }
       from optimize in new[] { false, true }
       where dialect == Dialect.Pb36 || program.Name != "try-in-a-program-that-resumes"
       select new TestCaseData(program.Name, dialect, optimize);

  [TestCaseSource(nameof(DosBuilds))]
  public void Run_GivenEitherDialectWithAndWithoutTheOptimizer_ThenDosResumesInTheProcedure(string name, Dialect dialect, bool optimize) {
    var (_, source, expected) = _programs.Single(program => program.Name == name);

    Assert.That(RunDos(IssueProgram.Build(source, dialect, optimize)), Is.EqualTo(expected));
  }

  [Test]
  public void Print_GivenAFileNumberNoWordHolds_ThenItIsNotTheFileItsLowWordNames() {
    const string SOURCE = """
      ON ERROR GOTO Trap
      OPEN "T.TXT" FOR OUTPUT AS #1
      Work 65537
      CLOSE #1
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Work(BYVAL n AS LONG)
        PRINT #n, "nowhere"
      END SUB
      """;

    Assert.That(RunDos(IssueProgram.Build(SOURCE, Dialect.Pb36, true)), Is.EqualTo("trap 52\nend"));
  }

  /// <summary>The resume cells hold near addresses, so a procedure in a segment of its own is left as one statement of its caller.</summary>
  [Test]
  public void Run_GivenAnErrorInAFarSegment_ThenResumeNextGoesOnAfterTheCall() {
    const string SOURCE = """
      ON ERROR GOTO Trap
      Near 1
      PRINT "end"
      END
      Trap:
      PRINT "trap"; ERR
      RESUME NEXT
      SUB Near(BYVAL n%)
        Far n%
        PRINT "near"; n%
      END SUB
      $SEGMENT
      SUB Far(BYVAL n%)
        LOCAL s AS STRING
        s = "far" + STR$(n%)
        ERROR 5
        PRINT s
      END SUB
      """;

    Assert.That(RunDos(IssueProgram.Build(SOURCE, Dialect.Pb35, true)), Is.EqualTo("trap 5\nnear 1\nend"));
  }

  private const string _DECLARATIONS = "DECLARE SUB Own(BYVAL n%)\nDECLARE SUB Plain(BYVAL n%)\n";
  private const string _OWN = """
    SUB Own(BYVAL n%)
      ON ERROR GOTO Inner
      ERROR 5
      PRINT "own"; n%
      EXIT SUB
    Inner:
      PRINT "inner"; ERR
      RESUME NEXT
    END SUB
    """;
  private const string _PLAIN = """
    SUB Plain(BYVAL n%)
      ERROR 6
      PRINT "plain"; n%
    END SUB
    """;

  /// <summary>
  /// A unit is compiled before its program is known. One that resumes itself publishes its frames, and the
  /// program that links it brings the runtime for them; one that does not is one statement of its caller.
  /// </summary>
  [TestCase(_OWN, "Own 1", "PRINT \"trap\"; ERR: RESUME NEXT", "inner 5\nown 1\ntrap 7\nend")]
  [TestCase(_OWN, "Own 1", "PRINT \"trap\"; ERR: RESUME Done", "inner 5\nown 1\ntrap 7\nend")]
  [TestCase(_PLAIN, "Plain 1", "PRINT \"trap\"; ERR: RESUME NEXT", "trap 6\ntrap 7\nend")]
  [TestCase(_OWN + "\n" + _PLAIN, "Own 1: Plain 2", "PRINT \"trap\"; ERR: RESUME NEXT", "inner 5\nown 1\ntrap 6\nplain 2\ntrap 7\nend")]
  public void Link_GivenAUnitThatRaises_ThenItsHandlersAndTheProgramsBothResume(string unitSource, string calls, string trap, string expected) {
    foreach (var optimize in new[] { false, true }) {
      var generator = new CodeGenerator(Bind("$COMPILE UNIT\n" + unitSource)) { Optimize = optimize };
      var unit = generator.EmitUnit("RAISES");
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

      var program = new CodeGenerator(Bind($"{_DECLARATIONS}ON ERROR GOTO Trap\n{calls}\nERROR 7\nDone:\nPRINT \"end\"\nEND\nTrap:\n{trap}\n")) { Optimize = optimize };
      var image = program.EmitExecutable([unit], (IReadOnlyList<PblFile>)[]);
      Assert.That(program.Errors, Is.Empty, string.Join("; ", program.Errors));

      Assert.That(RunDos(image), Is.EqualTo(expected), $"optimize={optimize}");
    }
  }

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static string RunDos(byte[] image) {
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 50_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    return Vice.Normalize(cpu.Output);
  }
}
