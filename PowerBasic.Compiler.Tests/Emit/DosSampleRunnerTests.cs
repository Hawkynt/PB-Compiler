using System.Buffers.Binary;
using System.Text;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Emit;

namespace PowerBasic.Compiler.Tests.Emit;

[TestFixture]
public sealed class DosSampleRunnerTests {

  [Test]
  public void Read_GivenBinarySamples_ThenMatchesTextAttribution() {
    var image = new LinkedImage([0x90, 0xC3], [], 0, [], new Dictionary<string, uint>()) {
      Fragments = [new("MAIN", "Work", 0, 0, 2, [])],
    };
    var hash = DosSampleCapture.Fingerprint(image);
    using var stream = Capture(hash, 0x1234, 2, [0, 1]);
    var binary = DosSampleCapture.Read(stream).Attribute(image);
    var text = DosSampleCapture.Read(new StringReader($"PBCSAMPLE1 {hash}\nBASE 1234\n1234 0000\n1234 0001\n"))
      .Attribute(image);
    Assert.That(binary.BlockCounts, Is.EqualTo(text.BlockCounts));
    Assert.That(binary.BlockCounts[new("Work", 0)], Is.EqualTo(2));
  }

  [TestCase(2, 1)]
  [TestCase(0, 1)]
  [TestCase(4097, 0)]
  public void Read_GivenInvalidBinaryLengthOrCount_ThenRejects(int declared, int actual) {
    using var stream = Capture(new string('0', 64), 0x1234, (ushort)declared, new ushort[actual]);
    Assert.Throws<InvalidDataException>(() => DosSampleCapture.Read(stream));
  }

  [Test]
  public void Compile_GivenRunnerRequest_ThenCreatesMarkerAndSeparateMzLauncher() {
    var dir = Path.Combine(Path.GetTempPath(), "pbc-runner-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try {
      var source = Path.Combine(dir, "HELLO.BAS");
      var map = Path.Combine(dir, "HELLO.SMP");
      var baseline = Path.Combine(dir, "HELLO.EXE");
      var runner = Path.Combine(dir, "SAMPLE.EXE");
      File.WriteAllText(source, "$COMPILE EXE\nEND 6\n");
      var stderr = new StringWriter();
      Assert.That(Driver.Run(["--dialect", "pb36", "--sample-map", map, "--sample-runner", runner,
        "-o", baseline, source], new StringWriter(), stderr), Is.Zero, stderr.ToString());
      var exe = File.ReadAllBytes(baseline);
      var launcher = File.ReadAllBytes(runner);
      var start = BinaryPrimitives.ReadUInt16LittleEndian(exe.AsSpan(8)) * 16;
      var marker = exe.AsSpan(start + 3, 32).ToArray();
      Assert.Multiple(() => {
        Assert.That(exe[start], Is.EqualTo(0xE9));
        Assert.That(marker, Is.Not.EqualTo(new byte[32]));
        Assert.That(launcher[..2], Is.EqualTo(new byte[] { 0x4D, 0x5A }));
        Assert.That(launcher.AsSpan().IndexOf(marker), Is.GreaterThanOrEqualTo(0));
        Assert.That(Encoding.ASCII.GetString(launcher), Does.Contain("HELLO.EXE"));
        Assert.That(Encoding.ASCII.GetString(launcher), Does.Contain("HELLO.SMP"));
      });
    } finally {
      Directory.Delete(dir, recursive: true);
    }
  }

  [Test]
  public void Compile_GivenRunnerWithoutMap_ThenRejects() {
    var stderr = new StringWriter();
    Assert.That(Driver.Run(["--sample-runner", "SAMPLE.EXE", "HELLO.BAS"], new StringWriter(), stderr),
      Is.EqualTo(1));
    Assert.That(stderr.ToString(), Does.Contain("--sample-runner"));
  }

  private static MemoryStream Capture(string hash, ushort segment, ushort count, ushort[] ips) {
    var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true)) {
      writer.Write("PBCSMP2\0"u8);
      writer.Write(Convert.FromHexString(hash));
      writer.Write(segment);
      writer.Write(count);
      foreach (var ip in ips)
        writer.Write(ip);
    }
    stream.Position = 0;
    return stream;
  }
}
