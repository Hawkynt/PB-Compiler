using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class MzSegmentLimitTests {

  private static CodeGenerator CreateGenerator(string source, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return new CodeGenerator(model) { Optimize = optimize, Container = DosContainer.Exe };
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenAnOversizedPhysicalImage_ThenReportsTheSegmentLimit(bool optimize) {
    var source = $"PRINT \"{new string('A', 32700)}\"\nPRINT \"{new string('B', 32700)}\"\nEND";
    var generator = CreateGenerator(source, optimize);
    var image = generator.EmitExecutable();
    Assert.That(image.Length, Is.Zero, "a single-segment EXE must not contain wrapped data offsets");
    Assert.That(generator.Errors.Any(error => error.Message.Contains("65536", StringComparison.Ordinal)
      && error.Message.Contains("EXE", StringComparison.Ordinal)), Is.True, string.Join("; ", generator.Errors));
  }

  [Test]
  public void Emit_GivenAnOversizedVirtualBss_ThenReportsTheResidentSegmentLimit() {
    // The physical literals fit, but the live runtime string descriptor table also needs near BSS.
    // Baseline b67a4b76 emitted a 64607-byte MZ with rt_bss_end=67335, beyond the near segment.
    var source = $"PRINT \"{new string('A', 29000)}\"\nPRINT \"{new string('B', 29000)}\"\n"
      + "INPUT text$\nPRINT text$\nEND";
    var generator = CreateGenerator(source, true);
    var image = generator.EmitExecutable();
    Assert.That(image.Length, Is.Zero, "virtual BSS still occupies the program's near segment");
    Assert.That(generator.Errors.Any(error => error.Message.Contains("65536", StringComparison.Ordinal)
      && error.Message.Contains("EXE", StringComparison.Ordinal)), Is.True, string.Join("; ", generator.Errors));
  }

  private static string ZeroedArray(int upper, string declaration = "DIM")
    => $"{declaration} a%(0 TO {upper}), i%\na%(0) = 7\na%({upper}) = 9\nFOR i% = 0 TO {upper}\n  a%(i%) = 0\nNEXT i%\n"
      + $"PRINT a%(0); a%({upper})\nEND";

  // #946: the module body's static arrays are slots of its frame, and the stack starts at FFFE. The
  // untrimmed image of an unoptimized build is about 36 KB, which leaves about 29 KB of stack: a
  // frame of 34,402 bytes went over the program's own code and the program printed nothing or hung.
  [TestCase(17200)]
  [TestCase(15000)]
  public void Emit_GivenAModuleBodyFrameBeyondTheStack_ThenReportsIt(int upper) {
    var generator = CreateGenerator(ZeroedArray(upper), optimize: false);
    var image = generator.EmitExecutable();
    Assert.That(image.Length, Is.Zero, "a frame that reaches into the image must not be emitted");
    Assert.That(generator.Errors.Any(error => error.Message.Contains("the module body needs a stack frame of", StringComparison.Ordinal)
      && error.Message.Contains("DIM DYNAMIC", StringComparison.Ordinal)), Is.True, string.Join("; ", generator.Errors));
  }

  [Test]
  public void Emit_GivenAProcedureFrameBeyondTheStack_ThenNamesTheProcedure() {
    var source = "DECLARE SUB Fill()\nCALL Fill\nEND\nSUB Fill()\n  DIM a%(0 TO 17200)\n  a%(17200) = 9\n  PRINT a%(17200)\nEND SUB";
    var generator = CreateGenerator(source, optimize: false);
    Assert.That(generator.EmitExecutable().Length, Is.Zero);
    Assert.That(generator.Errors.Any(error => error.Message.Contains("'Fill' needs a stack frame of", StringComparison.Ordinal)), Is.True,
      string.Join("; ", generator.Errors));
  }

  // The same program fits where the frame does: a smaller array unoptimized, the large one optimized
  // (a trimmed image of under 2 KB), and the large one on the array heap.
  [TestCase(10000, false, "DIM")]
  [TestCase(17200, true, "DIM")]
  [TestCase(17200, false, "DIM DYNAMIC")]
  public void Emit_GivenAFrameThatFitsTheStack_ThenTheProgramRuns(int upper, bool optimize, string declaration) {
    var generator = CreateGenerator(ZeroedArray(upper, declaration), optimize);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output, Is.EqualTo(" 0  0 \r\n"));
  }

  // #913: the size error stands at the largest part of the source and says what the segment holds
  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenLiteralsBeyondTheSegment_ThenTheErrorStandsAtTheLongestOne(bool optimize) {
    var source = $"PRINT \"small\"\nPRINT \"{new string('A', 31000)}\"\nPRINT \"{new string('B', 32700)}\"\nEND";
    var generator = CreateGenerator(source, optimize);
    Assert.That(generator.EmitExecutable(), Is.Empty);
    var error = generator.Errors.Single();
    Assert.That((error.Position.File, error.Position.Line), Is.EqualTo(("T.BAS", 3)), error.ToString());
    Assert.That(error.Message, Does.Contain("string literals (the longest 32700)"));
    Assert.That(error.Message, Does.Not.Contain("$SEGMENT"), "a code segment does not hold literals");
  }

  [Test]
  public void Emit_GivenProceduresBeyondTheSegment_ThenTheErrorNamesTheLargestAndTheWayOut() {
    var source = new System.Text.StringBuilder("DIM t AS LONG\n");
    for (var i = 0; i < 40; ++i)
      source.Append("t = t + F").Append(i).Append("&(1)\n");
    source.Append("PRINT t\nEND\n");
    for (var i = 0; i < 40; ++i) {
      source.Append("FUNCTION F").Append(i).Append("&(BYVAL a AS LONG)\n  LOCAL s&\n");
      for (var j = 0; j < (i == 31 ? 30 : 20); ++j)
        source.Append("  s& = s& + a * ").Append(i + 1 + j).Append(" - ").Append(j).Append('\n');
      source.Append("  F").Append(i).Append("& = s&\nEND FUNCTION\n");
    }
    var text = source.ToString();
    var generator = CreateGenerator(text, optimize: false);
    Assert.That(generator.EmitExecutable(), Is.Empty);
    var error = generator.Errors.Single();
    Assert.That(error.Message, Does.Contain("40 procedures (the largest, 'F31'").And.Contain("$SEGMENT"));
    var line = text.Split('\n').ToList().FindIndex(entry => entry.StartsWith("FUNCTION F31&", StringComparison.Ordinal)) + 1;
    Assert.That(error.Position.Line, Is.EqualTo(line), error.ToString());
  }

  [Test]
  public void Emit_GivenAnArrayBeyondTheSegment_ThenTheErrorStandsAtItsDeclaration() {
    var generator = CreateGenerator("DECLARE SUB S\nPRINT 1\nDIM a%(1 TO 20000)\nSHARED a%()\nS\nEND\nSUB S\nSHARED a%()\nPRINT a%(1)\nEND SUB\n", optimize: false);
    Assert.That(generator.EmitExecutable(), Is.Empty);
    var error = generator.Errors.Single();
    Assert.That(error.Position.Line, Is.EqualTo(3), error.ToString());
    Assert.That(error.Message, Does.Contain("the largest, a, 40000"));
  }

  // #947: a program that only just fits its segment has no room to push a return address. Growing one
  // literal byte by byte across the limit must go from a program that runs to an error, with no size
  // in between that builds and overwrites itself.
  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenAProgramGrowingToItsSegmentsEnd_ThenItRunsOrIsRefused(bool com) {
    byte[] Build(int pad, out CodeGenerator generator) {
      generator = CreateGenerator($"a$ = \"{new string('A', 15000)}\"\nb$ = \"{new string('B', pad)}\"\n"
        + "c$ = MID$(a$, 2, 3) + STR$(LEN(b$)) + RIGHT$(b$, 2)\nPRINT c$; 1.5 * LEN(a$)\nEND", optimize: false);
      return com ? generator.EmitCom() : generator.EmitExecutable();
    }

    int fits = 0, refused = 32000;
    while (refused - fits > 1) {
      var middle = (fits + refused) / 2;
      if (Build(middle, out _).Length > 0)
        fits = middle;
      else
        refused = middle;
    }

    Assert.That(Cpu8086.Run(Build(fits, out _)).Output.Trim(), Is.EqualTo($"AAA {fits}BB 22500"));
    Assert.That(Build(refused, out var first), Is.Empty);
    Assert.That(first.Errors.Single().Message, Does.Contain("for the stack; it needs at least 768"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Emit_GivenAValidResidentImage_ThenKeepsTheMzArtifactExecutable(bool optimize) {
    var generator = CreateGenerator("PRINT \"fits\"\nEND", optimize);
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(image.AsSpan(0, 2).SequenceEqual("MZ"u8), Is.True);
    Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo("fits"));
  }
}
