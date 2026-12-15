using PowerBasic.Compiler.Backend.Mos6502;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Tests.Exec;
using static PowerBasic.Compiler.Backend.Mos6502.M6502Op;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The 6502 back end's code-size work, each piece against the bytes it must and must not remove:
/// the accumulator-load elimination in <see cref="Mos6502Assembler"/> (O0409) on hand-written
/// instruction streams, and the frame packing (O0408) and branch shaping (O0410) on compiled programs
/// that have to keep printing what they printed.
/// </summary>
[TestFixture]
public sealed class Mos6502CodeSizeTests {

  private static byte[] Assemble(Action<Mos6502Assembler> write) {
    var asm = new Mos6502Assembler();
    write(asm);
    return asm.Assemble(0x1000).Bytes;
  }

  private static readonly M6502Address CellA = M6502Address.Absolute(0x20);
  private static readonly M6502Address CellB = M6502Address.Absolute(0x21);

  [Test]
  public void Assemble_GivenTheSameImmediateTwice_ThenTheSecondLoadIsDropped() {
    var bytes = Assemble(asm => {
      asm.Immediate(Lda, 0);
      asm.Memory(Sta, CellA);
      asm.Immediate(Lda, 0);
      asm.Memory(Sta, CellB);
      asm.Immediate(Ldx, 0);                            // sets N and Z itself, so the dropped load's are unread
      asm.Emit(Rts);
    });
    Assert.That(bytes, Is.EqualTo(new byte[] { 0xA9, 0x00, 0x85, 0x20, 0x85, 0x21, 0xA2, 0x00, 0x60 }));
  }

  [Test]
  public void Assemble_GivenALoadOfTheCellJustStored_ThenTheLoadIsDropped() {
    var bytes = Assemble(asm => {
      asm.Memory(Sta, CellA);
      asm.Memory(Lda, CellA);
      asm.Memory(Sta, CellB);
      asm.Immediate(Ldx, 0);
      asm.Emit(Rts);
    });
    Assert.That(bytes, Is.EqualTo(new byte[] { 0x85, 0x20, 0x85, 0x21, 0xA2, 0x00, 0x60 }));
  }

  /// <summary>A routine may hand its flags back: the caller of one ending in a load reads them after RTS.</summary>
  [Test]
  public void Assemble_GivenAReturnAfterTheLoad_ThenTheLoadStays() {
    var bytes = Assemble(asm => {
      asm.Immediate(Lda, 0);
      asm.Memory(Sta, CellA);
      asm.Immediate(Lda, 0);
      asm.Emit(Rts);
    });
    Assert.That(bytes, Has.Length.EqualTo(7));
  }

  [Test]
  public void Assemble_GivenABranchReadingTheLoadsFlags_ThenTheLoadStays() {
    var bytes = Assemble(asm => {
      var skip = asm.NewLabel("skip");
      asm.Immediate(Lda, 0);
      asm.Memory(Sta, CellA);
      asm.Immediate(Lda, 0);
      asm.Branch(Beq, skip);
      asm.Bind(skip);
      asm.Emit(Rts);
    });
    Assert.That(bytes, Has.Length.EqualTo(9), "Z after STA is the first load's, but a branch may be reached otherwise too");
  }

  [Test]
  public void Assemble_GivenALabelBetween_ThenTheLoadStays() {
    var bytes = Assemble(asm => {
      var join = asm.NewLabel("join");
      asm.Immediate(Lda, 1);
      asm.Memory(Sta, CellA);
      asm.Bind(join);
      asm.Immediate(Lda, 1);
      asm.Memory(Sta, CellB);
      asm.Emit(Rts);
    });
    Assert.That(bytes, Has.Length.EqualTo(9), "control may arrive at a label with anything in A");
  }

  [Test]
  public void Assemble_GivenACellTheKernalUpdates_ThenItIsReadAgain() {
    var jiffy = M6502Address.Absolute(0xA2);
    var bytes = Assemble(asm => {
      asm.Memory(Lda, jiffy);
      asm.Memory(Sta, CellA);
      asm.Memory(Lda, jiffy);
      asm.Memory(Sta, CellB);
      asm.Emit(Rts);
    });
    Assert.That(bytes, Has.Length.EqualTo(9), "the interrupt moves the jiffy clock between two reads");
  }

  [Test]
  public void Assemble_GivenTheInstructionABitSkipSwallows_ThenWhatFollowsKnowsNothing() {
    var bytes = Assemble(asm => {
      var holds = asm.NewLabel("holds");
      asm.Immediate(Lda, 0);
      asm.Bytes([0x2C]);
      asm.Bind(holds);
      asm.Immediate(Lda, 1);
      asm.Memory(Sta, CellA);
      asm.Immediate(Lda, 1);
      asm.Memory(Sta, CellB);
      asm.Emit(Rts);
    });
    Assert.That(bytes, Has.Length.EqualTo(12), "past the swallowed LDA #1 A may still be 0");
  }

  /// <summary>Sixteen LONG temporaries computed one after another, each dead before the next: packed, they share a slot.</summary>
  [Test]
  public void Run_GivenManyShortLivedValues_ThenTheyStillComputeTheirOwnAnswers() {
    var lines = string.Concat(Enumerable.Range(1, 16).Select(i => $"t& = t& * 3 + INP({i}) + {i}\nPRINT t&;\n"));
    var output = FlatTargets.Run("6502", "t& = 1\n" + lines);
    var expected = new System.Text.StringBuilder();
    long t = 1;
    for (var i = 1; i <= 16; ++i) {
      t = (int)(t * 3 + i);
      expected.Append(t < 0 ? $"{t} " : $" {t} ");
    }
    Assert.That(output.Replace("\r", "").TrimEnd('\n'), Is.EqualTo(expected.ToString()));
  }

  /// <summary>Comparisons kept as values and branched on both ways: the falling-through and materialized forms agree with DOS.</summary>
  [Test]
  public void Run_GivenComparisonsAsValuesAndBranches_ThenEveryOutcomeIsRight() {
    const string source = """
      FOR i% = -2 TO 2
        a = (i% > 0): b = (i% = 0): c = (i% < 1)
        IF i% > 0 THEN PRINT "p"; ELSE PRINT "n";
        PRINT a; b; c
      NEXT
      """;
    Assert.That(FlatTargets.Run("6502", source).Replace("\r", ""), Is.EqualTo(FlatTargets.Run("x64", source).Replace("\r", "")));
  }

  private static Mos6502Assembler.Image Compile(IrModule module) {
    var image = Mos6502Compiler.TryCompile(module, 0x1000, 0xC000, out var reason);
    Assert.That(image, Is.Not.Null, reason);
    return image!;
  }

  private static int EntryOf(Mos6502Assembler.Image image) => image.Labels[new M6502Label(0)];

  private static byte RunMain(Mos6502Assembler.Image image) {
    var memory = new byte[0x10000];
    image.Bytes.CopyTo(memory, image.Origin);
    var result = Cpu6502.Call(memory, EntryOf(image));
    Assert.That(result.Returned, Is.True);
    return result.Memory[Mos6502ZeroPage.Ret.Offset];
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Compile_GivenIncomingValue_WhenPhiTakesIt_ThenOnlyDeadValuesShareTheCell(bool liveAfterEdge) {
    var module = new IrModule("phi");
    var main = module.AddFunction(new IrFunction("main", IrType.I8, []));
    var entry = main.CreateBlock("entry");
    var join = main.CreateBlock("join");
    var builder = new IrBuilder(entry);
    var incoming = builder.Xor(new IrConstantInt(IrType.I8, 7), new IrConstantInt(IrType.I8, 3));
    builder.Br(join);
    builder.Position(join);
    var phi = builder.Phi(IrType.I8);
    phi.AddIncoming(incoming, entry);
    builder.Ret(liveAfterEdge ? builder.Add(phi, incoming) : phi);

    var image = Compile(module);
    var frameBytes = image.End - image.UninitializedStart;
    if (liveAfterEdge)
      Assert.That(frameBytes, Is.GreaterThanOrEqualTo(2));
    else
      Assert.That(frameBytes, Is.EqualTo(1), "the phi and its dead incoming value need only one cell");
    Assert.That(RunMain(image), Is.EqualTo(liveAfterEdge ? 8 : 4));
  }

  [TestCase(false, 2)]
  [TestCase(true, 0)]
  [TestCase(true, 2)]
  [TestCase(true, 8)]
  public void Compile_GivenAdjacentByteProducer_ThenTheConsumerUsesAOrXWithoutSpilling(bool shift, int count) {
    var module = new IrModule("resident");
    var main = module.AddFunction(new IrFunction("main", IrType.I8, []));
    var builder = new IrBuilder(main.CreateBlock("entry"));
    var producer = builder.Xor(new IrConstantInt(IrType.I8, 1), new IrConstantInt(IrType.I8, count ^ 1));
    var result = shift
      ? builder.Shl(new IrConstantInt(IrType.I8, 8), producer)
      : builder.Add(producer, new IrConstantInt(IrType.I8, 8));
    builder.Ret(result);

    var image = Compile(module);
    var entry = EntryOf(image) - image.Origin;
    byte[] prefix = shift
      ? [0xA9, 1, 0x49, (byte)(count ^ 1), 0xAA]
      : [0xA9, 1, 0x49, (byte)(count ^ 1), 0x18, 0x69, 8];
    Assert.That(image.Bytes[entry..(entry + prefix.Length)], Is.EqualTo(prefix));
    Assert.That(RunMain(image), Is.EqualTo(shift ? (byte)(8 << count) : (byte)(count + 8)));
  }

  [Test]
  public void Compile_GivenAByteWithTwoUses_ThenItsFrameStoreStays() {
    var module = new IrModule("multiple");
    var main = module.AddFunction(new IrFunction("main", IrType.I8, []));
    var builder = new IrBuilder(main.CreateBlock("entry"));
    var producer = builder.Xor(new IrConstantInt(IrType.I8, 7), new IrConstantInt(IrType.I8, 3));
    builder.Ret(builder.Add(producer, producer));

    var image = Compile(module);
    var store = image.Bytes[EntryOf(image) - image.Origin + 4];
    Assert.That(store, Is.AnyOf(0x85, 0x8D), "the result must remain available as a memory operand");
    Assert.That(RunMain(image), Is.EqualTo(8));
  }

  [Test]
  public void Run_GivenLoopCarriedSwapAndByteArithmetic_ThenTheValuesSurvive() {
    const string source = """
      DIM a AS BYTE, b AS BYTE, t AS BYTE, n AS INTEGER
      a = INP(1) + 3: b = INP(2) + 8
      FOR n = 1 TO 5
        t = a: a = b: b = t
      NEXT
      PRINT a; b; (a XOR 3) + b
      """;
    Assert.That(FlatTargets.Run("6502", source).Replace("\r", ""),
      Is.EqualTo(FlatTargets.Run("x64", source).Replace("\r", "")));
  }
}
