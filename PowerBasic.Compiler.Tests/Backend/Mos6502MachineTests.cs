using PowerBasic.Compiler.Backend.Mos6502;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class Mos6502MachineTests {
  private string _work = null!;

  [SetUp]
  public void CreateWorkDirectory() => this._work = Directory.CreateTempSubdirectory("pbc-machines-").FullName;

  [TearDown]
  public void DeleteWorkDirectory() => Directory.Delete(this._work, recursive: true);

  [TestCase("vic20", ".PRG", 0x1201, 0x120D, 14, 0xFFD2)]
  [TestCase("apple2", ".BIN", 0x2000, 0x2000, 4, 0xFDF0)]
  [TestCase("atari8", ".XEX", 0x3000, 0x3000, 6, 0xE456)]
  public void Build_GivenTextAndArithmetic_ThenTheMachineContainerRunsIt(
      string platform, string extension, int load, int entry, int header, int outputAddress) {
    var path = Path.Combine(this._work, "PROG.BAS");
    File.WriteAllText(path, """
      DEFINT A-Z
      DECLARE FUNCTION fib(BYVAL n)
      k = INP(&H60)
      PRINT "Hello"; fib(k + 9) + 8
      END
      FUNCTION fib(BYVAL n)
        IF n < 2 THEN fib = n ELSE fib = fib(n - 1) + fib(n - 2)
      END FUNCTION
      """);
    var error = new StringWriter();
    Assert.That(Driver.Run(["--dialect", "pb36", "--platform", platform, path], TextWriter.Null, error),
      Is.Zero, error.ToString());
    var file = File.ReadAllBytes(Path.ChangeExtension(path, extension));
    var memory = new byte[65536];
    for (var i = 0; i < 256; ++i)
      memory[i] = (byte)(i ^ 0x55);
    var zeroPage = memory[..256];
    var end = file.Length;
    switch (platform) {
      case "vic20":
        Assert.That(file[..14], Is.EqualTo(new byte[] {
          0x01, 0x12, 0x0B, 0x12, 10, 0, 0x9E, 0x34, 0x36, 0x32, 0x31, 0, 0, 0,
        }));
        break;
      case "apple2":
        Assert.That(Word(file, 0), Is.EqualTo(load));
        Assert.That(Word(file, 2), Is.EqualTo(file.Length - header));
        break;
      case "atari8":
        end -= 6;
        Assert.That(Word(file, 0), Is.EqualTo(0xFFFF));
        Assert.That(Word(file, 2), Is.EqualTo(load));
        Assert.That(Word(file, 4), Is.EqualTo(load + end - header - 1));
        Assert.That(file[end..], Is.EqualTo(new byte[] { 0xE0, 2, 0xE1, 2, 0, 0x30 }));
        break;
    }
    file.AsSpan(header, end - header).CopyTo(memory.AsSpan(entry));
    var result = Cpu6502.Call(memory, entry, outputAddress: outputAddress);
    Assert.Multiple(() => {
      Assert.That(result.Returned, Is.True);
      Assert.That(result.StackPointer, Is.EqualTo(0xFF));
      Assert.That(result.Output, Is.EqualTo("Hello 42 \n"));
      Assert.That(memory[..256], Is.EqualTo(zeroPage));
    });
  }

  [TestCase("vic20")]
  [TestCase("apple2")]
  [TestCase("atari8")]
  public void Build_GivenOversizedData_ThenNoExecutableIsWritten(string platform) {
    var path = Path.Combine(this._work, "PROG.BAS");
    var output = Path.Combine(this._work, "output");
    // A read-only zero-filled array can disappear during optimization. DATA is live, initialized
    // storage: 160 records of 202 bytes (including each length prefix), larger than any target.
    var data = string.Concat(Enumerable.Range(0, 160).Select(i =>
      $"DATA \"{i:D3}{new string('x', 197)}\"\n"));
    File.WriteAllText(path, """
      FOR i% = 1 TO 160
        READ s$
        PRINT s$
      NEXT
      """ + "\n" + data);
    var error = new StringWriter();
    Assert.That(Driver.Run(["--dialect", "pb36", "--platform", platform, "-o", output, path],
      TextWriter.Null, error), Is.Not.Zero);
    Assert.That(error.ToString(), Does.Contain("the program needs"));
    Assert.That(File.Exists(output), Is.False);
  }

  [TestCase("vic20")]
  [TestCase("apple2")]
  [TestCase("atari8")]
  public void Compile_GivenOversizedUninitializedStorage_ThenTheRamLimitIsEnforced(string platform) {
    var machine = platform switch {
      "vic20" => Mos6502Machine.Vic20,
      "apple2" => Mos6502Machine.AppleII,
      _ => Mos6502Machine.Atari8,
    };
    var module = new IrModule("oversized-bss");
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    new IrBuilder(main.CreateBlock("entry")).Ret();
    // BSS occupies RAM even though none of its bytes are stored in the executable.
    module.AddGlobal(new IrGlobalVariable("buffer", IrType.I8) { Count = machine.MemoryTop - machine.CodeOrigin });

    var image = Mos6502Compiler.TryCompile(module, machine.CodeOrigin, machine.MemoryTop, machine, out var declined);
    Assert.Multiple(() => {
      Assert.That(image, Is.Null);
      Assert.That(declined, Does.Contain("the program needs memory up to"));
    });
  }

  [TestCase("apple2")]
  [TestCase("atari8")]
  public void Build_GivenDiskAccess_ThenUnsupportedServiceIsDiagnosed(string platform) {
    var path = Path.Combine(this._work, "PROG.BAS");
    File.WriteAllText(path, "OPEN \"TEST\" FOR OUTPUT AS #1\nPRINT #1, \"x\"\nCLOSE #1\n");
    var error = new StringWriter();
    Assert.That(Driver.Run(["--dialect", "pb36", "--platform", platform, path],
      TextWriter.Null, error), Is.Not.Zero);
    Assert.That(error.ToString(), Does.Contain("sys_"));
  }

  private static int Word(byte[] bytes, int offset) => bytes[offset] | (bytes[offset + 1] << 8);
}
