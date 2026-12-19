using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Cli;

/// <summary>
/// The PBC.EXE runtime-check switches <c>-EB</c>, <c>-EN</c>, <c>-EO</c> and <c>-ES</c>: each one
/// arms the trap its <c>$ERROR BOUNDS|NUMERIC|OVERFLOW|STACK</c> metastatement arms, for a source
/// that says nothing about it. The switch only presets the state - a metastatement in the source
/// still decides, in either direction (docs/DIALECTS.md, "Notable runtime architecture facts").
/// </summary>
[TestFixture]
public sealed class RuntimeCheckSwitchTests {

  /// <summary>INTEGER 32767 + 1: wraps to -32768 unchecked, Error 6 with OVERFLOW armed.</summary>
  private const string _OVERFLOW = """
    DIM a AS INTEGER
    ON ERROR GOTO Trapped
    a = 32767
    a = a + 1
    PRINT "wrapped"; a
    END
    Trapped:
      PRINT "caught"; ERR
      END
    """;

  /// <summary>Subscript 9 of a 0..5 array: Error 9 with BOUNDS armed, a stray store without.</summary>
  private const string _BOUNDS = """
    DIM x(5) AS INTEGER
    DIM i AS INTEGER
    ON ERROR GOTO Trapped
    i = 9
    x(i) = 1
    PRINT "stored"
    END
    Trapped:
      PRINT "caught"; ERR
      END
    """;

  /// <summary>
  /// A FOR counter stepping past 32767: with NUMERIC armed the increment raises Error 6; without it
  /// the counter wraps to -32768 and the loop goes on, which the iteration cap turns into output.
  /// </summary>
  private const string _NUMERIC = """
    DIM i AS INTEGER
    DIM n AS INTEGER
    ON ERROR GOTO Trapped
    FOR i = 32765 TO 32767
      n = n + 1
      IF n > 10 THEN PRINT "wrapped": END
    NEXT
    PRINT "ended"
    END
    Trapped:
      PRINT "caught"; ERR
      END
    """;

  /// <summary>Runaway (non-tail) recursion: Error 201 from the entry probe with STACK armed.</summary>
  private const string _STACK = """
    DECLARE SUB Deep(BYVAL n AS INTEGER)
    ON ERROR GOTO Trapped
    CALL Deep(1)
    PRINT "returned"
    END
    Trapped:
      PRINT "caught"; ERR
      END
    SUB Deep(BYVAL n AS INTEGER)
      CALL Deep(n + 1)
      PRINT n;
    END SUB
    """;

  private static string Run(string program, params string[] switches) {
    var dir = Path.Combine(Path.GetTempPath(), "pbc-echeck-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try {
      var source = Path.Combine(dir, "PROG.BAS");
      var output = Path.Combine(dir, "PROG.EXE");
      File.WriteAllText(source, program);
      var stderr = new StringWriter();
      var code = Driver.Run([.. switches, "-o", output, source], new StringWriter(), stderr);
      Assert.That(code, Is.EqualTo(0), stderr.ToString());
      return Cpu8086.Run(File.ReadAllBytes(output), maxSteps: 8_000_000).Output.Trim();
    } finally {
      try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }
  }

  [Test]
  public void Overflow_WithoutSwitch_ThenIntegerWraps()
    => Assert.That(Run(_OVERFLOW), Is.EqualTo("wrapped-32768"));

  [Test]
  public void Overflow_GivenEO_ThenErrorSixIsRaised()
    => Assert.That(Run(_OVERFLOW, "-EO"), Is.EqualTo("caught 6"));

  [Test]
  public void Overflow_GivenEOAndMetastatementOff_ThenSourceWins()
    => Assert.That(Run("$ERROR OVERFLOW OFF\n" + _OVERFLOW, "-EO"), Is.EqualTo("wrapped-32768"));

  [Test]
  public void Overflow_GivenMetastatementOnWithoutSwitch_ThenErrorSixIsRaised()
    => Assert.That(Run("$ERROR OVERFLOW ON\n" + _OVERFLOW), Is.EqualTo("caught 6"));

  [Test]
  public void Bounds_WithoutSwitch_ThenStoreIsUnchecked()
    => Assert.That(Run(_BOUNDS), Is.EqualTo("stored"));

  [Test]
  public void Bounds_GivenEB_ThenErrorNineIsRaised()
    => Assert.That(Run(_BOUNDS, "-EB"), Is.EqualTo("caught 9"));

  [Test]
  public void Bounds_GivenEBAndMetastatementOff_ThenSourceWins()
    => Assert.That(Run("$ERROR BOUNDS OFF\n" + _BOUNDS, "-EB"), Is.EqualTo("stored"));

  [Test]
  public void Bounds_GivenMetastatementOnWithoutSwitch_ThenErrorNineIsRaised()
    => Assert.That(Run("$ERROR BOUNDS ON\n" + _BOUNDS), Is.EqualTo("caught 9"));

  [Test]
  public void Numeric_WithoutSwitch_ThenCounterWraps()
    => Assert.That(Run(_NUMERIC), Is.EqualTo("wrapped"));

  [Test]
  public void Numeric_GivenEN_ThenErrorSixIsRaised()
    => Assert.That(Run(_NUMERIC, "-EN"), Is.EqualTo("caught 6"));

  [Test]
  public void Numeric_GivenENAndMetastatementOff_ThenSourceWins()
    => Assert.That(Run("$ERROR NUMERIC OFF\n" + _NUMERIC, "-EN"), Is.EqualTo("wrapped"));

  [Test]
  public void Stack_GivenES_ThenErrorTwoHundredAndOneIsRaised()
    => Assert.That(Run(_STACK, "-ES"), Is.EqualTo("caught 201"));

  /// <summary>No probe means the recursion runs the stack off the bottom and the emulator faults.</summary>
  [Test]
  public void Stack_GivenESAndMetastatementOff_ThenNoProbeCatchesIt()
    => Assert.That(() => Run("$ERROR STACK OFF\n" + _STACK, "-ES"), Throws.TypeOf<Cpu8086Exception>());

  [Test]
  public void Stack_GivenMetastatementOnWithoutSwitch_ThenErrorTwoHundredAndOneIsRaised()
    => Assert.That(Run("$ERROR STACK ON\n" + _STACK), Is.EqualTo("caught 201"));

  /// <summary>The switches reach procedures too: each procedure is lowered on its own.</summary>
  [Test]
  public void Overflow_GivenEO_ThenProcedureBodiesAreCheckedToo() {
    const string program = """
      DECLARE SUB Bump(a AS INTEGER)
      DIM v AS INTEGER
      ON ERROR GOTO Trapped
      v = 32767
      CALL Bump(v)
      PRINT "wrapped"; v
      END
      Trapped:
        PRINT "caught"; ERR
        END
      SUB Bump(a AS INTEGER)
        a = a + 1
      END SUB
      """;
    Assert.Multiple(() => {
      Assert.That(Run(program), Is.EqualTo("wrapped-32768"));
      Assert.That(Run(program, "-EO"), Is.EqualTo("caught 6"));
    });
  }
}
