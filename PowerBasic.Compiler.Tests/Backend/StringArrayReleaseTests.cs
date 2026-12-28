using System.Diagnostics;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issues #974 and #975: a string array element owns its string. Replacing the element releases the old
/// string, and ERASE, REDIM, a shrinking REDIM PRESERVE and the return of the procedure that owns the
/// array release every string it still holds. Each round of these programs leaves nothing behind, so
/// 3000 rounds run in a heap with room for 511 strings. Genuine PBC 3.50 runs every case to the end.
/// </summary>
[TestFixture]
public sealed class StringArrayReleaseTests {

  private const string _FILL = """
    SUB Fill(BYVAL k AS LONG)
      DIM b$(0 TO 3)
      b$(k MOD 4) = "again" + CHR$(65 + k MOD 26)
    END SUB
    SUB FillDynamic(BYVAL k AS LONG)
      DIM DYNAMIC b$(0 TO 3)
      IF k MOD 3 = 0 THEN EXIT SUB
      b$(k MOD 4) = "again" + CHR$(65 + k MOD 26)
    END SUB
    SUB FillStatic(BYVAL k AS LONG)
      STATIC b$(0 TO 3)
      b$(k MOD 4) = "again" + CHR$(65 + k MOD 26)
    END SUB
    FUNCTION Pick$(BYVAL k AS LONG)
      DIM b$(0 TO 9)
      b$(k MOD 10) = "pick" + CHR$(65 + k MOD 26)
      Pick$ = b$(k MOD 10)
    END FUNCTION
    SUB Assign(x$(), BYVAL k AS LONG)
      x$(k MOD 4) = "sub" + CHR$(65 + k MOD 26)
    END SUB
    SUB Wipe(x$())
      x$(2) = "sub"
      ERASE x$
    END SUB
    SUB Grow(x$(), BYVAL k AS LONG)
      REDIM x$(0 TO 2 + k MOD 3)
      x$(2) = "grown" + CHR$(65 + k MOD 26)
    END SUB
    """;

  /// <summary>Declarations, the statements of one round, and what is printed after the last.</summary>
  private static readonly TestCaseData[] _ROUNDS = [
    Round("literal", "DIM a$(0 TO 99)", "a$(n MOD 100) = \"abc\"", "a$(0); a$(99)", "abcabc"),
    Round("one element", "DIM a$(0 TO 0)", "a$(0) = STRING$(20, 65 + n MOD 26)", "a$(0)", new string('K', 20)),
    Round("dynamic", "DIM DYNAMIC a$(0 TO 99)", "a$(n MOD 100) = \"abc\" + CHR$(65 + n MOD 26)", "a$(0)", "abcK"),
    Round("append to itself", "DIM DYNAMIC a$(0 TO 3)", "a$(1) = RIGHT$(a$(1) + CHR$(65 + n MOD 26), 4)", "a$(1)", "HIJK"),
    Round("copy between elements", "DIM DYNAMIC a$(0 TO 3)", "a$(1) = CHR$(65 + n MOD 26): a$(2) = a$(1): a$(2) = a$(2)", "a$(1); a$(2)", "KK"),
    Round("function result", "DIM a$(0 TO 3)", "a$(1) = Pick$(n)", "a$(1)", "pickK"),
    Round("two dimensions", "DIM a$(1 TO 3, 0 TO 4)", "a$(1 + n MOD 3, n MOD 5) = CHR$(65 + n MOD 26)", "a$(1, 0)", "K"),
    Round("swap", "DIM a$(0 TO 3)", "a$(1) = CHR$(65 + n MOD 26): SWAP a$(1), a$(2)", "a$(1); a$(2)", "JK"),
    Round("MID$", "DIM a$(0 TO 3): a$(1) = \"abcd\"", "MID$(a$(1), 2, 1) = CHR$(65 + n MOD 26)", "a$(1)", "aKcd"),
    Round("ASC", "DIM a$(0 TO 3): a$(1) = \"abcd\"", "ASC(a$(1), 2) = 65 + n MOD 26", "a$(1)", "aKcd"),
    Round("REPLACE", "DIM a$(0 TO 3): a$(1) = \"abab\"", "REPLACE \"a\" WITH \"b\" IN a$(1): REPLACE \"b\" WITH \"a\" IN a$(1)", "a$(1)", "aaaa"),
    Round("READ", "DIM a$(0 TO 3), t$: DATA one, two, three", "RESTORE: READ a$(1), t$, a$(2)", "a$(1); t$; a$(2)", "onetwothree"),
    Round("REDIM PRESERVE then assign", "REDIM a$(0 TO 3): a$(1) = \"keep\": REDIM PRESERVE a$(0 TO 9)", "a$(9) = CHR$(65 + n MOD 26)", "a$(1); a$(9)", "keepK"),
    Round("array parameter", "DIM DYNAMIC a$(0 TO 3)", "CALL Assign(a$(), n)", "a$(0)", "subK"),
    Round("static array parameter", "DIM a$(0 TO 3)", "CALL Assign(a$(), n)", "a$(0)", "subK"),
    Round("local array", "", "CALL Fill(n)", "\"end\"", "end"),
    Round("local dynamic array", "", "CALL FillDynamic(n)", "\"end\"", "end"),
    Round("STATIC array", "", "CALL FillStatic(n)", "\"end\"", "end"),
    Round("ERASE static", "DIM a$(0 TO 3)", "a$(n MOD 4) = CHR$(65 + n MOD 26): ERASE a$", "\"[\"; a$(0); \"]\"", "[]"),
    Round("ERASE static, loop", "DIM a$(0 TO 30)", "a$(n MOD 31) = CHR$(65 + n MOD 26): ERASE a$", "\"[\"; a$(24); \"]\"", "[]"),
    Round("ERASE dynamic", "", "REDIM a$(0 TO 3): a$(n MOD 4) = CHR$(65 + n MOD 26): ERASE a$: ERASE a$", "\"end\"", "end"),
    Round("ERASE in a SUB", "", "REDIM a$(0 TO 3): a$(1) = CHR$(65 + n MOD 26): CALL Wipe(a$()): ERASE a$", "\"end\"", "end"),
    Round("REDIM in a SUB", "REDIM a$(0 TO 3)", "CALL Grow(a$(), n): IF n MOD 50 = 0 THEN ERASE a$: REDIM a$(0 TO 3): a$(2) = \"new\"", "a$(2)", "new"),
    Round("shrinking REDIM PRESERVE", "REDIM a$(0 TO 3): a$(0) = \"keep\"", "REDIM PRESERVE a$(0 TO 3): a$(3) = CHR$(65 + n MOD 26): REDIM PRESERVE a$(0 TO 1): t$ = a$(0): ERASE a$: REDIM a$(0 TO 1): a$(0) = t$", "a$(0)", "keep"),
  ];

  private static TestCaseData Round(string name, string declare, string round, string print, string expected)
    => new TestCaseData(declare, round, print, expected).SetArgDisplayNames(name);

  private static string Program(string declare, string round, string print) => $"""
    DECLARE SUB Fill(BYVAL k AS LONG)
    DECLARE SUB FillDynamic(BYVAL k AS LONG)
    DECLARE SUB FillStatic(BYVAL k AS LONG)
    DECLARE FUNCTION Pick$(BYVAL k AS LONG)
    DECLARE SUB Assign(x$(), BYVAL k AS LONG)
    DECLARE SUB Wipe(x$())
    DECLARE SUB Grow(x$(), BYVAL k AS LONG)
    DIM n AS LONG
    {declare}
    FOR n = 1 TO 3000
      {round}
    NEXT n
    PRINT {print}
    END
    {_FILL}
    """;

  [TestCaseSource(nameof(_ROUNDS))]
  public void Rounds_GivenAStringArray_ThenNoStringIsLeftBehind(string declare, string round, string print, string expected) {
    Assert.Multiple(() => {
      foreach (var dialect in new[] { Dialect.Pb35, Dialect.Pb36 })
        foreach (var optimize in new[] { false, true })
          Assert.That(Run(Program(declare, round, print), dialect, optimize), Is.EqualTo(expected + "\n"),
            $"{dialect}, optimize {optimize}");
    });
  }

  /// <summary>After ERASE there is nothing to preserve, and the erased array leaves its neighbours alone.</summary>
  [Test]
  public void Erase_GivenTheFirstBlockOfTheHeap_ThenALaterArrayKeepsItsStrings() {
    const string SOURCE = """
      REDIM a$(0 TO 3)
      a$(0) = "gone"
      ERASE a$
      REDIM b$(0 TO 3)
      b$(0) = "stays"
      ERASE a$
      REDIM PRESERVE a$(0 TO 3)
      PRINT "["; a$(0); "]"; b$(0)
      a$(0) = "new"
      PRINT a$(0); b$(0)
      """;
    Assert.Multiple(() => {
      foreach (var dialect in new[] { Dialect.Pb35, Dialect.Pb36 })
        foreach (var optimize in new[] { false, true })
          Assert.That(Run(SOURCE, dialect, optimize), Is.EqualTo("[]stays\nnewstays\n"), $"{dialect}, optimize {optimize}");
    });
  }

  [TestCaseSource(nameof(_ROUNDS))]
  public void Rounds_GivenAFlatTarget_ThenTheStringsAreTheSame(string declare, string round, string print, string expected) {
    Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
    Assert.Multiple(() => {
      foreach (var platform in new[] { "x86-32", "x64" })
        foreach (var optimize in new[] { false, true })
          Assert.That(RunNative(Program(declare, round, print), platform, optimize), Is.EqualTo(expected + "\n"),
            $"{platform}, optimize {optimize}");
    });
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var image = IssueProgram.Build(source, dialect, optimize);
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000);
    return fault is null ? cpu.Output.Replace("\r", "") : fault.Message;
  }

  private static string RunNative(string source, string platform, bool optimize) {
    var work = Directory.CreateTempSubdirectory("pbc-strarr-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      var code = Driver.Run(["--dialect", "pb35", optimize ? "--optimize" : "--no-optimize", "--platform", platform, path],
        TextWriter.Null, stderr);
      if (code != 0)
        return stderr.ToString();
      using var process = Process.Start(new ProcessStartInfo(Path.ChangeExtension(path, null)) {
        RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
      })!;
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      return output.Replace("\r", "");
    } finally {
      work.Delete(true);
    }
  }
}
