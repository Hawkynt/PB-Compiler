using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A jump out of a <c>TRY</c> or a <c>CATCH</c> gives the error trap back and runs the
/// cleanup first (#1024), an initializer inside one is carried out (#1025), and a <c>STRING?</c> holds,
/// copies and drops its string (#1028): on DOS with and without the optimizer, in the pb35 lift, and on
/// the flat targets. The lifts of these programs print the same on genuine PBC 3.50.
/// </summary>
[TestFixture]
public sealed class EarlyExitCleanupTests {

  private static readonly (string Name, string Source, string Expected)[] _programs = [
    ("every-jump-out", """
      SUB A()
        TRY
          PRINT "body"
          EXIT SUB
        FINALLY
          PRINT "fin"
        END TRY
      END SUB
      SUB B()
        DIM i%
        FOR i% = 1 TO 3
          TRY
            IF i% = 1 THEN ITERATE FOR
            IF i% = 2 THEN EXIT FOR
            PRINT "never"
          FINALLY
            PRINT "fin"; i%
          END TRY
        NEXT
        PRINT "after"
      END SUB
      SUB C()
        TRY
          GOTO done
        FINALLY
          PRINT "fin c"
        END TRY
      done:
        PRINT "done"
      END SUB
      FUNCTION D%()
        DEFER PRINT "d1"
        DEFER PRINT "d2"
        D% = 5
        EXIT FUNCTION
      END FUNCTION
      A
      B
      C
      PRINT D%()
      TRY
        A
        ERROR 7
      CATCH
        PRINT "caught"; ERR
      END TRY
      PRINT "main"
      """, """
      body
      fin
      fin 1
      fin 2
      after
      fin c
      done
      d2
      d1
      5
      body
      fin
      caught 7
      main
      """),
    ("nested-and-on-goto", """
      SUB G(BYVAL n%)
        DIM i%
        TRY
          FOR i% = 1 TO 3
            TRY
              ON n% GOTO inside, outside
              IF n% = 3 THEN EXIT SUB
              PRINT "fall"
              ITERATE FOR
      inside:
              PRINT "inside"; i%
            CATCH
              PRINT "never"
            FINALLY
              PRINT "f1"; i%
              IF n% = 4 THEN ERROR 9
            END TRY
          NEXT
        CATCH
          PRINT "c"; ERR
          EXIT SUB
        FINALLY
          PRINT "f2"
        END TRY
      outside:
        PRINT "out"
      END SUB
      SUB H()
        DIM i%
        FOR i% = 1 TO 2
          TRY
            TRY
              IF i% = 1 THEN EXIT FOR
              PRINT "plain"; i%
            FINALLY
              PRINT "inner"
              IF i% = 1 THEN ERROR 5
            END TRY
          CATCH
            PRINT "outer"; ERR
          END TRY
        NEXT
        PRINT "end"; i%
      END SUB
      SUB R()
        GOSUB work
        PRINT "back"
        EXIT SUB
      work:
        TRY
          RETURN
        FINALLY
          PRINT "ret"
        END TRY
      END SUB
      DIM k%
      FOR k% = 1 TO 5
        PRINT "G"; k%
        G k%
      NEXT
      H
      R
      """, """
      G 1
      inside 1
      f1 1
      inside 2
      f1 2
      inside 3
      f1 3
      f2
      out
      G 2
      f1 1
      f2
      out
      G 3
      f1 1
      f2
      G 4
      fall
      f1 1
      c 9
      f2
      G 5
      fall
      f1 1
      fall
      f1 2
      fall
      f1 3
      f2
      out
      inner
      outer 5
      plain 2
      inner
      end 3
      ret
      back
      """),
    ("using-twice", """
      TYPE Res
        Handle AS LONG
        SUB Res(BYVAL h AS LONG)
          THIS.Handle = h
        END SUB
        SUB Dispose()
          PRINT "disposed"; THIS.Handle
        END SUB
      END TYPE
      SUB Work()
        USING r = Res(42)
        USING s = Res(43)
        PRINT "using"; r.Handle; s.Handle
      END SUB
      SUB W2()
        TRY
          DIM q = Res(7)
          DIM k% = 9
          PRINT q.Handle; k%
        FINALLY
          PRINT "f"
        END TRY
      END SUB
      Work
      W2
      """, """
      using 42  43
      disposed 43
      disposed 42
      7  9
      f
      """),
    ("outcome", """
      FUNCTION Fetch() AS Outcome OF LONG
        Fetch.ErrorCode = 9
      END FUNCTION
      FUNCTION Wrap() AS Outcome OF LONG
        DEFER PRINT "one"
        TRY
          Wrap.Value = PROPAGATE(Fetch())
          PRINT "never"
        FINALLY
          PRINT "two"
        END TRY
      END FUNCTION
      DIM r AS Outcome OF LONG
      r = Wrap()
      PRINT r.ErrorCode
      """, """
      two
      one
      9
      """),
    ("error-in-the-cleanup-of-a-jump", """
      SUB P()
        DIM i%
        FOR i% = 1 TO 3
          TRY
            TRY
              IF i% = 1 THEN EXIT FOR
              PRINT "body"; i%
            FINALLY
              IF i% = 1 THEN ERROR 5
            END TRY
          CATCH
            PRINT "caught"; ERR
          END TRY
        NEXT
        PRINT "end"; i%
      END SUB
      P
      """, """
      caught 5
      body 2
      body 3
      end 4
      """),
    ("initializers-in-try", """
      SUB P()
        TRY
          DIM k% = 9
          PRINT k%
          ERROR 5
        CATCH
          DIM c% = 8
          PRINT c%
        FINALLY
          DIM f% = 7
          PRINT f%
        END TRY
      END SUB
      P
      """, """
      9
      8
      7
      """),
    ("gosub-inside", """
      SUB P()
        TRY
          GOSUB inner
          PRINT "after inner"
          GOTO done
      inner:
          PRINT "inner"
          RETURN
        FINALLY
          PRINT "fin"
        END TRY
      done:
        PRINT "done"
      END SUB
      P
      """, """
      inner
      after inner
      fin
      done
      """),
    ("string-nullable", """
      DIM a AS STRING?
      DIM b AS STRING? = "four"
      SUB P(BYVAL n%)
        SHARED a
        STATIC d AS STRING?
        LOCAL e AS STRING?
        PRINT "["; e ?? "empty"; "]["; d ?? "first"; "]"
        a = "from P" + STR$(n%)
        e = "local"
        e = e + "!"
        PRINT a ?? "x"; "|"; d ?? "none"; "|"; e ?? "y"
        d = UCASE$(e) + a
        e = NOTHING
        PRINT "e "; e ?? "gone"
      END SUB
      PRINT a ?? "unset"; " "; b ?? "z"
      P 1
      P 2
      PRINT a ?? "unset"; a.HasValue; LEN(a); a.Value
      b = a
      a = "changed"
      PRINT b ?? "z"; " "; a ?? "z"
      b.Value = "direct"
      PRINT b.Value; b.HasValue
      IF a = "changed" THEN PRINT "equal"
      a = NOTHING
      DIM s$
      TRY
        s$ = a
      CATCH
        PRINT "error"; ERR
      END TRY
      TRY
        PRINT LEN(a)
      CATCH
        PRINT "error"; ERR
      END TRY
      """, """
      unset four
      [empty][first]
      from P 1|none|local!
      e gone
      [empty][LOCAL!from P 1]
      from P 2|LOCAL!from P 1|local!
      e gone
      from P 2-1  8 from P 2
      from P 2 changed
      direct-1
      equal
      error 5
      error 5
      """),
    ("string-nullable-copy", """
      DIM s AS STRING?
      PRINT s ?? "none"
      s = "hi"
      PRINT s ?? "none"
      PRINT LEN(s)
      DIM t AS STRING?
      t = s
      PRINT t.HasValue; t.Value
      """, """
      none
      hi
      2
      -1 hi
      """),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from platform in new[] { "dos-emulated", "dos-unoptimized", "lift", "x86-32", "x64", "6502" }
       from program in _programs
       select new TestCaseData(platform, program.Name).SetName($"Run_GivenAProtectedBlock_ThenItsCleanupRunsOnEveryWayOut({platform}, {program.Name})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenAProtectedBlock_ThenItsCleanupRunsOnEveryWayOut(string platform, string name) {
    var (_, source, expected) = _programs.Single(program => program.Name == name);

    var output = platform switch {
      "dos-emulated" => RunDos(source, Dialect.Pb36, optimize: true),
      "dos-unoptimized" => RunDos(source, Dialect.Pb36, optimize: false),
      "lift" => RunDos(Lift(source), Dialect.Pb35, optimize: false),
      _ => FlatTargets.Run(platform, source),
    };

    Assert.That(Lines(output), Is.EqualTo(Lines(expected)));
  }

  [Test]
  public void Bind_GivenAStringNullableParameter_WhenItsPartsAreRead_ThenAnErrorSaysWhatToPass() {
    const string source = "SUB P(s AS STRING?)\nPRINT s.Value\nEND SUB\n";

    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);

    Assert.That(model.Errors.Select(e => e.Message), Has.Some.Contains("pass its .Value and .HasValue"));
  }

  private static string Lift(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    return PowerBasic35Emitter.Render(Binder.Bind(unit, Dialect.Pb36), unit);
  }

  private static string RunDos(string source, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 20_000_000);
    Assert.That(fault, Is.Null, "the program faulted");
    return cpu.Output;
  }

  private static string[] Lines(string text)
    => [.. text.Replace("\r", "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];
}
