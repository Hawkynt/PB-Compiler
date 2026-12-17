using System.Diagnostics;
using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Emit.Elf;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class InstructionTlbPlacementTests {
  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Compile_GivenSeparatedLoop_WhenPlacementEnabled_ThenLoopOccupiesOnePage(X86Machine machine) {
    var module = BuildLoop(2000);
    var baseline = X86NativeCompiler.TryCompile(module, machine, out var declined);
    Assert.That(baseline, Is.Not.Null, declined);
    var candidate = X86NativeCompiler.TryCompile(module, machine, ElfWriter.ExecutableTextOffset(machine), out declined);
    Assert.That(candidate, Is.Not.Null, declined);

    int Page(X86NativeCompiler.Program program, string name)
      => (ElfWriter.ExecutableTextOffset(machine) + program.Assembler.Labels.Single(pair =>
        program.Assembler.NameOf(pair.Key) == name).Value.Offset) / 4096;

    Assert.Multiple(() => {
      Assert.That(Page(baseline!, "main.header"), Is.Not.EqualTo(Page(baseline!, "main.body")));
      Assert.That(Page(candidate!, "main.header"), Is.EqualTo(Page(candidate!, "main.body")));
      Assert.That(module.FindFunction("main")!.Blocks.Select(block => block.Label),
        Is.EqualTo(new[] { "entry", "header", "exit", "body" }), "emission must not mutate IR");
    });
  }

  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Run_GivenReorderedLoop_ThenBothLayoutsPrintIdenticalBytes(X86Machine machine) {
    if (!OperatingSystem.IsLinux()) {
      Assert.Ignore("native executables require Linux");
      return;
    }
    var module = BuildLoop(2000);
    var baseline = X86NativeCompiler.TryCompile(module, machine, out var declined);
    Assert.That(baseline, Is.Not.Null, declined);
    var candidate = X86NativeCompiler.TryCompile(module, machine, ElfWriter.ExecutableTextOffset(machine), out declined);
    Assert.That(candidate, Is.Not.Null, declined);
    var work = Directory.CreateTempSubdirectory("pbc-itlb-");
    try {
      foreach (var program in new[] { baseline!, candidate! }) {
        var path = Path.Combine(work.FullName, "prog");
        File.WriteAllBytes(path, ElfWriter.Executable(program));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var process = Process.Start(new ProcessStartInfo(path) {
          UseShellExecute = false, RedirectStandardOutput = true,
        })!;
        if (!process.WaitForExit(TimeSpan.FromSeconds(10))) {
          process.Kill();
          Assert.Fail("native loop did not terminate");
        }
        Assert.That(process.ExitCode, Is.Zero);
        Assert.That(process.StandardOutput.ReadToEnd(), Is.EqualTo("B"));
      }
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Compile_GivenNoBenefitOrOpaqueFunction_ThenBytesStayIdentical(bool opaque) {
    var module = BuildLoop(opaque ? 2000 : 1);
    module.FindFunction("main")!.HasErrorHandler = opaque;
    var baseline = X86NativeCompiler.TryCompile(module, X86Machine.Amd64, out var declined);
    Assert.That(baseline, Is.Not.Null, declined);
    var candidate = X86NativeCompiler.TryCompile(module, X86Machine.Amd64,
      ElfWriter.ExecutableTextOffset(X86Machine.Amd64), out declined);
    Assert.That(candidate, Is.Not.Null, declined);
    Assert.That(ElfWriter.Executable(candidate!), Is.EqualTo(ElfWriter.Executable(baseline!)));
  }

  [Test]
  public void CountPages_GivenSharedAndCrossingRanges_ThenCountsDistinctPagesOnly() {
    Assert.Multiple(() => {
      Assert.That(InstructionTlbPlacement.CountPages([(0, 4096), (4095, 4096), (4096, 4096)], 0, 4096),
        Is.EqualTo(1));
      Assert.That(InstructionTlbPlacement.CountPages([(0, 4096), (4095, 4097), (8192, 8193)], 0, 4096),
        Is.EqualTo(3));
      Assert.That(InstructionTlbPlacement.CountPages([(3967, 3969)], 128, 4096), Is.EqualTo(2));
      Assert.That(InstructionTlbPlacement.CountPages([], 128, 4096), Is.Zero);
    });
  }

  private static IrModule BuildLoop(int stores) {
    var module = new IrModule("placement");
    var function = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var exit = function.CreateBlock("exit");
    var body = function.CreateBlock("body");
    var write = module.AddFunction(new IrFunction("sys_write", IrType.I32, [
      new(IrType.I32, 0, "fd"), new(IrType.Ptr, 1, "buffer"), new(IrType.I32, 2, "length"),
    ]));
    var cell = entry.Append(new IrAlloca(IrType.I32));
    var padding = entry.Append(new IrAlloca(IrType.I32));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 'A'), cell));
    entry.Append(new IrBr(header));
    var value = header.Append(new IrLoad(IrType.I32, cell));
    var condition = header.Append(new IrCmp(IrCmpPred.Eq, value, new IrConstantInt(IrType.I32, 'A')));
    header.Append(new IrCondBr(condition, body, exit));
    for (var index = 0; index < stores; ++index)
      exit.Append(new IrStore(new IrConstantInt(IrType.I32, index), padding));
    exit.Append(new IrCall(IrType.I32, write, [new IrConstantInt(IrType.I32, 1), cell, new IrConstantInt(IrType.I32, 1)]));
    exit.Append(new IrRet());
    body.Append(new IrStore(new IrConstantInt(IrType.I32, 'B'), cell));
    body.Append(new IrBr(header));
    return module;
  }
}
