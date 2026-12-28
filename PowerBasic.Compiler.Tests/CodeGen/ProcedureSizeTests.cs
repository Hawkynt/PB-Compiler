using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// The code segment and size the listing gives each procedure (#978), and the size probe that puts
/// every procedure in a far segment of its own. A size is the bytes from the procedure's entry to the
/// end of its last block: its own code and its inline code tables, without the alignment before it
/// and without the shared runtime.
/// </summary>
[TestFixture]
public sealed class ProcedureSizeTests {

  /// <summary>The most alignment padding one procedure entry gets: a paragraph.</summary>
  private const int MaxPadding = 15;

  private static (byte[] Image, CodeGenerator Generator, SemanticModel Model) Compile(string source, Dialect dialect,
      bool optimize, bool segmentEach = false) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, MeasureProcedures = true, SegmentEach = segmentEach };
    return (generator.EmitExecutable(), generator, model);
  }

  /// <summary>The listed procedure <paramref name="name"/>, its type suffix aside.</summary>
  private static CodeGenerator.ListingProcedure Procedure(CodeGenerator.ListingInfo info, string name)
    => info.Procedures.Single(procedure => procedure.Name.TrimEnd('%', '&', '!', '#', '$', '@')
      .Equals(name, StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// The procedures of one far segment tile it: each starts where the one before it ended plus at
  /// most a paragraph of padding, and the last ends at most a paragraph before the segment does.
  /// </summary>
  private static void AssertTiles(CodeGenerator.ListingInfo info, int segment) {
    var length = info.CodeSegments.Single(entry => entry.Segment == segment).Length;
    var procedures = info.Procedures.Where(procedure => procedure.Segment == segment && !procedure.IsExternal)
      .OrderBy(procedure => procedure.CodeOffset).ToList();
    Assert.That(procedures, Is.Not.Empty, $"segment {segment} holds procedures");
    var end = 0;
    var padding = 0;
    foreach (var procedure in procedures) {
      Assert.That(procedure.Size, Is.GreaterThan(0), procedure.Name);
      Assert.That(procedure.CodeOffset - end, Is.InRange(0, MaxPadding), $"padding before {procedure.Name}");
      padding += procedure.CodeOffset - end;
      end = procedure.CodeOffset + procedure.Size;
    }
    Assert.That(length - end, Is.InRange(0, MaxPadding), $"padding at the end of segment {segment}");
    padding += length - end;
    Assert.That(procedures.Sum(procedure => procedure.Size), Is.EqualTo(length - padding),
      $"segment {segment}: the sizes sum to its length minus its padding");
  }

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, false)]
  [TestCase(Dialect.Pb36, true)]
  public void TwoSegments_WhenListed_ThenEveryProcedureHasItsSegmentAndSize_AndTheSizesTileTheFarSegments(Dialect dialect,
      bool optimize) {
    var (image, generator, _) = Compile(CodeSegmentTests.TwoSegments, dialect, optimize);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(image, Is.Not.Empty);
    var info = generator.DescribeImage(includeLayout: true);

    Assert.Multiple(() => {
      Assert.That(Procedure(info, "Ten").Segment, Is.EqualTo(0));
      Assert.That(Procedure(info, "Show").Segment, Is.EqualTo(1));
      Assert.That(Procedure(info, "Pick").Segment, Is.EqualTo(1));
      Assert.That(Procedure(info, "Twice").Segment, Is.EqualTo(2));
      Assert.That(Procedure(info, "Half").Segment, Is.EqualTo(2));
      Assert.That(Procedure(info, "Ten").Size, Is.GreaterThan(0));
      Assert.That(info.CodeSegments.Select(entry => entry.Segment), Is.EqualTo(new[] { 0, 1, 2 }));
      Assert.That(info.CodeSegments[0].Length, Is.EqualTo(info.CodeLength));
    });
    AssertTiles(info, 1);
    AssertTiles(info, 2);
  }

  [Test]
  public void TwoSegments_WhenListed_ThenTheDenseSelectsTableCountsToItsProcedure() {
    var (_, generator, _) = Compile(CodeSegmentTests.TwoSegments, Dialect.Pb35, optimize: true);
    var info = generator.DescribeImage(includeLayout: true);
    // Pick$'s nine cases are a jump table inside its own bytes, so it outweighs Show's few statements
    Assert.That(Procedure(info, "Pick").Size, Is.GreaterThan(Procedure(info, "Half").Size));
  }

  [Test]
  public void TwoSegments_WhenRendered_ThenEachProcedureLineCarriesItsSegmentAndSize() {
    var (_, generator, model) = Compile(CodeSegmentTests.TwoSegments, Dialect.Pb35, optimize: false);
    var info = generator.DescribeImage(includeLayout: true);
    var text = Listing.Render("T.BAS", model, info);
    var show = Procedure(info, "Show");

    Assert.Multiple(() => {
      Assert.That(text, Does.Contain($"  {show.CodeOffset:X4}    1  {show.Size,6}  SUB       "));
      Assert.That(text, Does.Contain("Code segments (segment, length)"));
      Assert.That(text, Does.Contain($"    1  {info.CodeSegments[1].Length,6}"));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void OneSegment_WhenRendered_ThenTheLinesKeepTheirOffsetKindAndSignature_AndListNoSegmentTable(bool optimize) {
    var (_, generator, model) = Compile(Recursive, Dialect.Pb35, optimize);
    var info = generator.DescribeImage(includeLayout: true);
    var text = Listing.Render("T.BAS", model, info);
    var greet = Procedure(info, "Greet");

    Assert.Multiple(() => {
      Assert.That(greet.Segment, Is.EqualTo(0));
      Assert.That(greet.Size, Is.GreaterThan(0));
      Assert.That(text, Does.Contain($"  {greet.CodeOffset:X4}    0  {greet.Size,6}  SUB       Greet("));
      Assert.That(text, Does.Not.Contain("Code segments"));
    });
  }

  /// <summary>A program whose one SUB calls itself, which no optimizer inlines away.</summary>
  private const string Recursive = "DECLARE SUB Greet(BYVAL n%)\nGreet 3\nEND\n"
    + "SUB Greet(BYVAL n%)\n  IF n% > 0 THEN Greet n% - 1\n  PRINT \"hi\"; n%\nEND SUB\n";

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, true)]
  public void Unmeasured_ThenTheSizeIsUnknown_AndTheImageIsTheSame(Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(Recursive, "T.BAS", dialect), "T.BAS", dialect), dialect);
    var plain = new CodeGenerator(model) { Optimize = optimize };
    var image = plain.EmitExecutable();

    Assert.That(Procedure(plain.DescribeImage(), "Greet").Size, Is.EqualTo(-1));
    Assert.That(Compile(Recursive, dialect, optimize).Image, Is.EqualTo(image),
      "the label that measures a procedure changes no byte");
  }

  [TestCase(Dialect.Pb35, false)]
  [TestCase(Dialect.Pb35, true)]
  [TestCase(Dialect.Pb36, true)]
  public void HundredFiftyFunctionsWithoutSegments_WhenEachIsInASegmentOfItsOwn_ThenItBuildsAndRuns(Dialect dialect,
      bool optimize) {
    var source = CodeSegmentTests.HundredFiftyFunctions().Replace("$SEGMENT\n", "");
    var (image, generator, _) = Compile(source, dialect, optimize, segmentEach: true);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var info = generator.DescribeImage(includeLayout: true);

    // the optimizer may inline a function called once; every one it keeps is in its own segment
    var kept = Enumerable.Range(0, 150)
      .Select(i => (Index: i, Listed: info.Procedures.Where(procedure => procedure.Name.TrimEnd('&') == $"F{i}").ToList()))
      .Where(entry => entry.Listed.Count == 1 && entry.Listed[0].CodeOffset >= 0)
      .ToList();
    if (!optimize)
      Assert.That(kept, Has.Count.EqualTo(150));
    foreach (var (index, listed) in kept) {
      Assert.That(listed[0].Segment, Is.EqualTo(index + 1), $"F{index}: its own far segment, numbered in source order");
      AssertTiles(info, index + 1);
    }
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, cpu.Output);
    Assert.That(cpu.Output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'), Is.EqualTo(new[] { "start", "sum 226500 " }));
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void SegmentEach_GivenAProcedureThatHandlesErrors_ThenItStaysInTheMainSegment(Dialect dialect) {
    const string source = """
      DECLARE SUB Guarded()
      DECLARE FUNCTION Plain%(BYVAL x%)
      Guarded
      PRINT Plain%(4)
      END
      SUB Guarded()
        ON ERROR GOTO Trap
        ERROR 5
        PRINT "after"
        EXIT SUB
      Trap:
        PRINT "trap"; ERR
        RESUME NEXT
      END SUB
      FUNCTION Plain%(BYVAL x%)
        IF x% > 1 THEN Plain% = Plain%(x% - 1) + 3 ELSE Plain% = x% * 3
      END FUNCTION
      """;
    var (image, generator, _) = Compile(source, dialect, optimize: true, segmentEach: true);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var info = generator.DescribeImage(includeLayout: true);

    Assert.Multiple(() => {
      Assert.That(Procedure(info, "Guarded").Segment, Is.EqualTo(0));
      Assert.That(Procedure(info, "Plain").Segment, Is.EqualTo(2), "numbered in source order, the main segment's one skipped");
    });
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null, cpu.Output);
    Assert.That(cpu.Output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'), Is.EqualTo(new[] { "trap 5 ", "after", " 12 " }));
  }

  [Test]
  public void SegmentEach_GivenAnEmptySub_ThenItIsTheSmallestProcedure_AndFillsItsSegment() {
    const string source = "DECLARE SUB Nothing()\nDECLARE SUB Something()\nNothing\nSomething\nEND\n"
      + "SUB Nothing()\nEND SUB\nSUB Something()\n  PRINT \"x\"\nEND SUB\n";
    var (_, generator, _) = Compile(source, Dialect.Pb35, optimize: false, segmentEach: true);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var info = generator.DescribeImage(includeLayout: true);
    var nothing = Procedure(info, "Nothing");

    Assert.Multiple(() => {
      Assert.That(nothing.Size, Is.GreaterThan(0).And.LessThan(Procedure(info, "Something").Size));
      Assert.That(nothing.CodeOffset, Is.EqualTo(0));
      Assert.That(info.CodeSegments.Single(entry => entry.Segment == nothing.Segment).Length, Is.EqualTo(nothing.Size));
    });
  }

  /// <summary>A SUB of <paramref name="statements"/> identical PRINTs: its size grows by the same bytes for each.</summary>
  private static string Big(int statements) {
    var source = new System.Text.StringBuilder("DECLARE SUB Big(BYVAL x&)\nBig 1\nEND\nSUB Big(BYVAL x&)\n");
    for (var i = 0; i < statements; ++i)
      source.Append("  PRINT x&;\n");
    return source.Append("END SUB\n").ToString();
  }

  [Test]
  [Category("Slow")]
  public void SegmentEach_GivenAProcedureAroundSixtyFourKilobytes_ThenJustUnderBuilds_AndJustOverIsError408NamingIt() {
    int SizeOf(int statements) {
      var (_, generator, _) = Compile(Big(statements), Dialect.Pb35, optimize: false, segmentEach: true);
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return Procedure(generator.DescribeImage(includeLayout: true), "Big").Size;
    }
    var small = SizeOf(10);
    var step = SizeOf(11) - small;
    Assert.That(step, Is.GreaterThan(0));
    var under = 10 + (0x10000 - small) / step;

    var (image, fits, _) = Compile(Big(under), Dialect.Pb35, optimize: false, segmentEach: true);
    Assert.That(fits.Errors, Is.Empty, string.Join("; ", fits.Errors));
    Assert.That(image, Is.Not.Empty);
    Assert.That(Procedure(fits.DescribeImage(includeLayout: true), "Big").Size, Is.InRange(0x10000 - step + 1, 0x10000));

    var (refused, over, _) = Compile(Big(under + 1), Dialect.Pb35, optimize: false, segmentEach: true);
    Assert.That(refused, Is.Empty);
    Assert.That(string.Join("; ", over.Errors), Does.Contain("Error 408").And.Contain("(Big)"));
  }

  [TestCase("$COMPILE COM\nDECLARE SUB S\nS\nEND\nSUB S\nEND SUB\n", "COM file is one segment", Dialect.Pb35)]
  [TestCase("DECLARE SUB S\nS\nEND\nSUB S\n! nop\nEND SUB\n", "S holds inline assembly", Dialect.Pb35)]
  [TestCase("DECLARE SUB A()\nDECLARE SUB C()\nC\nEND\nSUB A()\nEND SUB\nSUB C()\n  DIM w AS DWORD\n  w = CODEPTR32(A)\n  CALL DWORD w BDECL()\nEND SUB\n",
    "C calls through a pointer", Dialect.Pb36)]
  public void SegmentEach_GivenWhatAFarSegmentCannotHold_ThenItIsRefusedByName(string source, string reason, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = false, MeasureProcedures = true, SegmentEach = true };
    var image = source.StartsWith("$COMPILE COM", StringComparison.Ordinal) ? generator.EmitCom() : generator.EmitExecutable();

    Assert.That(image, Is.Empty);
    Assert.That(string.Join("; ", generator.Errors), Does.Contain("--segment-each: " ).And.Contain(reason));
  }
}
