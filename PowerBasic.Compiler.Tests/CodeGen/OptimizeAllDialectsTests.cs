using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// The optimizer is a dialect-agnostic axis: it is only on by default for pb36, but EVERY
/// EXE-producing dialect must be able to run the full optimization pipeline (forced via
/// <see cref="CodeGenerator.Optimize"/>) and still emit a valid program. This pins
/// "every dialect may be fully optimized" so a future dialect-specific codegen path cannot
/// silently regress it.
/// </summary>
[TestFixture]
public sealed class OptimizeAllDialectsTests {

  // The compiling (EXE-producing) dialects across the three families; the interpreter dialects
  // (BASICA/GW/QBasic) emit no EXE and are excluded.
  private static readonly Dialect[] _compilingDialects = [
    Dialect.Tb10, Dialect.Tb11, Dialect.Pb21, Dialect.Pb30, Dialect.Pb32, Dialect.Pb35, Dialect.Pb36,
    Dialect.Qb10, Dialect.Qb45, Dialect.Pds70, Dialect.Pds71,
  ];

  // Syntax in the common subset of every listed dialect.
  private const string Source = """
    A% = 2
    B% = A% * 3 + 1
    OPEN "R.TXT" FOR OUTPUT AS #1
    PRINT #1, B%
    CLOSE #1
    END
    """;

  [TestCaseSource(nameof(_compilingDialects))]
  public void EmitExecutable_WithOptimizerForcedOn_SucceedsForEveryDialect(Dialect dialect) {
    var unit = Parser.Parse(Lexer.Tokenize(Source, "TEST.BAS", dialect), "TEST.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, $"{dialect} bind: " + string.Join("; ", model.Errors));

    var generator = new CodeGenerator(model) { Optimize = true };
    var exe = generator.EmitExecutable();

    Assert.Multiple(() => {
      Assert.That(generator.Errors, Is.Empty, $"{dialect} optimized codegen: " + string.Join("; ", generator.Errors));
      Assert.That(exe, Is.Not.Empty, $"{dialect} produced an empty EXE under the optimizer");
    });
  }

  [TestCaseSource(nameof(_compilingDialects))]
  public void Execute_GivenDenseSelectWithAHole_WhenSizeAndFaithful_ThenSameOutput(Dialect dialect) {
    const string source = """
      FOR i% = 1 TO 8
        READ x%
        SELECT CASE x%
          CASE 0
            PRINT "a";
          CASE 1
            PRINT "b";
          CASE 2
            PRINT "c";
          CASE 4
            PRINT "d";
          CASE 5
            PRINT "e";
          CASE ELSE
            PRINT "z";
        END SELECT
      NEXT i%
      DATA -1, 0, 1, 2, 3, 4, 5, 6
      END
      """;

    string Run(bool optimize) {
      var unit = Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect);
      var model = Binder.Bind(unit, dialect);
      Assert.That(model.Errors, Is.Empty, $"{dialect} bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"{dialect} codegen: " + string.Join("; ", generator.Errors));
      return Cpu8086.Run(image).Output;
    }

    var faithful = Run(false);
    var size = Run(true);
    Assert.Multiple(() => {
      Assert.That(faithful.Trim(), Is.EqualTo("zabczdez"));
      Assert.That(size, Is.EqualTo(faithful), "SIZE must preserve every arm, hole and out-of-range value");
    });
  }

  [TestCaseSource(nameof(_compilingDialects))]
  [Category("Slow")]
  public void LookupTable_GivenBothOptimizerModes_ThenEveryPrintedValueAgrees(Dialect dialect) {
    const string source = """
      DIM A%(0 TO 31)
      FOR I% = 0 TO 31
        A%(I%) = I% * I% + 3 * I% + 7
      NEXT I%
      FOR I% = 0 TO 31
        PRINT A%(I%)
      NEXT I%
      END
      """;
    var expectedValues = Enumerable.Range(0, 32).Select(i => i * i + 3 * i + 7)
      .Select(value => value.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    var expected = Run(false);
    var actual = Run(true);
    Assert.Multiple(() => {
      Assert.That(expected.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(expectedValues),
        $"unoptimized lookup-table values differ for {dialect}");
      Assert.That(actual, Is.EqualTo(expected), $"lookup-table output differs for {dialect}");
    });

    string Run(bool optimize) {
      var unit = Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect);
      var model = Binder.Bind(unit, dialect);
      Assert.That(model.Errors, Is.Empty, $"{dialect} bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, $"{dialect} codegen: " + string.Join("; ", generator.Errors));
      return Cpu8086.Run(image).Output;
    }
  }
}
