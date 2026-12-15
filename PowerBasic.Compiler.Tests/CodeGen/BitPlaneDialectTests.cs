using System.Diagnostics;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class BitPlaneDialectTests {
  private static readonly Dialect[] _dialects = [
    Dialect.Tb10, Dialect.Tb11, Dialect.Pb21, Dialect.Pb30, Dialect.Pb32, Dialect.Pb35, Dialect.Pb36,
    Dialect.Qb10, Dialect.Qb45, Dialect.Pds70, Dialect.Pds71,
  ];

  private const string Source = """
    DIM a%(0 TO 34), b%(0 TO 34)
    a%(0) = -1
    a%(16) = -1
    a%(32) = -1
    b%(0) = -1
    b%(34) = -1
    FOR i% = 1 TO 33
      b%(i%) = a%(i%-1) XOR a%(i%+1)
    NEXT i%
    PRINT i%
    FOR j% = 0 TO 34
      PRINT b%(j%)
    NEXT j%
    END
    """;

  private static int[] Expected() {
    var values = new int[35];
    values[0] = values[16] = values[32] = -1;
    return [34, -1, .. Enumerable.Range(1, 33).Select(i => values[i - 1] ^ values[i + 1]), -1];
  }

  private static void AssertScalarOracle(string output) {
    var numbers = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
      .Select(int.Parse).ToArray();
    Assert.That(numbers, Is.EqualTo(Expected()));
  }

  [TestCaseSource(nameof(_dialects))]
  public void BooleanNeighbours_GivenCompilingDialect_ThenBothModesMatchTheScalarOracle(Dialect dialect) {
    string Run(bool optimize) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(Source, "TEST.BAS", dialect), "TEST.BAS", dialect), dialect);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return Cpu8086.Run(image).Output;
    }
    var baseline = Run(false);
    AssertScalarOracle(baseline);
    Assert.That(Run(true), Is.EqualTo(baseline));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void BooleanNeighbours_GivenFlatNativeTarget_ThenBothModesMatchTheScalarOracle(string platform) {
    Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
    var work = Directory.CreateTempSubdirectory("pbc-bitplane-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, Source);
      string Run(bool optimize) {
        var stderr = new StringWriter();
        var code = Driver.Run(["--dialect", "pb36", "--platform", platform,
          optimize ? "--optimize" : "--no-optimize", path], TextWriter.Null, stderr);
        Assert.That(code, Is.Zero, stderr.ToString());
        using var process = Process.Start(new ProcessStartInfo(Path.ChangeExtension(path, null)) {
          RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
        })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero);
        return output;
      }
      var baseline = Run(false);
      AssertScalarOracle(baseline);
      Assert.That(Run(true), Is.EqualTo(baseline));
    } finally {
      work.Delete(recursive: true);
    }
  }
}
