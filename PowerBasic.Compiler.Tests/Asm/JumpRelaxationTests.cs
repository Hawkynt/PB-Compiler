using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Tests.Asm;

/// <summary>
/// S1 $OPTIMIZE SIZE: short-jump relaxation. A near JMP (E9 rel16, 3 bytes) or near Jcc
/// (0F 8x rel16, 4 bytes) whose displacement fits a signed byte is rewritten to the short
/// form (EB / 7x rel8, 2 bytes); every label/fixup slides via the peephole's cut machinery.
/// Iterated to fixpoint - each shrink can bring further jumps into short range.
/// </summary>
[TestFixture]
public sealed class JumpRelaxationTests {

  [Test]
  public void Relax_GivenNearJmpInRange_WhenAssembled_ThenShortForm() {
    var asm = new Assembler { EnableJumpRelaxation = true };
    var target = asm.DefineLabel();
    asm.Jmp(target);         // E9 xx xx -> EB xx
    asm.Nop();
    asm.MarkLabel(target);
    asm.Ret();
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(image[0], Is.EqualTo(0xEB), "near JMP relaxes to the short form");
      Assert.That((sbyte)image[1], Is.EqualTo(1), "displacement re-resolved for the 2-byte encoding");
      Assert.That(image.Length, Is.EqualTo(4), "one byte saved");
    });
  }

  [Test]
  public void Relax_GivenNearJccInRange_WhenAssembled_ThenShortForm() {
    var asm = new Assembler { EnableJumpRelaxation = true };
    var target = asm.DefineLabel();
    asm.Jz(target);          // 0F 84 xx xx -> 74 xx
    asm.Nop();
    asm.MarkLabel(target);
    asm.Ret();
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(image[0], Is.EqualTo(0x74), "near JZ relaxes to the short form");
      Assert.That((sbyte)image[1], Is.EqualTo(1));
      Assert.That(image.Length, Is.EqualTo(4), "two bytes saved");
    });
  }

  [Test]
  public void Relax_GivenBackwardJump_WhenAssembled_ThenShortFormWithNegativeDisp() {
    var asm = new Assembler { EnableJumpRelaxation = true };
    var top = asm.DefineLabel();
    asm.MarkLabel(top);
    asm.Nop();
    asm.Jmp(top);
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(image[1], Is.EqualTo(0xEB));
      Assert.That((sbyte)image[2], Is.EqualTo(-3), "backward displacement from the shrunk encoding");
    });
  }

  [Test]
  public void Relax_GivenFarTarget_WhenAssembled_ThenNearFormKept() {
    var asm = new Assembler { EnableJumpRelaxation = true };
    var target = asm.DefineLabel();
    asm.Jmp(target);
    for (var i = 0; i < 200; ++i)
      asm.Nop();
    asm.MarkLabel(target);
    asm.Ret();
    var image = asm.ToArray();
    Assert.That(image[0], Is.EqualTo(0xE9), "a 200-byte hop stays near");
  }

  [Test]
  public void Relax_GivenChainNearThreshold_WhenAssembled_ThenFixpointShrinksBoth() {
    // the first jump's target is ~129 bytes away and comes into short range only after
    // the second jump (inside the gap) has itself been shrunk - requires iteration
    var asm = new Assembler { EnableJumpRelaxation = true };
    var far = asm.DefineLabel();
    var near = asm.DefineLabel();
    asm.Jmp(far);            // distance 129 near-encoded, 128 too far... after inner shrink -> 128 fits? boundary probe
    for (var i = 0; i < 60; ++i)
      asm.Nop();
    asm.Jmp(near);           // short-range inner jump
    asm.Nop();
    asm.MarkLabel(near);
    for (var i = 0; i < 64; ++i)
      asm.Nop();
    asm.MarkLabel(far);
    asm.Ret();
    var image = asm.ToArray();
    Assert.That(image[0], Is.EqualTo(0xEB), "outer jump fits once the inner one shrank");
  }

  [Test]
  public void Relax_GivenFixupImmediatelyAfterCut_WhenAssembled_ThenItSurvivesAndResolves() {
    // the cut takes the two surplus bytes of the Jcc; the NEXT instruction's fixup sits just
    // past it and slides down onto a position inside the cut window. A removal pass run after
    // the slide deletes it - the reference (here a data label's offset) then resolves to 0.
    var asm = new Assembler { EnableJumpRelaxation = true };
    var over = asm.DefineLabel();
    var data = asm.DefineLabel();
    asm.Jz(over);                              // 0F 84 xx xx -> 74 xx (two bytes cut)
    asm.Mov(Reg.SI, Imm.OffsetOf(data));       // its Abs16 fixup lands right after the cut
    asm.MarkLabel(over);
    asm.Ret();
    asm.MarkLabel(data);
    asm.Db(0x42);
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(image[0], Is.EqualTo(0x74), "the branch relaxed");
      var offset = image[3] | (image[4] << 8);
      Assert.That(offset, Is.Not.Zero, "the following instruction's fixup must not be swallowed by the cut");
      Assert.That(image[offset], Is.EqualTo(0x42), "and it still points at the data label");
    });
  }

  [Test]
  public void Relax_GivenAnonymousLabelPastACut_WhenAssembled_ThenItStillPointsAtItsInstruction() {
    // DefineLabel() hands out labels that neither _namedLabels nor any fixup registers. A cut
    // still has to slide them: tail-merge delimits its fold regions with exactly such labels,
    // and a stale boundary makes it compare - and potentially fold - the wrong byte range.
    var asm = new Assembler { EnableJumpRelaxation = true };
    var over = asm.DefineLabel();
    var mark = asm.DefineLabel();
    asm.Jz(over);                              // 0F 84 xx xx -> 74 xx: a two-byte cut before `mark`
    asm.MarkLabel(over);
    asm.MarkLabel(mark);                       // referenced by nothing - only its Position matters
    asm.Db(0x42);
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(mark.Position, Is.EqualTo(2), "the anonymous label slid with the cut");
      Assert.That(image[mark.Position], Is.EqualTo(0x42), "and still marks its own instruction");
    });
  }

  [Test]
  public void Relax_GivenGateOff_WhenAssembled_ThenNearFormsKept() {
    var asm = new Assembler();
    var target = asm.DefineLabel();
    asm.Jmp(target);
    asm.MarkLabel(target);
    asm.Ret();
    var image = asm.ToArray();
    Assert.That(image[0], Is.EqualTo(0xE9), "without the gate the faithful stream is kept");
  }

  /// <summary>
  /// A random stream of near and short jumps (8086 pairs and 386 Jcc), calls, jumps to the next
  /// instruction, label words, code-alignment pads and NOP runs sized to straddle the short range.
  /// </summary>
  private static Assembler RandomStream(int seed) {
    var random = new Random(seed);
    var asm = new Assembler { EnableJumpRelaxation = true, Allow386Jcc = random.Next(2) == 0 };
    var labels = Enumerable.Range(0, 4 + random.Next(40)).Select(_ => asm.DefineLabel()).ToList();
    var unbound = new List<Label>(labels);
    Label Any() => labels[random.Next(labels.Count)];
    for (var steps = 20 + random.Next(300); steps > 0; --steps) {
      switch (random.Next(10)) {
        case 0: asm.Jmp(Any()); break;
        case 1: asm.JmpNear(Any()); break;
        case 2: asm.J((Condition)random.Next(16), Any()); break;
        case 3: asm.Call(Any()); break;
        case 4: asm.Dw(Any()); break;
        case 5: {                                   // a jump to the very next instruction
          if (unbound.Count == 0)
            goto default;
          var next = unbound[^1];
          unbound.RemoveAt(unbound.Count - 1);
          asm.JmpNear(next);
          asm.MarkLabel(next);
          break;
        }
        case 6:
          if (unbound.Count == 0)
            goto default;
          var label = unbound[random.Next(unbound.Count)];
          unbound.Remove(label);
          asm.MarkLabel(label);
          break;
        case 7: asm.AlignCode(1 << random.Next(1, 4)); break;
        default:
          for (var n = random.Next(1, 135); n > 0; --n)
            asm.Nop();
          break;
      }
    }
    foreach (var label in unbound)
      asm.MarkLabel(label);
    asm.Ret();
    return asm;
  }

  [Test]
  public void Relax_GivenRandomJumpStreams_WhenRelaxedSweepBySweep_ThenSameImageAndLabelsAsOneCutAtATime() {
    for (var seed = 0; seed < 600; ++seed) {
      var batched = RandomStream(seed);
      var reference = RandomStream(seed);
      reference.RunJumpRelaxationOneCutAtATime();
      var batchedImage = batched.ToArray();
      var referenceImage = reference.ToArray();
      Assert.Multiple(() => {
        Assert.That(batchedImage, Is.EqualTo(referenceImage), $"seed {seed}: image");
        Assert.That(batched.JumpRelaxationFellBack, Is.False, $"seed {seed}: the sweep batched its cuts");
      });
    }
  }

  [Test]
  public void Relax_GivenRandomJumpStreams_WhenRelocatable_ThenSameFixupSitesAsOneCutAtATime() {
    for (var seed = 1000; seed < 1300; ++seed) {
      var batched = RandomStream(seed).ToRelocatable();
      var referenceAsm = RandomStream(seed);
      referenceAsm.RunJumpRelaxationOneCutAtATime();
      var reference = referenceAsm.ToRelocatable();
      Assert.Multiple(() => {
        Assert.That(batched.Image, Is.EqualTo(reference.Image), $"seed {seed}: image");
        Assert.That(batched.Relocations, Is.EqualTo(reference.Relocations), $"seed {seed}: relocations");
      });
    }
  }

  [Test, Category("Performance")]
  public void Relax_GivenTwentyThousandJumps_WhenRelaxed_ThenWithinTheBudget() {
    // one cut at a time this rescans every label and fixup per cut: minutes, not seconds
    var asm = new Assembler { EnableJumpRelaxation = true, Allow386Jcc = true };
    var labels = Enumerable.Range(0, 20000).Select(_ => asm.DefineLabel()).ToList();
    for (var i = 0; i < labels.Count; ++i) {
      asm.Jz(labels[i]);
      asm.Nop();
      asm.Jmp(labels[Math.Min(i + 1, labels.Count - 1)]);
      asm.MarkLabel(labels[i]);
    }
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var image = asm.ToArray();
    Assert.Multiple(() => {
      Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
      Assert.That(asm.JumpRelaxationFellBack, Is.False);
      Assert.That(image[0], Is.EqualTo(0x74), "the first Jz relaxed");
    });
  }
}
