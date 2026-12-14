using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class DeadGlobalDataTests {

  private static readonly Dialect[] _dialects = Enum.GetValues<Dialect>();

  private static (CodeGenerator.ListingInfo Listing, string Output) CompileAndRun(
      string source, Dialect dialect, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    return (generator.DescribeImage(), run.Output);
  }

  [TestCaseSource(nameof(_dialects))]
  public void Run_GivenPortableWriteOnlyVariable_ThenBothModesProduceIdenticalOutput(Dialect dialect) {
    const string source = """
      10 A% = 0
      20 FOR I% = 1 TO 6
      30 A% = A% + I%
      40 Z% = I%
      50 NEXT I%
      60 A% = A% * 2
      70 PRINT A%
      80 END
      """;
    var original = CompileAndRun(source, dialect, optimize: false);
    var optimized = CompileAndRun(source, dialect, optimize: true);

    Assert.Multiple(() => {
      Assert.That(original.Output.Trim(), Is.EqualTo("42"));
      Assert.That(optimized.Output, Is.EqualTo(original.Output));
    });
  }

  [Test]
  public void Run_GivenTwoWritersAndNoReader_ThenNativeDataSlotDisappears() {
    const string source = """
      DIM unused AS SHARED INTEGER
      DECLARE SUB Writer()
      unused = 1
      CALL Writer()
      PRINT "done"
      END
      SUB Writer() NOINLINE
        unused = 2
        PRINT "writer"
      END SUB
      """;
    var original = CompileAndRun(source, Dialect.Pb36, optimize: false);
    var optimized = CompileAndRun(source, Dialect.Pb36, optimize: true);

    Assert.Multiple(() => {
      Assert.That(original.Listing.DataSlots.Any(slot =>
        slot.Name.Equals("unused", StringComparison.OrdinalIgnoreCase)), Is.True);
      Assert.That(optimized.Listing.DataSlots.Any(slot =>
        slot.Name.Equals("unused", StringComparison.OrdinalIgnoreCase)), Is.False);
      Assert.That(original.Output.Trim(), Does.Contain("writer"));
      Assert.That(original.Output.Trim(), Does.Contain("done"));
      Assert.That(optimized.Output, Is.EqualTo(original.Output));
    });
  }
}
