using System.Diagnostics;
using System.Text;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The differential battery on the flat targets: every <c>tests/diff/**/*.BAS</c> is compiled for
/// DOS and for x86-32, x64 and the 6502 in the dialect its battery uses, and what each flat build
/// leaves in the files it writes (and prints) must be what the DOS build leaves on <see cref="Cpu8086"/>.
/// The DOS build is the oracle because <c>scripts/run-diff-tests.sh</c> holds it to the genuine compilers.
/// </summary>
[TestFixture, Category("Slow")]
public sealed class FlatTargetDiffBatteryTests {

  private static readonly string _repoRoot =
    Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

  private static string DiffRoot => Path.Combine(_repoRoot, "tests", "diff");

  /// <summary>Which programs a run takes: <c>DIFF_SHARD=k/n</c> is every n-th from the k-th on, as in <c>scripts/run-diff-tests.sh</c>; without it, all.</summary>
  private static IEnumerable<string> Shard(IEnumerable<string> files, string? shard) {
    if (shard?.Split('/') is not [var k, var n])
      return files;
    var (index, count) = (int.Parse(k) - 1, int.Parse(n));
    return files.Where((_, i) => i % count == index);
  }

  public static IEnumerable<TestCaseData> Cases() {
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tests", "diff"));
    if (!Directory.Exists(root))
      yield break;
    var files = Directory.EnumerateFiles(root, "*.BAS", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase);
    foreach (var file in Shard(files, Environment.GetEnvironmentVariable("DIFF_SHARD")))
      foreach (var platform in (string[])["x86-32", "x64", "6502"])
        yield return new TestCaseData(platform, Path.GetRelativePath(root, file).Replace('\\', '/'));
  }

  private static string DialectOf(string program) => program.Contains('/') ? program[..program.IndexOf('/')] : "pb35";

  /// <summary>What a run left behind: each file it wrote, and what it printed.</summary>
  private static string Observe(IEnumerable<(string Name, byte[] Bytes)> files, string printed) {
    var text = new StringBuilder();
    foreach (var (name, bytes) in files.Where(f => !f.Name.Equals("T.EXE", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name.ToUpperInvariant(), StringComparer.Ordinal))
      text.Append("== ").Append(name.ToUpperInvariant()).Append('\n').Append(Lines(Encoding.Latin1.GetString(bytes))).Append('\n');
    text.Append("== (printed)\n").Append(Lines(printed));
    return text.ToString();
  }

  private static string Lines(string text)
    => string.Join("\n", text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n')
      .Select(line => line.TrimEnd(' ', '\x1A'))).TrimEnd('\n');

  private static int Compile(string program, string? platform, string directory, out string output, out string diagnostics) {
    var source = Path.Combine(DiffRoot, program);
    // every build is T.EXE, the name the DOS battery runs a program under and DIFF21 chains back to
    output = Path.Combine(directory, "T.EXE");
    var stderr = new StringWriter();
    List<string> args = ["--dialect", DialectOf(program)];
    if (platform is not null)
      args.AddRange(["--platform", platform]);
    args.AddRange(["-O", output, source]);
    var code = Driver.Run([.. args], TextWriter.Null, stderr);
    diagnostics = stderr.ToString().Trim();
    return code;
  }

  // the DOS build of a program is the same oracle for all three flat targets: run it once
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Observed, string Why)> _dos = new();

  private static string? OnDos(string program, out string why) {
    var (observed, reason) = _dos.GetOrAdd(program, p => (RunOnDos(p, out var w), w));
    why = reason;
    return observed;
  }

  private static string? RunOnDos(string program, out string why) {
    var work = Directory.CreateTempSubdirectory("pbc-diff-dos-");
    try {
      if (Compile(program, null, work.FullName, out var exe, out why) != 0)
        return null;
      var image = File.Exists(exe) ? exe : Directory.GetFiles(work.FullName).Single(f => f.EndsWith(".COM", StringComparison.OrdinalIgnoreCase));
      Cpu8086 cpu;
      try {
        cpu = Cpu8086.Run(File.ReadAllBytes(image), maxSteps: 400_000_000, exactFloatingPoint: true);
      } catch (Cpu8086Exception fault) {
        why = fault.Message;
        return null;
      }
      return Observe(cpu.FileNames.Select(name => (name, cpu.FileBytes(name)!)), cpu.Output);
    } finally {
      work.Delete(recursive: true);
    }
  }

  private static string OnFlat(string platform, string program, out string? declined) {
    var work = Directory.CreateTempSubdirectory("pbc-diff-flat-");
    try {
      if (Compile(program, platform, work.FullName, out var output, out var diagnostics) != 0) {
        declined = diagnostics;
        return "";
      }
      declined = null;
      if (platform == "6502") {
        var image = File.ReadAllBytes(output);
        var disk = new Dictionary<string, List<byte>> { ["T.EXE"] = [.. image] };
        var result = Cpu6502.RunC64Program(image, maxSteps: 400_000_000, disk: disk);
        Assert.That(result.Returned, Is.True, "the program returns to BASIC within the step budget");
        return Observe(disk.Select(pair => (pair.Key, pair.Value.ToArray())), result.Output);
      }
      Assume.That(OperatingSystem.IsLinux(), "the programs are Linux executables");
      using var process = Process.Start(new ProcessStartInfo(output) {
        RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false, WorkingDirectory = work.FullName,
      })!;
      process.StandardInput.Close();
      var printed = process.StandardOutput.ReadToEndAsync();
      if (!process.WaitForExit(TimeSpan.FromSeconds(60))) {
        process.Kill();
        Assert.Fail($"{program} did not finish");
      }
      var files = Directory.GetFiles(work.FullName).Where(f => f != output)
        .Select(f => (Path.GetFileName(f), File.ReadAllBytes(f)));
      return Observe(files, printed.Result);
    } finally {
      work.Delete(recursive: true);
    }
  }

  private const string Hosted = "x86-32 x64", C64 = "6502", Every = "x86-32 x64 6502";

  /// <summary>
  /// A program a flat target does not do as DOS does, and why that is the target's nature rather than
  /// a gap: <see cref="Evidence"/> is a pattern the decline (or, for a divergence, the flat run) must match,
  /// so the pin breaks when the reason changes. A pin that no longer applies fails until it is removed.
  /// </summary>
  private sealed record Pin(string Program, string Platforms, string Evidence, string Why) {
    public bool On(string platform) => this.Platforms.Split(' ').Contains(platform);
  }

  private const string Graphics = @"runtime has no rt_(pset|preset|point|line\w*|circle|paint|draw|graphics\w*|get\w*|put\w*|pmap|window|view)\b";

  private static readonly string[] _consetDialects =
    ["", "basica/", "gw/", "pb21/", "pb30/", "pds70/", "pds71/", "qb10/", "qb20/", "qb30/", "qb40/", "qb45/", "qbasic/", "tb10/", "tb11/"];

  /// <summary>The programs a flat target refuses to compile.</summary>
  private static readonly Pin[] _declines = [
    // COLOR: the flat targets' console has no attribute to set yet (no row in BACKENDS.md's idiom table)
    .. _consetDialects.Select(d => new Pin($"{d}CONSET.BAS", Every, "rt_color_foreground", "COLOR has no flat-target console meaning yet")),
    new("qb45/CONSETG.BAS", Every, "rt_color_foreground", "COLOR has no flat-target console meaning yet"),
    // graphics: a terminal and the C64's screen editor have text only (SCREEN n > 0 is error 5), and
    // the flat runtimes draw nothing
    .. ((string[])["SCREENRE.BAS", "gw/SCREENRE.BAS", "qb45/SCREENRE.BAS", "qb45/DIFF03.BAS", "qb45/DIFF04.BAS"])
      .Select(program => new Pin(program, Every, Graphics, "a graphics statement")),
    // the C64's 46 KB: code and data past $C000, where the KERNAL and I/O live
    .. ((string[])["qb10/DIFF01.BAS", "qb20/DIFF01.BAS", "qb30/DIFF01.BAS"])
      .Select(program => new Pin(program, C64, @"past the \$C000 available", "too large for a C64")),
  ];

  /// <summary>The programs a flat target compiles and runs to a different, explained, result.</summary>
  private static readonly Pin[] _divergences = [
    // CONSIN / CONSOUT ask whether the console is a terminal; the battery runs the program in a pipe
    new("DIFF08.BAS", Hosted, " 3\n-1\n 0\n 0\n", "CONSIN / CONSOUT in a pipe"),
    // a 400 KB DIM HUGE does not fit a C64 (7); a STRING$(8174) does not fit its string heap (14)
    new("DIFF17.BAS", C64, "Error 7", "too large for a C64"),
    new("DIFF20.BAS", C64, " 14  0\n", "too large for a C64's string heap"),
  ];

  private static Pin? Pinned(Pin[] pins, string platform, string program)
    => pins.SingleOrDefault(pin => pin.On(platform) && pin.Program.Equals(program, StringComparison.OrdinalIgnoreCase));

  // 549 programs on three targets take about half an hour, so the battery is a CI job of its own and runs
  // when a filter names this method (FullyQualifiedName~FlatTargetDiffBatteryTests.Run_)
  [TestCaseSource(nameof(Cases)), Explicit("half an hour long: run it by name")]
  public void Run_GivenADiffProgram_ThenTheFlatBuildDoesWhatTheDosBuildDoes(string platform, string program) {
    var flat = OnFlat(platform, program, out var declined);
    var decline = Pinned(_declines, platform, program);
    if (declined is not null) {
      Assert.That(decline, Is.Not.Null, $"{program} declines on {platform}, and no pin says why: {declined}");
      Assert.That(declined, Does.Match(decline!.Evidence), $"{program} declines on {platform} for another reason than it is pinned for");
      Assert.Pass($"pinned decline: {decline.Why}");
    }
    Assert.That(decline, Is.Null, $"{program} compiles on {platform} now: take it off the decline list");
    var dos = OnDos(program, out var why);
    Assert.That(dos, Is.Not.Null, $"the DOS build of {program} does not run: {why}");
    var divergence = Pinned(_divergences, platform, program);
    if (divergence is null) {
      Assert.That(flat, Is.EqualTo(dos));
      return;
    }
    Assert.That(flat, Is.Not.EqualTo(dos), $"{program} agrees with DOS on {platform} now: take it off the divergence list");
    Assert.That(flat, Does.Match(divergence.Evidence), $"{program} diverges on {platform} otherwise than it is pinned for");
    Assert.Pass($"pinned divergence: {divergence.Why}");
  }

  [Test]
  public void Shard_GivenEveryShard_ThenEachProgramIsInExactlyOne() {
    string[] files = ["a", "b", "c", "d", "e", "f", "g"];
    Assert.That(Enumerable.Range(1, 3).SelectMany(k => Shard(files, $"{k}/3")), Is.EquivalentTo(files));
    Assert.That(Shard(files, "2/3"), Is.EqualTo(new[] { "b", "e" }));
    Assert.That(Shard(files, null), Is.EqualTo(files));
  }

  [Test]
  public void Pins_GivenTheLists_ThenEachNamesABatteryProgramOnAFlatTarget() {
    foreach (var pin in _declines.Concat(_divergences)) {
      Assert.That(File.Exists(Path.Combine(DiffRoot, pin.Program)), Is.True, pin.Program);
      Assert.That(pin.Platforms.Split(' '), Is.SubsetOf((string[])["x86-32", "x64", "6502"]), pin.Program);
    }
    foreach (var platform in (string[])["x86-32", "x64", "6502"])
      Assert.That(_declines.Concat(_divergences).Where(pin => pin.On(platform)).GroupBy(pin => pin.Program.ToUpperInvariant()).Where(g => g.Count() > 1),
        Is.Empty, $"a program pinned twice on {platform}");
  }
}
