using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Asm;

/// <summary>
/// That an image built for an 8086 contains only instructions an 8086 has.
///
/// It did not. <c>Assembler.J(Condition, Label)</c> emitted <c>0F 8x</c> - the near conditional
/// jump, which is 80386 and later - for any target it could not already reach in a byte, and leaned
/// on <c>RunJumpRelaxation</c> to shrink it back to <c>7x</c>. Past 127 bytes the relaxation cannot,
/// and the 386 encoding survived into an image whose declared target is an 8086: twelve of them in
/// a PAINT program, eleven in a CIRCLE one. DOSBox emulates a 486 and runs them perfectly well,
/// which is why it went unnoticed; the in-repo interpreter also supports the later opcode.
///
/// The jump is now spelled the way an 8086 spells it - <c>J!cc over; JMP target; over:</c> - and
/// folded back to a single short jump wherever the target turns out to be reachable.
///
/// A raw image byte scan cannot distinguish an opcode from an immediate, displacement or data byte,
/// so runtime layout changes used to trigger spurious failures. The graphics checks therefore count
/// the actual relative-word conditional-branch fixups remaining after relaxation, the execution tests
/// count decoded near Jcc opcodes at instruction boundaries, and the assembler's long-branch encodings
/// are pinned separately for every condition (including unexecuted branches).
/// </summary>
[TestFixture]
public sealed class EightySixOnlyInstructionTests {

  /// <summary>
  /// Byte occurrences of the 80386 near conditional jump (0F 80..0F 8F) in an image. The 16-bit
  /// displacement of a near CALL (E8) or JMP (E9) is stepped over: its high byte is 0F whenever the
  /// target is 3840 to 4095 bytes ahead, and the next opcode then decides whether the pair looks like
  /// a 386 jump - so any change in runtime size could make one appear or vanish.
  /// </summary>
  private static int Near386JumpBytes(byte[] image) {
    var count = 0;
    for (var i = 0; i < image.Length - 1; ++i)
      if (image[i] is 0xE8 or 0xE9)
        i += 2;
      else if (image[i] == 0x0F && image[i + 1] is >= 0x80 and <= 0x8F)
        ++count;
    return count;
  }

  private static byte[] Compile(string source, bool optimize) => Compile(source, optimize, out _);

  private static byte[] Compile(string source, bool optimize, out int near386Jumps) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    near386Jumps = generator.Near386ConditionalJumpCount;
    return image;
  }

  [Test]
  public void Image_GivenAShortProgram_ThenExecutesNoNear386ConditionalJump() =>
    AssertNoNearConditionalJumps("PRINT \"x\"\nEND\n");

  /// <summary>
  /// The graphics runtime is where the long jumps live - its routines are long enough that some
  /// targets are simply out of a byte's reach. Count branches, not coincidental byte sequences.
  /// </summary>
  [TestCase("SCREEN 13\nPAINT (10, 10), 15, 4\nEND\n", TestName = "PAINT carries no 386 jump")]
  [TestCase("SCREEN 13\nLINE (5, 5)-(15, 15), 4, B\nPAINT (10, 10), 15, 4\nEND\n",
    TestName = "boxed PAINT carries no 386 jump")]
  [TestCase("SCREEN 13\nCIRCLE (40, 40), 10, 12\nEND\n", TestName = "CIRCLE carries no 386 jump")]
  [TestCase("SCREEN 13\nLINE (0, 0)-(100, 80), 4, BF\nEND\n", TestName = "LINE carries no 386 jump")]
  public void Image_GivenAGraphicsProgram_ThenNoNear386ConditionalJumpSurvives(string source) {
    _ = Compile(source, optimize: true, out var near386Jumps);
    Assert.That(near386Jumps, Is.Zero);
  }

  [TestCase("PRINT \"x\"\nEND\n", TestName = "PRINT executes no 386 jump")]
  [TestCase("SCREEN 13\nPAINT (10, 10), 15, 4\nEND\n", TestName = "PAINT executes no 386 jump")]
  [TestCase("SCREEN 13\nLINE (5, 5)-(15, 15), 4, B\nPAINT (10, 10), 15, 4\nEND\n",
    TestName = "boxed PAINT executes no 386 jump")]
  [TestCase("SCREEN 13\nCIRCLE (40, 40), 10, 12\nEND\n", TestName = "CIRCLE executes no 386 jump")]
  [TestCase("SCREEN 13\nLINE (0, 0)-(100, 80), 4, BF\nEND\n", TestName = "LINE executes no 386 jump")]
  public void Image_GivenAn8086Program_ThenExecutesNoNear386ConditionalJump(string source) =>
    AssertNoNearConditionalJumps(source);

  /// <summary>
  /// Both target gates and the instruction counter itself: the same taken long branch must
  /// execute successfully in either encoding, but only the 386 form increments the counter.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Assembler_GivenOutOfRangeConditionalBranch_ThenUsesTheTargetEncoding(bool allow386) {
    var asm = new PowerBasic.Compiler.Asm.Assembler { Allow386Jcc = allow386, EnableJumpRelaxation = true };
    var done = asm.DefineLabel();
    asm.Xor(PowerBasic.Compiler.Asm.Reg.AX, PowerBasic.Compiler.Asm.Reg.AX);
    var branch = asm.Position;
    asm.Jz(done);
    for (var i = 0; i < 200; ++i)
      asm.Nop();
    asm.MarkLabel(done);
    asm.Mov(PowerBasic.Compiler.Asm.Reg.AX, 0x4C00);
    asm.Int(0x21);
    var image = asm.ToArray();

    byte[] expected = allow386 ? [0x0F, 0x84, 0xC8, 0x00] : [0x75, 0x03, 0xE9, 0xC8, 0x00];
    Assert.That(image.AsSpan(branch, expected.Length).ToArray(), Is.EqualTo(expected));
    var cpu = Cpu8086.Run(image);
    Assert.That(cpu.ExitCode, Is.Zero);
    Assert.That(cpu.Near386ConditionalJumps, Is.EqualTo(allow386 ? 1 : 0));
  }

  private static void AssertNoNearConditionalJumps(string source) {
    var run = Cpu8086.Run(Compile(source, optimize: true));
    Assert.Multiple(() => {
      Assert.That(run.ExitCode, Is.Zero);
      Assert.That(run.Near386ConditionalJumps, Is.Zero);
    });
  }

  private static IEnumerable<Condition> Conditions => Enum.GetValues<Condition>().Distinct();

  [TestCaseSource(nameof(Conditions))]
  public void Assembler_GivenAn8086LongConditionalBranch_ThenUsesInvertedShortAndNearUnconditionalJump(
      Condition condition) {
    var asm = new Assembler { EnableJumpRelaxation = true };
    var target = asm.DefineLabel();
    asm.J(condition, target);
    for (var i = 0; i < 200; ++i)
      asm.Nop();
    asm.MarkLabel(target);
    asm.Ret();
    Assert.That(asm.ToArray()[..5], Is.EqualTo(new byte[] {
      (byte)(0x70 | ((int)condition ^ 1)), 0x03, 0xE9, 0xC8, 0x00,
    }));
  }

  [TestCase(false, 0)]
  [TestCase(true, 1)]
  public void Emulator_GivenOpcodeLikeImmediateAndConditionalBranch_ThenCountsOnlyRealNearJumps(
      bool allow386, int expected) {
    var asm = new Assembler { Allow386Jcc = allow386 };
    var done = asm.DefineLabel();
    asm.Mov(Reg.AX, 0x800F); // encodes B8 0F 80, but is not a conditional jump
    asm.J(Condition.Equal, done);
    asm.Nop();
    asm.MarkLabel(done);
    asm.Mov(Reg.AX, 0x4C00);
    asm.Int(0x21);
    var run = Cpu8086.Run(asm.ToArray());
    Assert.That(run.ExitCode, Is.Zero);
    Assert.That(run.Near386ConditionalJumps, Is.EqualTo(expected));
  }

  /// <summary>
  /// A 386 target keeps the compact encoding: the pair costs a byte, and there is no reason to pay
  /// it on a processor that has the instruction.
  /// </summary>
  [Test]
  public void Assembler_GivenA386Target_ThenTheNearFormIsStillAvailable() {
    var asm = new PowerBasic.Compiler.Asm.Assembler { Allow386Jcc = true };
    var done = asm.DefineLabel();
    asm.J(PowerBasic.Compiler.Asm.Condition.Equal, done);
    asm.Nop();
    asm.MarkLabel(done);
    Assert.That(asm.ToArray()[0], Is.EqualTo(0x0F));
    Assert.That(asm.Near386ConditionalJumpCount, Is.EqualTo(1));
  }

  [Test]
  public void Assembler_GivenOpcodeBytesInData_ThenTheyAreNotConditionalBranches() {
    var asm = new PowerBasic.Compiler.Asm.Assembler();
    asm.Db((byte)0x0F, (byte)0x84);
    Assert.That(Near386JumpBytes(asm.ToArray()), Is.EqualTo(1));
    Assert.That(asm.Near386ConditionalJumpCount, Is.Zero);
  }

  /// <summary>
  /// Occurrences of the 80387 transcendentals FSIN (D9 FE) and FCOS (D9 FF). An 8087 has FPTAN and
  /// FPATAN and no sine or cosine of its own; those arrived with the 387.
  /// </summary>
  /// <summary>Whether <paramref name="bytes"/> appear consecutively anywhere in the image.</summary>
  private static bool HasSequence(byte[] image, params byte[] bytes) {
    for (var i = 0; i + bytes.Length <= image.Length; ++i) {
      var hit = true;
      for (var j = 0; j < bytes.Length; ++j)
        if (image[i + j] != bytes[j]) { hit = false; break; }
      if (hit)
        return true;
    }
    return false;
  }

  private static int Fsincos(byte[] image) {
    var count = 0;
    for (var i = 0; i < image.Length - 1; ++i)
      if (image[i] == 0xD9 && image[i + 1] is 0xFE or 0xFF)
        ++count;
    return count;
  }

  /// <summary>
  /// SIN and COS emit the 387's FSIN and FCOS with no CPU gate, so a program using either needs a
  /// 387 whatever its declared target. This is the same shape as the conditional-jump problem above
  /// and larger: that one only bit past 127 bytes, and this one bites every call.
  ///
  /// It is NOT caught by running the program - the interpreter implements both, so the tests pass
  /// and the image is still wrong for the processor it names. A byte scan is the only thing that
  /// sees it, which is why it is measured here rather than left to a runtime failure that will not
  /// come.
  ///
  /// FIXED for SIN and COS. Below a 386 they now call rt_trig, a shared routine built from
  /// instructions an 8087 has; a 386 keeps FSIN/FCOS, which it has and which are smaller and faster.
  /// The oracle agrees with the shape: genuine PBC 3.5 compiling all three emits zero FSIN, zero
  /// FCOS and exactly ONE FPTAN.
  ///
  /// What follows is the record of why it was not the swap it looked like.
  /// Genuine PBC 3.5 compiling <c>SIN(1.0)</c>, <c>COS(1.0)</c> and <c>TAN(1.0)</c> in one program
  /// emits ZERO FSIN and ZERO FCOS, and exactly ONE FPTAN - with FPATAN, FPREM, F2XM1, FSCALE and
  /// FYL2X alongside it. One FPTAN for all three means a single shared routine that reduces the
  /// argument and derives sine and cosine from the tangent, which is what an 8087 leaves you: its
  /// FPTAN is defined only for 0 &lt;= x &lt;= pi/4, unlike the 387's.
  ///
  /// So the fix is not "swap FSIN for FPTAN" - it is that routine. Reduce by pi/2 with FPREM (whose
  /// condition codes carry the low quotient bits, which is what they are for), fold the remainder
  /// into [0, pi/4] by taking pi/2 - r and swapping the two results, then FPTAN gives Y and X whose
  /// hypotenuse yields sin = Y/h and cos = X/h together; the quadrant picks the signs, and sine
  /// alone carries the argument's sign.
  ///
  /// TAN WAS NOT THE COUNTER-EXAMPLE IT WAS TAKEN FOR, and is now fixed alongside them. This fixture
  /// used to say TAN "uses FPTAN, which the 8087 has, and needs nothing" - true of the opcode, false
  /// of the usage. The two generations disagree about what FPTAN leaves behind:
  ///
  ///   8087/287  replaces ST with Y and pushes X - the tangent is Y/X, and the argument must
  ///             already lie in [0, pi/4]
  ///   387+      replaces ST with the tangent itself and pushes a 1.0, for any |x| &lt; 2^63
  ///
  /// This compiler emitted <c>FPTAN; FSTP ST(0)</c> - discard what was pushed, keep what is under it -
  /// which is the 387 reading. On a real 8087 that keeps Y, not the tangent. TAN therefore needed the
  /// same range reduction and the same Y/X divide as SIN and COS, and it escaped the scan above only
  /// because that scan looks for FSIN and FCOS. Below a 386 it now calls the same routine, entering
  /// at rt_tan; a 386 keeps the two-instruction form, which is correct on the processor it names.
  ///
  /// It IS verifiable, though an earlier reading here said otherwise. Cpu8086 answers FPTAN with the
  /// tangent and a pushed 1.0 - the 387 form - but that makes X equal to 1, so Y/X equals Y equals
  /// the tangent. Code written the 8087 way, dividing Y by X, is therefore correct on the hardware
  /// it targets AND on the emulator. Only the domain restriction is unmodelled, and the reduction
  /// that satisfies it is ordinary arithmetic the interpreter does model.
  ///
  /// One real gap did have to be closed first: Cpu8086's FPREM cleared C2 and never set C0/C1/C3,
  /// the quotient bits a range reduction reads the quadrant from, so the first version of the
  /// routine read whatever the previous FSTSW had left. TAN still reads FPTAN the 387 way and is
  /// pinned below as such.
  /// </summary>
  [Test]
  public void Image_GivenSinOrCos_ThenTheThreeEightySevenFormIsStillWhatIsEmitted() {
    Assert.Multiple(() => {
      Assert.That(Fsincos(Compile("PRINT SIN(1.0)\nEND\n", optimize: true)), Is.Zero,
        "an 8086 target calls the FPTAN routine instead of FSIN");
      Assert.That(Fsincos(Compile("PRINT COS(1.0)\nEND\n", optimize: true)), Is.Zero,
        "an 8086 target calls the FPTAN routine instead of FCOS");
      // A 386 keeps the single instruction: it has it, and it is smaller and faster than the routine.
      Assert.That(Fsincos(Compile("$CPU 80386\nPRINT SIN(1.0)\nEND\n", optimize: true)), Is.EqualTo(1), "SIN uses FSIN on a 386");
      Assert.That(Fsincos(Compile("$CPU 80386\nPRINT COS(1.0)\nEND\n", optimize: true)), Is.EqualTo(1), "COS uses FCOS on a 386");
      Assert.That(Fsincos(Compile("PRINT TAN(1.0)\nEND\n", optimize: true)), Is.Zero, "TAN emits no FSIN/FCOS");
      // FPTAN (D9 F2) immediately followed by FSTP ST(0) (DD D8) discards the pushed value and keeps
      // what is under it, which is the tangent only on a 387; an 8087 leaves X on top and Y beneath,
      // so the same two instructions keep Y. That pair is the 387 reading, and an 8086 target no
      // longer contains it - the routine divides Y by X instead.
      Assert.That(HasSequence(Compile("PRINT TAN(1.0)\nEND\n", optimize: true), 0xD9, 0xF2, 0xDD, 0xD8),
        Is.False, "an 8086 target reads FPTAN as an 8087 leaves it: the ratio Y/X");
      Assert.That(HasSequence(Compile("$CPU 80386\nPRINT TAN(1.0)\nEND\n", optimize: true), 0xD9, 0xF2, 0xDD, 0xD8),
        Is.True, "a 386 keeps the two-instruction form, which is what its FPTAN means");
      Assert.That(Fsincos(Compile("PRINT 1.0\nEND\n", optimize: true)), Is.Zero);
    });
  }
}
