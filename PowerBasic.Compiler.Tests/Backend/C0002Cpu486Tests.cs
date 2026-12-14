using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class C0002Cpu486Tests {
  [TestCase(86, true, true, false)]
  [TestCase(386, true, true, false)]
  [TestCase(486, false, false, false)]
  [TestCase(486, true, true, true)]
  [TestCase(486, true, false, true)]
  [TestCase(586, true, true, true)]
  public void Select_GivenByteReversal_ThenOnlyOptimized486AndLaterUseBswap(
      int cpu, bool optimize, bool speed, bool expected) {
    var fn = ByteReversal();
    var machine = InstructionSelector.TrySelect(fn,
      new SelectionTarget(CpuLevel: cpu, Optimize: optimize, OptimizeSpeed: speed));
    Assert.That(machine, Is.Not.Null);
    var swaps = machine!.AllInstructions.Where(i => i.Opcode.ToString() == "Bswap").ToArray();
    Assert.That(swaps, Has.Length.EqualTo(expected ? 1 : 0));
    if (expected) {
      Assert.That(swaps[0].Effect.WritesFlags, Is.False);
      Assert.That(swaps[0].Effect.ReadsFlags, Is.False);
    }
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Select_GivenIncompleteOrSharedPermutation_ThenRetainsOrdinaryOperations(bool incomplete, bool shared) {
    var machine = InstructionSelector.TrySelect(ByteReversal(incomplete, shared),
      new SelectionTarget(CpuLevel: 486, Optimize: true, OptimizeSpeed: true));
    Assert.That(machine, Is.Not.Null);
    Assert.That(machine!.AllInstructions.Select(i => i.Opcode.ToString()), Does.Not.Contain("Bswap"));
  }

  private static IrFunction ByteReversal(bool incomplete = false, bool shared = false) {
    var value = new IrArgument(IrType.I32, 0);
    var fn = new IrFunction("Reverse", IrType.I32, [value]);
    var entry = fn.CreateBlock("entry");
    IrValue result = new IrConstantInt(IrType.I32, 0);
    IrBinary? first = null;
    for (var index = 0; index < (incomplete ? 3 : 4); ++index) {
      var masked = entry.Append(new IrBinary(IrBinaryOp.And, value,
        new IrConstantInt(IrType.I32, unchecked((int)(0xFFu << (index * 8))))));
      first ??= masked;
      var delta = 24 - 16 * index;
      var shifted = entry.Append(new IrBinary(delta > 0 ? IrBinaryOp.Shl : IrBinaryOp.LShr,
        masked, new IrConstantInt(IrType.I32, Math.Abs(delta))));
      result = index == 0 ? shifted : entry.Append(new IrBinary(IrBinaryOp.Or, result, shifted));
    }
    if (shared)
      result = entry.Append(new IrBinary(IrBinaryOp.Add, result, first!));
    entry.Append(new IrRet(result));
    return fn;
  }

  [TestCase("8086", false)]
  [TestCase("80386", true)]
  [TestCase("80486", false)]
  [TestCase("80486", true)]
  [TestCase("80586", true)]
  public void Execute_GivenNonconstantEndianConversion_ThenBytesAndBinaryRecordsAreUnchanged(
      string cpu, bool optimize) {
    var source = $$"""
      $CPU {{cpu}}
      $OPTIMIZE SPEED
      DECLARE FUNCTION Reverse&(BYVAL v&)
      PRINT HEX$(Reverse&(&H11223344))
      PRINT HEX$(Reverse&(&H80000001))
      PRINT HEX$(Reverse&(-1))
      PRINT HEX$(Reverse&(0))
      s$ = MKL$(&H11223344)
      PRINT ASC(s$, 1); ASC(s$, 4); CVL(s$)
      END
      FUNCTION Reverse&(BYVAL v&) NOINLINE
        a& = v& AND &HFF&
        SHIFT LEFT a&, 24
        b& = v& AND &HFF00&
        SHIFT LEFT b&, 8
        c& = v& AND &HFF0000&
        SHIFT RIGHT c&, 8
        d& = v& AND &HFF000000&
        SHIFT RIGHT d&, 24
        Reverse& = a& OR b& OR c& OR d&
      END FUNCTION
      """;
    var (image, generator) = Compile(source, optimize);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var lines = Cpu8086.Run(image).Output.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()).ToArray();
    Assert.That(lines, Is.EqualTo(new[] { "44332211", "1000080", "FFFFFFFF", "0", "68  17  287454020" }));
  }

  [TestCase("XADD AL, CL", "0FC0C8")]
  [TestCase("XADD AX, CX", "0FC1C8")]
  [TestCase("XADD EAX, ECX", "660FC1C8")]
  [TestCase("XADD ES:[BX], DX", "260FC117")]
  [TestCase("CMPXCHG BL, CL", "0FB0CB")]
  [TestCase("CMPXCHG BX, CX", "0FB1CB")]
  [TestCase("CMPXCHG EBX, ECX", "660FB1CB")]
  [TestCase("CMPXCHG ES:[BX], DX", "260FB117")]
  public void Assemble_GivenExchangeInstruction_ThenMatchesIntelEncoding(string instruction, string hex) {
    var assembler = new Assembler();
    Assert.That(new TextAssembler(assembler).TryParse(instruction, null, out var error), Is.True, error);
    Assert.That(assembler.ToArray(), Is.EqualTo(Convert.FromHexString(hex)));
  }

  [TestCase("XADD AX, BL")]
  [TestCase("XADD AX, 1")]
  [TestCase("CMPXCHG AX, [BX]")]
  [TestCase("CMPXCHG AX, ECX")]
  public void Assemble_GivenInvalidExchangeOperands_ThenNoBytesAreEmitted(string instruction) {
    var assembler = new Assembler();
    Assert.That(new TextAssembler(assembler).TryParse(instruction, null, out _), Is.False);
    Assert.That(assembler.Position, Is.Zero);
  }

  [TestCase("XADD AX, CX")]
  [TestCase("CMPXCHG BX, CX")]
  public void Emit_GivenExchangeInstruction_ThenCpuFloorIsEnforced(string instruction) {
    foreach (var optimize in new[] { false, true }) {
      var (oldImage, oldGenerator) = Compile($"$CPU 80386\n! {instruction}\nEND", optimize);
      Assert.That(oldImage, Is.Empty);
      Assert.That(oldGenerator.Errors.Select(error => error.Message), Has.Some.Contains("80486"));
      var (newImage, newGenerator) = Compile($"$CPU 80486\n! {instruction}\nEND", optimize);
      Assert.That(newGenerator.Errors, Is.Empty, string.Join("; ", newGenerator.Errors));
      Assert.That(newImage, Is.Not.Empty);
    }
  }

  [Test]
  public void Analyze_GivenCmpxchg_ThenTheAccumulatorAndDestinationAreConditionalDefinitions() {
    var effect = TextAssembler.Analyze("CMPXCHG BX, CX", null);
    Assert.Multiple(() => {
      Assert.That(effect.IsOpaque, Is.False);
      Assert.That(effect.Reads, Is.EquivalentTo(new[] { Reg.AX, Reg.BX, Reg.CX }));
      Assert.That(effect.Defines, Is.EquivalentTo(new[] { Reg.AX, Reg.BX }));
      Assert.That(effect.Kills, Is.Empty);
      Assert.That(effect.ReadsFlags, Is.False);
      Assert.That(effect.WritesFlags, Is.True);
    });
  }

  [Test]
  public void Analyze_GivenXadd_ThenBothOperandsAreReadAndWritten() {
    var effect = TextAssembler.Analyze("XADD AL, CL", null);
    Assert.Multiple(() => {
      Assert.That(effect.IsOpaque, Is.False);
      Assert.That(effect.Reads, Is.EquivalentTo(new[] { Reg.AL, Reg.CL }));
      Assert.That(effect.Defines, Is.EquivalentTo(new[] { Reg.AL, Reg.CL }));
      Assert.That(effect.Kills, Is.EquivalentTo(new[] { Reg.AL, Reg.CL }));
      Assert.That(effect.ReadsFlags, Is.False);
      Assert.That(effect.WritesFlags, Is.True);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenExchangeInstructions_ThenOperandsAndFlagsMatchTheArchitecture(bool optimize) {
    const string source = """
      $CPU 80486
      DIM sum&, equal%, unequal%, cell&, accumulator&, carry%
      cell& = -1
      ! MOV EAX, 1
      ! XADD cell&, EAX
      ! MOV sum&, EAX
      ! PUSHF
      ! POP carry%
      PRINT cell&; sum&
      IF (carry% AND 1) <> 0 THEN PRINT "CARRY"
      ! MOV EAX, 0
      ! MOV ECX, 123456
      ! CMPXCHG cell&, ECX
      ! PUSHF
      ! POP equal%
      ! MOV EAX, 1
      ! MOV ECX, 42
      ! CMPXCHG cell&, ECX
      ! MOV accumulator&, EAX
      ! PUSHF
      ! POP unequal%
      PRINT cell&; accumulator&
      IF (equal% AND 64) <> 0 AND (unequal% AND 64) = 0 THEN PRINT "ZF"
      END
      """;
    var (image, generator) = Compile(source, optimize);
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var lines = Cpu8086.Run(image).Output.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()).ToArray();
    Assert.That(lines, Is.EqualTo(new[] { "0 -1", "CARRY", "123456  123456", "ZF" }));
  }

  private static (byte[] Image, CodeGenerator Generator) Compile(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "C0002.BAS", Dialect.Pb36),
      "C0002.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    return (generator.EmitExecutable(), generator);
  }
}
