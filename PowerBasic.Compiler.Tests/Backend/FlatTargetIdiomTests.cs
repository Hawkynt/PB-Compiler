using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The idiom battery: each program in <c>tests/idioms</c> exercises one family of BASIC idioms, and
/// each must print on x86-32, x64 and the 6502 exactly what its DOS build prints on
/// <see cref="Cpu8086"/>. The DOS build is the oracle because it is the one held byte for byte to the
/// genuine compilers; both builds go through the driver, so the preprocessor and every pass are the
/// ones a user gets.
/// </summary>
[TestFixture]
public sealed class FlatTargetIdiomTests {

  private static string Root => Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../tests/idioms"));

  private static IEnumerable<TestCaseData> Cases() {
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../tests/idioms"));
    if (!Directory.Exists(root))
      yield break;
    foreach (var file in Directory.GetFiles(root, "*.BAS").Order())
      foreach (var platform in (string[])["x86-32", "x64", "6502"])
        yield return new TestCaseData(platform, Path.GetFileName(file))
          .SetName($"Run_GivenAnIdiomProgram_ThenItPrintsWhatDosPrints({platform}, {Path.GetFileName(file)})");
  }

  private static string Lines(string text)
    => string.Join("\n", Vice.Normalize(text).Replace("\r\n", "\n").Replace("\r", "\n").Split('\n')
      .Select(line => line.TrimEnd(' ', '\x1A'))).TrimEnd('\n');

  private static string OnDos(string source) {
    var work = Directory.CreateTempSubdirectory("pbc-idiom-dos-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", path], TextWriter.Null, stderr), Is.Zero, stderr.ToString());
      var exe = Directory.GetFiles(work.FullName).Single(f => f.EndsWith(".EXE", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".COM", StringComparison.OrdinalIgnoreCase));
      var cpu = Cpu8086.Run(File.ReadAllBytes(exe), new Dictionary<string, byte[]>(), out var fault, maxSteps: 400_000_000, exactFloatingPoint: true);
      Assert.That(fault, Is.Null, fault?.Message);
      return cpu.Output;
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenSegmentOverride_ThenBasicAndAsmShareMemory(string platform) {
    const string source = """
      DIM observed%, segment%
      DEF SEG = &H50
      POKE 16, 73
      ! MOV AX, &H50
      ! MOV ES, AX
      ! MOV BX, 16
      ! MOV AL, ES:[BX]
      ! MOV AH, 0
      ! MOV observed%, AX
      ! MOV CX, ES
      ! MOV segment%, CX
      PRINT observed%; segment%
      ! MOV BX, -1
      ! MOV AL, 91
      ! MOV ES:[BX+17], AL
      DEF SEG = &H51
      PRINT PEEK(0)
      DEF SEG
      """;
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo(" 73  80\n 91"));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenFilesMask_ThenMatchingNameOrFileNotFound(string platform) {
    const string source = """
      OPEN "F603.TXT" FOR OUTPUT AS #1
      PRINT #1, "content"
      CLOSE #1
      FILES "F603.TXT"
      KILL "F603.TXT"
      ON ERROR RESUME NEXT
      FILES "F603.TXT"
      PRINT ERR
      ON ERROR GOTO 0
      """;
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo("F603.TXT\n 53"));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenShellCommand_ThenChildFinishesBeforeCaller(string platform) {
    const string source = """
      SHELL "echo child"
      PRINT "parent"
      EXECUTE "echo last"
      PRINT "unreachable"
      """;
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo("child\nparent\nlast"));
  }

  [Test]
  public void Run_GivenShellOn6502_ThenErrorIsTrappable() {
    const string source = """
      ON ERROR RESUME NEXT
      SHELL "echo child"
      PRINT ERR
      ON ERROR GOTO 0
      """;
    Assert.That(Lines(FlatTargets.Run("6502", source)), Is.EqualTo(" 5"));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenChainToSelf_ThenCommonSurvivesAndCallerDoesNotResume(string platform) {
    const string source = """
      COMMON stage%, count&, greeting$
      IF stage% = 0 THEN
        stage% = 1
        count& = 123456
        greeting$ = "hello"
        CHAIN "./PROG"
        PRINT "unreachable"
      END IF
      PRINT stage%; count&; greeting$
      """;
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo(" 1  123456 hello"));
  }

  [Test]
  public void Run_GivenMissingChainTargetOn6502_ThenFileErrorIsTrappable() {
    const string source = """
      ON ERROR RESUME NEXT
      CHAIN "NEXT.PRG"
      PRINT ERR
      ON ERROR GOTO 0
      """;
    Assert.That(Lines(FlatTargets.Run("6502", source)), Is.EqualTo(" 53"));
  }

  [Test]
  public void Run_GivenC64ChainToSelf_ThenCommonSurvivesAndStackReturnsToBasic() {
    const string source = """
      COMMON stage%, count&, greeting$
      IF stage% = 0 THEN
        stage% = 1
        count& = 123456
        greeting$ = "hello"
        CHAIN "PROG.PRG"
        PRINT "unreachable"
      END IF
      PRINT stage%; count&; greeting$
      """;
    var image = CompileC64(source);
    var disk = new Dictionary<string, List<byte>> { ["PROG.PRG"] = [.. image] };
    var result = Cpu6502.RunC64Program(image, disk: disk);
    Assert.Multiple(() => {
      Assert.That(result.Returned, Is.True);
      Assert.That(result.StackPointer, Is.EqualTo(0xFF));
      Assert.That(Lines(result.Output), Is.EqualTo(" 1  123456 hello"));
      Assert.That(disk.ContainsKey("PBCHAIN.$$$"), Is.False);
    });
  }

  [Test]
  public void Run_GivenC64Run_ThenTheNewProgramReplacesTheCaller() {
    var parent = CompileC64("""
      PRINT "parent"
      RUN "NEXT.PRG"
      PRINT "unreachable"
      """);
    var child = CompileC64("PRINT \"child\"");
    var disk = new Dictionary<string, List<byte>> { ["NEXT.PRG"] = [.. child] };
    var result = Cpu6502.RunC64Program(parent, disk: disk);
    Assert.Multiple(() => {
      Assert.That(result.Returned, Is.True);
      Assert.That(result.StackPointer, Is.EqualTo(0xFF));
      Assert.That(Lines(result.Output), Is.EqualTo("parent\nchild"));
      Assert.That(disk.ContainsKey("PBCHAIN.$$$"), Is.False);
    });
  }

  [TestCase(false, 5)]
  [TestCase(true, 7)]
  public void Run_GivenInvalidC64ChainImage_ThenCallerCanTrapTheError(bool oversized, int error) {
    var parent = CompileC64("""
      ON ERROR RESUME NEXT
      CHAIN "NEXT.PRG"
      PRINT ERR
      PRINT "still running"
      ON ERROR GOTO 0
      """);
    var child = CompileC64("PRINT \"unreachable\"");
    if (oversized)
      Array.Resize(ref child, 0xC000 - 0x0801 + 3);
    else
      child[0] = 0;
    var disk = new Dictionary<string, List<byte>> { ["NEXT.PRG"] = [.. child] };
    var result = Cpu6502.RunC64Program(parent, disk: disk);
    Assert.Multiple(() => {
      Assert.That(result.Returned, Is.True);
      Assert.That(Lines(result.Output), Is.EqualTo($" {error}\nstill running"));
    });
  }

  private static byte[] CompileC64(string source) {
    var work = Directory.CreateTempSubdirectory("pbc-chain-c64-");
    try {
      var path = Path.Combine(work.FullName, "PROG.BAS");
      File.WriteAllText(path, source);
      var stderr = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", "--platform", "6502", path], TextWriter.Null, stderr),
        Is.Zero, stderr.ToString());
      return File.ReadAllBytes(Path.ChangeExtension(path, ".PRG"));
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenStringManagerCall_ThenAssemblySeesAndChangesLiveCharacters(string platform) {
    const string source = """
      a$ = "XYZZY"
      ! PUSH WORD PTR a$
      ! CALL GetStrLoc
      ! MOV ES, DX
      ! MOV BX, AX
      ! MOV AL, ES:[BX]
      ! XOR AH, AH
      ! MOV first%, AX
      ! MOV length%, CX
      ! MOV AL, 65
      ! MOV ES:[BX+1], AL
      ! PUSH WORD PTR a$
      ! CALL GET$LEN
      ! MOV again%, AX
      PRINT first%; length%; again%
      PRINT a$
      """;
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo(" 88  5  5\nXAZZY"));
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  [TestCase("6502")]
  public void Run_GivenStringAllocation_ThenHandleCanBeLocatedAndReleased(string platform) {
    const string source = """
      DIM handle%, length%, a$
      ! MOV AX, 2
      ! PUSH AX
      ! CALL GetStrAlloc
      ! MOV handle%, AX
      ! PUSH AX
      ! CALL GET$LOC
      ! MOV ES, DX
      ! MOV BX, AX
      ! MOV AL, 65
      ! MOV ES:[BX], AL
      ! MOV AL, 66
      ! MOV ES:[BX+1], AL
      ! MOV AX, handle%
      ! MOV a$, AX
      PRINT a$
      ! MOV AX, handle%
      ! PUSH AX
      ! CALL GetStrLen
      ! MOV length%, CX
      PRINT length%
      ! XOR AX, AX
      ! MOV a$, AX
      ! PUSH handle%
      ! CALL RLS$ALLOC
      """;
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo("AB\n 2"));
  }

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenAnIdiomProgram_ThenItPrintsWhatDosPrints(string platform, string name) {
    var source = File.ReadAllText(Path.Combine(Root, name));
    Assert.That(Lines(FlatTargets.Run(platform, source)), Is.EqualTo(Lines(OnDos(source))));
  }
}
