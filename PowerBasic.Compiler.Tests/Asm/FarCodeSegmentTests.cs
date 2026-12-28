using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.Tests.Asm;

/// <summary>
/// A $SEGMENT's code is assembled on its own (#891): its labels are offsets in its own segment,
/// it shares the main segment's named labels (the data and the runtime live there, in DGROUP), and
/// whatever it keeps in the code stream it reads through CS, for DS stays on DGROUP.
/// </summary>
[TestFixture]
public sealed class FarCodeSegmentTests {

  [Test]
  public void FarSegment_GivenANamedLabel_ThenItIsTheMainSegmentsLabel() {
    var main = new Assembler();
    var far = Assembler.ForFarSegment(main);

    Assert.That(far.Lbl("rt_cell"), Is.SameAs(main.Lbl("rt_cell")));
    Assert.That(far.IsFarSegment, Is.True);
    Assert.That(main.IsFarSegment, Is.False);
  }

  [Test]
  public void FarSegment_GivenAReferenceToMainSegmentData_ThenItTakesTheDataOffset() {
    var main = new Assembler();
    main.Db(new byte[0x40]);
    var cell = main.MarkLabel("rt_cell");
    main.Dw(0);
    var far = Assembler.ForFarSegment(main);
    far.Mov(Reg.AX, Mem.Word(far.Lbl("rt_cell")));
    far.Retf();

    main.ToArray();
    Assert.That(far.ToArray(), Is.EqualTo(new byte[] { 0x8B, 0x06, 0x40, 0x00, 0xCB }));
    Assert.That(cell.Position, Is.EqualTo(0x40));
  }

  /// <summary>
  /// Relaxing a far segment's jumps slides only that segment's labels. The named labels it shares
  /// are the main segment's offsets, and a sweep that cuts several jumps at once (the batch path of
  /// jump relaxation, #972) moved them too: the runtime and data cells the far code reaches through
  /// them were then read at the wrong offsets, and a far return landed in main.
  /// </summary>
  [Test]
  public void FarSegment_GivenSeveralJumpsToRelax_ThenTheMainSegmentsLabelsStayPut() {
    var main = new Assembler();
    main.Db(new byte[0x40]);
    var cell = main.MarkLabel("rt_cell");
    main.Dw(0);
    main.ToArray();

    var far = Assembler.ForFarSegment(main);
    far.EnableJumpRelaxation = true;
    var first = far.DefineLabel();
    var second = far.DefineLabel();
    far.Jmp(first);
    far.Nop();
    far.MarkLabel(first);
    far.Jmp(second);
    far.Nop();
    far.MarkLabel(second);
    far.Mov(Reg.AX, Mem.Word(far.Lbl("rt_cell")));
    far.Retf();

    var image = far.ToArray();
    Assert.That(image[..2], Is.EqualTo(new byte[] { 0xEB, 0x01 }), "the first jump relaxed");
    Assert.That(image[3..5], Is.EqualTo(new byte[] { 0xEB, 0x01 }), "the second jump relaxed in the same sweep");
    Assert.That(cell.Position, Is.EqualTo(0x40), "a main-segment label does not slide with the far segment's cuts");
    Assert.That(image[6..10], Is.EqualTo(new byte[] { 0x8B, 0x06, 0x40, 0x00 }));
  }

  [Test]
  public void FarSegment_GivenADenseJumpTable_ThenItReadsTheTableThroughCs() {
    var far = Assembler.ForFarSegment(new Assembler());
    far.EnableJumpTableCompression = true;
    var target = far.DefineLabel();
    far.EmitDenseJumpTable([target, target], [0, 1, 0]);
    far.MarkLabel(target);
    far.Retf();

    var image = far.ToArray();
    // mov bl,cs:[bx+table]; shl bx,1; jmp cs:[bx+addresses] - never compressed, never through DS
    Assert.That(image[..5], Is.EqualTo(new byte[] { 0x2E, 0x8A, 0x9F, 0x0C, 0x00 }));
    Assert.That(image[5..12], Is.EqualTo(new byte[] { 0xD1, 0xE3, 0x2E, 0xFF, 0xA7, 0x0F, 0x00 }));
    Assert.That(image[12..15], Is.EqualTo(new byte[] { 0x00, 0x01, 0x00 }));
    Assert.That(target.Position, Is.EqualTo(19));
    Assert.That(image[15..19], Is.EqualTo(new byte[] { 19, 0, 19, 0 }));
  }

  [Test]
  public void MainSegment_GivenADenseJumpTable_ThenItStillReadsThroughDs() {
    var main = new Assembler();
    var target = main.DefineLabel();
    main.EmitDenseJumpTable([target], null);
    main.MarkLabel(target);
    main.Ret();

    Assert.That(main.ToArray()[..4], Is.EqualTo(new byte[] { 0xD1, 0xE3, 0xFF, 0xA7 }));
  }

  [Test]
  public void InCode_GivenAMemoryOperand_ThenOnlyAFarSegmentAddsTheCsOverride() {
    var main = new Assembler();
    var far = Assembler.ForFarSegment(main);
    var operand = Mem.Word(Reg.BX, 4);

    Assert.That(main.InCode(operand), Is.EqualTo(operand));
    Assert.That(far.InCode(operand), Is.EqualTo(operand.Cs()));
  }

  [Test]
  public void FarSegment_GivenAJumpToAMainSegmentLabel_ThenAssemblyRefusesIt() {
    var main = new Assembler();
    var there = main.MarkLabel("rt_routine");
    main.Ret();
    var far = Assembler.ForFarSegment(main);
    far.Jmp(there);

    var error = Assert.Throws<InvalidOperationException>(() => far.ToArray());
    Assert.That(error!.Message, Does.Contain("rt_routine").And.Contain("another code segment"));
  }

  [Test]
  public void MainSegment_GivenAReferenceToAFarSegmentLabel_ThenAssemblyRefusesIt() {
    var main = new Assembler();
    var far = Assembler.ForFarSegment(main);
    var procedure = far.DefineLabel("FARPROC");
    far.MarkLabel(procedure);
    far.Retf();
    main.Dw(procedure);

    var error = Assert.Throws<InvalidOperationException>(() => main.ToArray());
    Assert.That(error!.Message, Does.Contain("FARPROC").And.Contain("another code segment"));
  }

  [Test]
  public void FarSegment_GivenAFarCallIntoTheMainSegment_ThenTheSegmentWordIsARelocation() {
    var main = new Assembler();
    main.Db(new byte[0x10]);
    var bridge = main.MarkLabel("bridge");
    main.Retf();
    var far = Assembler.ForFarSegment(main);
    far.CallFar(bridge);
    far.Retf();

    main.ToArray();
    Assert.That(far.ToArray(), Is.EqualTo(new byte[] { 0x9A, 0x10, 0x00, 0x00, 0x00, 0xCB }));
    Assert.That(far.SegmentRelocations, Is.EqualTo(new[] { 3 }));
  }

  [Test]
  public void FarSegment_GivenItsOwnCodeShrinks_ThenTheMainSegmentsLabelsStayWhereTheyAre() {
    var main = new Assembler();
    main.Db(new byte[0x10]);
    var bridge = main.MarkLabel("bridge");
    main.Retf();
    main.ToArray();
    var far = Assembler.ForFarSegment(main);
    far.EnableJumpRelaxation = true;
    var over = far.DefineLabel();
    far.JmpNear(over);                 // relaxes to a short jump: everything behind it moves a byte down
    far.MarkLabel(over);
    far.CallFar(bridge);
    far.Retf();

    var image = far.ToArray();
    Assert.That(bridge.Position, Is.EqualTo(0x10));
    Assert.That(image[^6..^1], Is.EqualTo(new byte[] { 0x9A, 0x10, 0x00, 0x00, 0x00 }));
  }

  /// <summary>
  /// A zero blob the runtime lays out behind the image (<c>PlaceBss</c>) is positioned, not bound
  /// by <see cref="Assembler.MarkLabel(Label)"/>: it is still the main segment's, and a far
  /// segment's cuts leave it where it is (#977).
  /// </summary>
  [TestCase(0x100)]
  [TestCase(0x04)]
  [TestCase(0x03)]
  [TestCase(0x02)]
  public void FarSegment_GivenItsOwnCodeShrinks_ThenAPositionedMainLabelStaysWhereItIs(int at) {
    var main = new Assembler();
    main.Db(new byte[0x10]);
    var blob = main.Lbl("rt_blob");
    blob.Position = at;
    main.ToArray();
    var far = Assembler.ForFarSegment(main);
    far.EnableJumpRelaxation = true;
    var over = far.DefineLabel();
    far.JmpNear(over);                 // a jump to the next instruction: relaxation cuts [0, 3)
    far.MarkLabel(over);
    far.Mov(Mem.Word(far.Lbl("rt_blob")), Reg.AX);
    far.Retf();

    var image = far.ToArray();
    Assert.That(blob.Position, Is.EqualTo(at));
    Assert.That(over.Position, Is.EqualTo(0));
    Assert.That(image, Is.EqualTo(new byte[] { 0xA3, (byte)at, (byte)(at >> 8), 0xCB }));
  }

  [Test]
  public void FarSegment_GivenAJumpToAPositionedMainLabel_ThenAssemblyRefusesIt() {
    var main = new Assembler();
    var blob = main.Lbl("rt_blob");
    blob.Position = 0x20;
    var far = Assembler.ForFarSegment(main);
    far.Jmp(far.Lbl("rt_blob"));

    var error = Assert.Throws<InvalidOperationException>(() => far.ToArray());
    Assert.That(error!.Message, Does.Contain("rt_blob").And.Contain("another code segment"));
  }

  /// <summary>
  /// The runtime's own BSS, laid out by <see cref="DosRuntime.PlaceBss"/>: the zero blobs (here the
  /// concat list <c>rt_catlist</c>) and the <c>rt_bss_off</c>/<c>rt_bss_end</c> addresses are
  /// positioned, <c>rt_bss_words</c> is a constant. None of them moves when a far segment cuts (#977).
  /// </summary>
  [Test]
  public void FarSegment_GivenItsOwnCodeShrinks_ThenTheRuntimesBssStaysWhereItIs() {
    var main = new Assembler();
    var runtime = new DosRuntime { EnableBss = true };
    runtime.EmitData(main);
    runtime.PlaceBss(main);
    main.ToArray();
    string[] names = ["rt_catlist", "rt_bss_off", "rt_bss_end", "rt_bss_words"];
    var before = names.Select(name => main.Lbl(name).Position).ToArray();
    var far = Assembler.ForFarSegment(main);
    far.EnableJumpRelaxation = true;
    var over = far.DefineLabel();
    far.JmpNear(over);                 // a jump to the next instruction: relaxation cuts [0, 3)
    far.MarkLabel(over);
    far.Mov(Mem.Word(far.Lbl("rt_catlist")), Reg.AX);
    far.Mov(Mem.Word(far.Lbl("rt_bss_end")), Reg.AX);
    far.Mov(Reg.DI, Imm.OffsetOf(far.Lbl("rt_bss_off")));
    far.Mov(Reg.CX, Imm.OffsetOf(far.Lbl("rt_bss_words")));
    far.Retf();

    var image = far.ToArray();
    Assert.That(names.Select(name => main.Lbl(name).Position), Is.EqualTo(before));
    Assert.That(image, Is.EqualTo(new byte[] {
      0xA3, (byte)before[0], (byte)(before[0] >> 8),
      0xA3, (byte)before[2], (byte)(before[2] >> 8),
      0xBF, (byte)before[1], (byte)(before[1] >> 8),
      0xB9, (byte)before[3], (byte)(before[3] >> 8),
      0xCB,
    }));
  }

  /// <summary>
  /// What the main segment binds with <see cref="Assembler.MarkLabel(Label)"/> - its data cells,
  /// literal pool and far vectors - stays put behind a far segment's cut, while the far segment's
  /// own labels behind the cut slide with its code.
  /// </summary>
  [Test]
  public void FarSegment_GivenItsOwnCodeShrinks_ThenMainDataStaysAndItsOwnLabelsSlide() {
    var main = new Assembler();
    main.Db(new byte[0x40]);
    var cell = main.MarkLabel("rt_cell");
    main.Dw(0);
    main.ToArray();
    var far = Assembler.ForFarSegment(main);
    far.EnableJumpRelaxation = true;
    var over = far.DefineLabel();
    var behind = far.DefineLabel();
    far.JmpNear(over);
    far.MarkLabel(over);
    far.Mov(Reg.AX, Mem.Word(far.Lbl("rt_cell")));
    far.MarkLabel(behind);
    far.Retf();

    var image = far.ToArray();
    Assert.That(cell.Position, Is.EqualTo(0x40));
    Assert.That(behind.Position, Is.EqualTo(4));
    Assert.That(image, Is.EqualTo(new byte[] { 0x8B, 0x06, 0x40, 0x00, 0xCB }));
  }
}
