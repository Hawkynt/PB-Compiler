using System.Diagnostics;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Backend.X86Native;
using PowerBasic.Compiler.Emit.Elf;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class FlatX86RegisterAllocationTests {

  [TestCase(X86Machine.I386, 32)]
  [TestCase(X86Machine.Amd64, 32)]
  [TestCase(X86Machine.Amd64, 64)]
  public void Compile_GivenOverlappingIntegerValues_ThenArithmeticUsesRegisters(X86Machine machine, int bits) {
    var module = new IrModule("registers");
    var type = IrType.Integer(bits);
    var main = module.AddFunction(new IrFunction("main", type));
    var builder = new IrBuilder(main.CreateBlock("entry"));
    var a = builder.Add(new IrConstantInt(type, 10), new IrConstantInt(type, 20));
    var b = builder.Sub(new IrConstantInt(type, 70), new IrConstantInt(type, 12));
    builder.Ret(builder.Xor(a, b));

    var program = X86NativeCompiler.TryCompile(module, machine, out var declined);
    Assert.That(program, Is.Not.Null, declined);
    var asm = program!.Assembler;
    var entry = asm.Labels.Single(pair => asm.NameOf(pair.Key) == "main.entry").Value.Offset;
    var width = bits == 64 ? X86Width.Qword : X86Width.Dword;
    var expected = new X86Assembler(machine);
    expected.MovImmediate(width, X86Reg.Bx, 10);
    expected.AluImmediate(X86Alu.Add, width, X86Reg.Bx, 20);
    expected.MovImmediate(width, X86Reg.Si, 70);
    expected.AluImmediate(X86Alu.Sub, width, X86Reg.Si, 12);
    expected.Mov(width, X86Reg.Di, X86Reg.Bx);
    expected.Alu(X86Alu.Xor, width, X86Reg.Di, X86Reg.Si);
    Assert.That(asm.Text.Skip(entry).Take(expected.Text.Count), Is.EqualTo(expected.Text));
  }

  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Allocate_GivenFourOverlappingValues_ThenPressureSpillsAndExpiredRegistersAreReused(X86Machine machine) {
    var function = new IrFunction("pressure", IrType.I32);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var one = IrBuilder.ConstI32(1);
    var a = builder.Add(one, one);
    var b = builder.Add(one, one);
    var c = builder.Add(one, one);
    var d = builder.Add(one, one);
    var ab = builder.Add(a, b);
    var cd = builder.Add(c, d);
    builder.Ret(builder.Add(ab, cd));

    var allocation = Allocate(function, machine);
    Assert.Multiple(() => {
      Assert.That(allocation[a], Is.EqualTo(X86Reg.Bx));
      Assert.That(allocation[b], Is.EqualTo(X86Reg.Si));
      Assert.That(allocation[c], Is.EqualTo(X86Reg.Di));
      Assert.That(allocation.ContainsKey(d), Is.False);
      Assert.That(allocation.ContainsKey(ab), Is.False);
      Assert.That(allocation[cd], Is.EqualTo(X86Reg.Bx));
    });
  }

  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Allocate_GivenByteValuesAndCallBoundary_ThenOnlyLegalRegistersAreUsed(X86Machine machine) {
    var function = new IrFunction("bytes", IrType.I8);
    var callee = new IrFunction("barrier", IrType.Void);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var one = new IrConstantInt(IrType.I8, 1);
    var a = builder.Add(one, one);
    var b = builder.Add(one, one);
    var c = builder.Add(a, b);
    builder.Call(IrType.Void, callee);
    var d = builder.Add(c, one);
    builder.Ret(d);

    var allocation = Allocate(function, machine);
    Assert.Multiple(() => {
      Assert.That(allocation[a], Is.EqualTo(X86Reg.Bx));
      Assert.That(allocation.ContainsKey(b), Is.False);
      Assert.That(allocation.ContainsKey(c), Is.False);
      Assert.That(allocation[d], Is.EqualTo(X86Reg.Bx));
    });
    function.HasErrorHandler = true;
    Assert.That(Allocate(function, machine), Is.Empty);
  }

  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Allocate_GivenValueLiveAcrossBlockBoundary_ThenItRemainsInTheFrame(X86Machine machine) {
    var function = new IrFunction("edges", IrType.I32);
    var builder = new IrBuilder(function.CreateBlock("entry"));
    var next = function.CreateBlock("next");
    var one = IrBuilder.ConstI32(1);
    var a = builder.Add(one, one);
    builder.Br(next);
    builder.Position(next);
    var b = builder.Add(a, one);
    builder.Ret(b);

    var allocation = Allocate(function, machine);
    Assert.Multiple(() => {
      Assert.That(allocation.ContainsKey(a), Is.False);
      Assert.That(allocation[b], Is.EqualTo(X86Reg.Bx));
    });
  }

  private static IReadOnlyDictionary<IrInstruction, X86Reg> Allocate(IrFunction function, X86Machine machine) {
    var values = function.Blocks.SelectMany(block => block.Instructions)
      .Where(value => !value.Type.IsVoid && !value.HasNoUsers).ToArray();
    return FlatX86RegisterAllocator.Allocate(function, machine, ValueLiveRanges.Of(function, values));
  }

  [TestCase(X86Machine.I386)]
  [TestCase(X86Machine.Amd64)]
  public void Run_GivenNativeLoadsAndSpills_ThenExecutableReturnsTheExactResult(X86Machine machine) {
    Assume.That(OperatingSystem.IsLinux(), "the executables are Linux programs");
    var module = new IrModule("spill");
    var main = module.AddFunction(new IrFunction("main", IrType.Void));
    var exit = module.AddFunction(new IrFunction("sys_exit", IrType.Void, [new IrArgument(IrType.I32, 0)]));
    var builder = new IrBuilder(main.CreateBlock("entry"));
    var cell = builder.Alloca(IrType.I32);
    builder.Store(IrBuilder.ConstI32(10), cell);
    var a = builder.Load(IrType.I32, cell);
    builder.Store(IrBuilder.ConstI32(20), cell);
    var b = builder.Load(IrType.I32, cell);
    builder.Store(IrBuilder.ConstI32(7), cell);
    var c = builder.Load(IrType.I32, cell);
    builder.Store(IrBuilder.ConstI32(3), cell);
    var d = builder.Load(IrType.I32, cell);
    var ab = builder.Add(a, b);
    var cd = builder.Sub(c, d);
    var sum = builder.Add(ab, cd);
    builder.Call(IrType.Void, exit, sum);
    builder.Ret();

    var program = X86NativeCompiler.TryCompile(module, machine, out var declined);
    Assert.That(program, Is.Not.Null, declined);
    var work = Directory.CreateTempSubdirectory("pbc-register-spill-");
    try {
      var path = Path.Combine(work.FullName, "prog");
      File.WriteAllBytes(path, ElfWriter.Executable(program!));
      File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false })!;
      Assert.That(process.WaitForExit(TimeSpan.FromSeconds(10)), Is.True);
      Assert.That(process.ExitCode, Is.EqualTo(34));
    } finally {
      work.Delete(recursive: true);
    }
  }

  [TestCase("x86-32")]
  [TestCase("x64")]
  public void Run_GivenArithmeticAndCalls_ThenResultsSurviveRegisterPressure(string platform) {
    const string source = """
      FUNCTION Calc&(BYVAL a&, BYVAL b&, BYVAL c&, BYVAL d&)
        Calc& = (a& + b&) * (c& - d&) + (a& XOR c&) - (b& AND d&)
      END FUNCTION
      PRINT Calc&(10, 20, 7, 3)
      PRINT Calc&(1, 2, 8, 4)
      """;
    var result = FlatTargets.Run(platform, source).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    Assert.That(result, Is.EqualTo(new[] { "133", "21" }));
  }
}
