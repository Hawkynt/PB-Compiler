using System.Diagnostics;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Microsoft Binary Format on x86-32, x64 and the 6502: the dialects that store SINGLE and DOUBLE as
/// MBF (BASICA, GW-BASIC, QuickBASIC 1-3) must print and write what their DOS build does on
/// <see cref="Cpu8086"/> - the MBF cell's value read back exactly, rounded to 24 or 56 bits on the way
/// in, MBF's own range below SINGLE's, error 6 past it, and the MKS$/MKD$ bytes.
/// </summary>
[TestFixture]
public sealed class FlatTargetMbfTests {

  private const string QuickBasic = """
    OPEN "RESULT.TXT" FOR OUTPUT AS #1
    A! = 1 / 3
    B# = 1# / 3#
    PRINT #1, A!; B#; A! * 3; B# * 3#
    C# = 2# / 7#
    D# = C# * 7#
    PRINT #1, C#; D#; D# - 2#
    E! = 1E+38
    F! = 3E-39
    PRINT #1, E!; F!; F! * 2
    G# = 1.234567890123456D+30
    PRINT #1, G#; G# / 1D+15
    H! = B#
    PRINT #1, H!; CVS(MKS$(-2.5)); CVD(MKD$(1# / 3#))
    M$ = MKS$(-2.5) + MKD$(1#)
    FOR I% = 1 TO LEN(M$)
      PRINT #1, ASC(MID$(M$, I%, 1));
    NEXT I%
    PRINT #1,
    DIM R!(5)
    FOR I% = 1 TO 5
      R!(I%) = I% / 4
    NEXT I%
    S! = 0
    FOR I% = 1 TO 5
      S! = S! + R!(I%)
    NEXT I%
    PRINT #1, S!; R!(3)
    ON ERROR GOTO Trap
    E! = E! * 100
    PRINT #1, "after"; E!
    CLOSE #1
    END
    Trap:
    PRINT #1, "error"; ERR
    RESUME NEXT
    """;

  private const string GwBasic = """
    10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
    20 A! = 1 / 3: B# = 1# / 3#
    30 PRINT #1, A!; B#; A! * 3; B# * 3#
    40 C! = B#: D# = A!
    50 PRINT #1, C!; D#; CVS(MKS$(.75))
    60 E# = 2# / 3#: F! = E#
    70 PRINT #1, E#; F!; F! - .6666667
    80 X = 1.5E+38: Y = X * 2
    90 PRINT #1, X; Y
    100 CLOSE #1
    110 SYSTEM
    """;

  private static IEnumerable<TestCaseData> Cases() {
    foreach (var platform in (string[])["x86-32", "x64", "6502"]) {
      yield return new TestCaseData(platform, "qb30", QuickBasic).SetName($"Run_GivenMbfStorage_ThenItWritesWhatDosWrites({platform}, qb30)");
      yield return new TestCaseData(platform, "gw", GwBasic).SetName($"Run_GivenMbfStorage_ThenItWritesWhatDosWrites({platform}, gw)");
    }
  }

  private static string Lines(string text)
    => string.Join("\n", text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').Select(line => line.TrimEnd(' ', '\x1A'))).TrimEnd('\n');

  private static string Compile(string dialect, string? platform, string source, DirectoryInfo work) {
    var path = Path.Combine(work.FullName, "PROG.BAS");
    File.WriteAllText(path, source);
    var output = Path.Combine(work.FullName, platform is null ? "PROG.EXE" : platform == "6502" ? "PROG.PRG" : "prog");
    var stderr = new StringWriter();
    List<string> args = ["--dialect", dialect];
    if (platform is not null)
      args.AddRange(["--platform", platform]);
    args.AddRange(["-O", output, path]);
    Assert.That(Driver.Run([.. args], TextWriter.Null, stderr), Is.Zero, stderr.ToString());
    return output;
  }

  internal static string OnDos(string dialect, string source) {
    var work = Directory.CreateTempSubdirectory("pbc-mbf-dos-");
    try {
      var exe = Compile(dialect, null, source, work);
      var cpu = Cpu8086.Run(File.ReadAllBytes(exe), new Dictionary<string, byte[]>(), out var fault, maxSteps: 100_000_000, exactFloatingPoint: true);
      Assert.That(fault, Is.Null, fault?.Message);
      return Lines(cpu.FileContent("RESULT.TXT") ?? "");
    } finally {
      work.Delete(recursive: true);
    }
  }

  internal static string OnFlat(string platform, string dialect, string source) {
    var work = Directory.CreateTempSubdirectory("pbc-mbf-flat-");
    try {
      var output = Compile(dialect, platform, source, work);
      if (platform == "6502") {
        var disk = new Dictionary<string, List<byte>>();
        var result = Cpu6502.RunC64Program(File.ReadAllBytes(output), disk: disk);
        Assert.That(result.Returned, Is.True, "the program returns to BASIC");
        return Lines(disk.TryGetValue("RESULT.TXT", out var bytes) ? System.Text.Encoding.Latin1.GetString([.. bytes]) : "");
      }
      Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
      using var process = Process.Start(new ProcessStartInfo(output) { UseShellExecute = false, WorkingDirectory = work.FullName })!;
      Assert.That(process.WaitForExit(TimeSpan.FromSeconds(30)), Is.True, "the program finishes");
      return Lines(File.ReadAllText(Path.Combine(work.FullName, "RESULT.TXT"), System.Text.Encoding.Latin1));
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenMbfStorage_ThenItWritesWhatDosWrites(string platform, string dialect, string source) {
    var dos = OnDos(dialect, source);
    Assert.That(dos, Is.Not.Empty, "the DOS build writes RESULT.TXT");
    Assert.That(OnFlat(platform, dialect, source), Is.EqualTo(dos));
  }
}
