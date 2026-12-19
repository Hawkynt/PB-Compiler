using System.Text;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// The headless probe of <see cref="DosBoxRunner"/> against stand-in emulators. An emulator that
/// printed for the whole probe used to be collected into one string, four candidates in a row, and
/// took the Linux test host down with "Out of memory." (#897).
/// </summary>
[TestFixture]
public sealed class DosBoxRunnerProbeTests {

  private static readonly (string Name, string? Value)[] _headless = [("DISPLAY", null)];

  private DirectoryInfo _work = null!;

  [SetUp]
  public void SetUp() => this._work = Directory.CreateTempSubdirectory("pbc-probe-");

  [TearDown]
  public void TearDown() => this._work.Delete(recursive: true);

  private string Emulator(string script) {
    Assume.That(OperatingSystem.IsWindows(), Is.False, "the stand-in emulators are shell scripts");
    var path = Path.Combine(this._work.FullName, "emulator");
    File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return path;
  }

  [Test]
  public void StartsCleanly_GivenAnEmulatorThatPrintsUntilKilled_ThenItHoldsNoneOfTheOutput() {
    var emulator = this.Emulator("exec yes 'ALSA lib seq_hw.c:540:(snd_seq_hw_open) open /dev/snd/seq failed' >&2");
    var baseline = GC.GetTotalMemory(forceFullCollection: true);
    var peak = baseline;
    using var probing = new CancellationTokenSource();
    var sampler = Task.Run(() => {
      while (!probing.IsCancellationRequested) {
        // live memory, not garbage: a fast emulator outruns the collector, and the chunks it leaves
        // behind are not what the probe keeps
        peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
        Thread.Sleep(20);
      }
    });

    var clean = DosBoxRunner.StartsCleanly(emulator, _headless, timeoutMs: 3000);
    probing.Cancel();
    sampler.Wait();

    Assert.That(clean, Is.True, "printing is not a refusal; outliving the probe counts as starting");
    Assert.That(peak - baseline, Is.LessThan(64L << 20), "the probe must not keep what the emulator printed");
  }

  [Test]
  public void StartsCleanly_GivenARefusalAfterMuchOutput_ThenItIsNotClean() {
    var emulator = this.Emulator("head -c 1000000 /dev/zero | tr '\\000' x\necho\necho 'Exit to error: Could not initialize video' >&2\nexec sleep 30");
    Assert.That(DosBoxRunner.StartsCleanly(emulator, _headless, timeoutMs: 3000), Is.False);
  }

  [Test]
  public void StartsCleanly_GivenAnEmulatorThatExitsQuietly_ThenItIsClean() {
    var emulator = this.Emulator("exit 0");
    Assert.That(DosBoxRunner.StartsCleanly(emulator, _headless, timeoutMs: 3000), Is.True);
  }

  [TestCase(0)]
  [TestCase(4094)]
  [TestCase(4096)]
  public void ScanForRefusal_GivenTheMarkerAtAnyOffset_ThenFindsIt(int offset) {
    var bytes = Encoding.ASCII.GetBytes(new string('x', offset) + "SDL: ABORT\n" + new string('y', 9000));
    Assert.That(DosBoxRunner.ScanForRefusal(new MemoryStream(bytes)).Result, Is.True);
  }

  [Test]
  public void ScanForRefusal_GivenNoMarker_ThenFindsNothing() {
    var bytes = Encoding.ASCII.GetBytes(new string('x', 10000) + "ABOR" + new string('T', 1));
    Assert.That(DosBoxRunner.ScanForRefusal(new MemoryStream(bytes[..^1])).Result, Is.False);
  }
}
