using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Runtime;

[TestFixture]
public sealed class O0239ArrayZeroFillTests {

  [TestCase("8086", true, false)]
  [TestCase("80386", false, false)]
  [TestCase("80386", true, true)]
  public void Emit_GivenArrayZeroFill_WhenTargetChanges_ThenBothKernelsAreGated(
    string cpu, bool optimize, bool expected) {
    foreach (var allocate in new[] { false, true }) {
      var (image, _, kernel) = Build(cpu, optimize, allocate, 67, 0);
      Assert.That(kernel.AsSpan().IndexOf(new byte[] { 0xF3, 0x66, 0xAB }) >= 0,
        Is.EqualTo(expected), allocate ? "rt_arr_alloc" : "rt_memset");
      Assert.That(Cpu8086.Run(image).ExitCode, Is.Zero);
    }
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(2)]
  [TestCase(3)]
  [TestCase(4)]
  [TestCase(5)]
  [TestCase(6)]
  [TestCase(7)]
  [TestCase(67)]
  public void Run_GivenDirtyStorage_WhenZeroFilled_ThenExactlyTheRequestedBytesChange(int size) {
    foreach (var allocate in new[] { false, true }) {
      var (image, offset, _) = Build("80386", true, allocate, size, 0);
      var (baseline, baselineOffset, _) = Build("80386", false, allocate, size, 0);
      var result = Cpu8086.Run(image);
      var oracle = Cpu8086.Run(baseline);
      Assert.Multiple(() => {
        Assert.That(result.ExitCode, Is.Zero, "runtime ABI");
        Assert.That(oracle.ExitCode, Is.Zero, "baseline ABI");
        for (var i = 0; i < size + 2; ++i) {
          var expected = i == 0 || i == size + 1 ? 0xA5 : 0;
          Assert.That(result.MemoryAt(0x0110, offset + i), Is.EqualTo(expected), $"byte {i}");
          Assert.That(result.MemoryAt(0x0110, offset + i),
            Is.EqualTo(oracle.MemoryAt(0x0110, baselineOffset + i)), $"baseline byte {i}");
        }
      });
    }
  }

  [Test]
  public void Run_GivenNonzeroMemset_WhenOptimized_ThenFillByteAndNeighboursSurvive() {
    var (image, offset, _) = Build("80386", true, false, 67, 0x5A);
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    for (var i = 0; i < 69; ++i)
      Assert.That(result.MemoryAt(0x0110, offset + i), Is.EqualTo(i is 0 or 68 ? 0xA5 : 0x5A));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenStaticEraseOrReallocatedArray_WhenCompiledFor386_ThenBothModesReadZeros(bool allocate) {
    var declaration = allocate ? "REDIM a%(1 TO 67)" : "DIM a%(1 TO 67)";
    var reallocate = allocate ? declaration : "";
    var source = $"""
      $CPU 80386
      {declaration}
      a%(1) = 11
      a%(34) = 22
      a%(67) = 33
      ERASE a%
      {reallocate}
      PRINT a%(1); a%(34); a%(67)
      END
      """;
    foreach (var optimize in new[] { false, true }) {
      var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
      var model = Binder.Bind(unit, Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
      Assert.That(Cpu8086.Run(image).Output, Is.EqualTo(" 0  0  0 \r\n"));
    }
  }

  // Seed the actual emitted runtime entries with dirty, deliberately unaligned storage.
  private static (byte[] Image, int Offset, byte[] Kernel) Build(
    string cpu, bool optimize, bool allocate, int size, byte fill) {
    var asm = new Assembler();
    var runtime = new DosRuntime { Target = RuntimeTarget.For(cpu), EnableTargetOptimizations = optimize };
    var buffer = asm.DefineLabel();
    var fail = asm.DefineLabel();
    asm.Mov(Reg.AX, Reg.CS);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.AX, Reg.SS);
    asm.Mov(Reg.ES, Reg.AX); // original ES differs from destination
    asm.Mov(Reg.AX, Reg.CS);
    asm.Cld();
    var dword = runtime.Target.Has32BitGeneralPurpose;
    if (allocate) {
      asm.Mov(Mem.Word(asm.Lbl("rt_arrseg")), Reg.AX);
      asm.Mov(Reg.AX, Imm.OffsetOf(buffer, 1));
      asm.Mov(Mem.Word(asm.Lbl("rt_arrtop")), Reg.AX);
      if (dword)
        asm.Mov(Reg.EAX, 0x12340000 | size);
      else
        asm.Mov(Reg.AX, size);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Call(asm.Lbl("rt_arr_alloc"));
      asm.Cmp(Reg.AX, Imm.OffsetOf(buffer, 1));
      asm.Jne(fail);
      if (dword) {
        asm.Mov(Reg.EDX, Reg.EAX);
        asm.Shr(Reg.EDX, 16);
        asm.Cmp(Reg.DX, 0x1234);
        asm.Jne(fail);
      }
    } else {
      asm.Mov(Reg.BX, Reg.DS);
      asm.Mov(Reg.DI, Imm.OffsetOf(buffer, 1));
      asm.Mov(Reg.CX, size);
      if (dword)
        asm.Mov(Reg.EAX, 0x12341200 | fill);
      else
        asm.Mov(Reg.AX, 0x1200 | fill);
      asm.Stc();
      asm.Call(asm.Lbl("rt_memset"));
      asm.Jnc(fail);
      if (dword) {
        asm.Mov(Reg.EDX, 0x12341200 | fill);
        asm.Cmp(Reg.EAX, Reg.EDX);
      } else
        asm.Cmp(Reg.AX, 0x1200 | fill);
      asm.Jne(fail);
      asm.Cmp(Reg.CX, 0);
      asm.Jne(fail);
      asm.Cmp(Reg.DI, Imm.OffsetOf(buffer, size + 1));
      asm.Jne(fail);
    }
    asm.Mov(Reg.AX, Reg.ES);
    asm.Mov(Reg.BX, Reg.SS);
    asm.Cmp(Reg.AX, Reg.BX);
    asm.Jne(fail);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    asm.MarkLabel(fail);
    asm.Mov(Reg.AX, 0x4C01);
    asm.Int(0x21);

    runtime.EmitProcedures(asm, section => section == (allocate ? "arrays" : "memory"));
    var start = (allocate ? runtime.ArrAlloc : runtime.MemSet).Position;
    var end = asm.Position;
    if (allocate) {
      runtime.EmitData(asm, section => section == "arr_data");
      asm.MarkLabel("rt_err_arr_big");
      asm.MarkLabel("rt_err_arr");
      asm.Jmp(fail);
    }
    asm.Align(2);
    asm.MarkLabel(buffer);
    asm.Db(Enumerable.Repeat((byte)0xA5, size + 2).ToArray());
    var code = asm.ToArray();
    var writer = new MzExeWriter(code);
    writer.SetStackAfterImage(256);
    return (writer.ToArray(), buffer.Position, code[start..end]);
  }
}
