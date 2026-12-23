using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class X86DefinitionAbiTests {

  private static IrFunction Function(IrCallConvention convention) => new("f", IrType.Void,
    [new IrArgument(IrType.I16, 0, "word"), new IrArgument(IrType.I32, 1, "long")]) {
      Convention = convention,
    };

  [TestCase(IrCallConvention.Basic)]
  [TestCase(IrCallConvention.Pascal)]
  public void Layout_GivenLeftToRightStackConvention_ThenLastArgumentIsNearestReturnAddress(IrCallConvention convention) {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(Function(convention), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { 8, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(6));
      Assert.That(X86CallAbi.For(convention).StackCleanup, Is.EqualTo(X86StackCleanup.Callee));
    });
  }

  [TestCase(IrCallConvention.Cdecl, X86StackCleanup.Caller)]
  [TestCase(IrCallConvention.Stdcall, X86StackCleanup.Callee)]
  public void Layout_GivenRightToLeftStackConvention_ThenFirstArgumentIsNearestReturnAddress(
      IrCallConvention convention, X86StackCleanup cleanup) {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(Function(convention), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { 4, 6 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(6));
      Assert.That(X86CallAbi.For(convention).StackCleanup, Is.EqualTo(cleanup));
    });
  }

  /// <summary>
  /// A QUAD or QWORD parameter is eight bytes on the stack, as a source procedure's frame has it (#940).
  /// A generated definition - the partial-evaluation clone of a procedure with one - had no slot for it
  /// and declined, and with it every procedure that called the clone. Next to a word, the BASIC
  /// convention puts the QUAD at [BP+6] and the word at [BP+4]: 10 bytes.
  /// </summary>
  [TestCase(true)]
  [TestCase(false)]
  public void Layout_GivenA64BitIntegerOnTheStack_ThenItTakesEightBytes(bool signed) {
    var wide = signed ? IrType.I64 : IrType.U64;
    var function = new IrFunction("f", IrType.Void, [new IrArgument(wide, 0, "q"), new IrArgument(IrType.I16, 1, "word")]) {
      Convention = IrCallConvention.Basic,
    };
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { 6, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(10));
    });
  }

  /// <summary>
  /// A BYVAL EXT is ten bytes on the stack, as a source procedure's frame lays it out and a call
  /// pushes it. A procedure whose signature was rewritten with one kept had no slot for it and
  /// declined in the first routing pass (#952).
  /// </summary>
  [Test]
  public void Layout_GivenByValExtParameters_ThenEachTakesTenBytes() {
    var function = new IrFunction("f", IrType.I16, [
      new IrArgument(IrType.F80, 0, "c"), new IrArgument(IrType.F80, 1, "x"), new IrArgument(IrType.F80, 2, "y")]) {
      Convention = IrCallConvention.Basic,
    };
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { 24, 14, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(30));
    });
  }

  /// <summary>A register convention still declines a 64-bit parameter it has no registers for.</summary>
  [Test]
  public void Layout_GivenWatcallWithA64BitInteger_ThenItStillDeclines() {
    var function = new IrFunction("f", IrType.Void, [new IrArgument(IrType.I64, 0, "q")]) {
      Convention = IrCallConvention.Watcall,
    };
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out _, out var decline), Is.False);
    Assert.That(decline, Is.Not.Empty);
  }

  [Test]
  public void Layout_GivenFastcallWithALongInARegisterPosition_ThenItDeclines() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Function(IrCallConvention.Fastcall), out _, out var decline), Is.False);
    Assert.That(decline, Does.Contain("not one word"));
  }

  [Test]
  public void Layout_GivenWatcallWordThenLong_ThenUsesAxAndCxBx() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Function(IrCallConvention.Watcall), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, -6 }));
      Assert.That(layout.ParameterBytes, Is.Zero);
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.CX, Reg.BX }),
        "a pair is pushed high then low so its low word lands at the parameter offset");
    });
  }

  private static IrFunction Words(IrCallConvention convention, int count) => new("f", IrType.Void,
    [.. Enumerable.Range(0, count).Select(i => new IrArgument(IrType.I16, i, $"w{i}"))]) {
      Convention = convention,
    };

  /// <summary>
  /// The prologue pushes the argument registers in parameter order, so parameter 0 is at [BP-2];
  /// what the registers cannot hold is on the stack in the convention's order, above the return.
  /// </summary>
  [Test]
  public void Layout_GivenWatcallWithFiveWords_ThenFourSpillBelowBpAndOneIsOnTheStack() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Words(IrCallConvention.Watcall, 5), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, -4, -6, -8, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(2),
        "only the overflow argument occupies caller-clean stack space");
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.DX, Reg.BX, Reg.CX }));
    });
  }

  [Test]
  public void Layout_GivenWatcallMixedWordsAndLongs_ThenStopsAtFirstUnallocatablePair() {
    IrType[] types = [IrType.I16, IrType.I32, IrType.I16, IrType.I32, IrType.I16];
    var function = new IrFunction("f", IrType.Void,
      [.. types.Select((type, index) => new IrArgument(type, index))]) {
        Convention = IrCallConvention.Watcall,
      };

    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      function, out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, -6, -8, 4, 8 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(6));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.CX, Reg.BX, Reg.DX }));
    });
  }

  [Test]
  public void Layout_GivenSingleThenDouble_ThenPairAndStackSuffixAgree() {
    var function = new IrFunction("f", IrType.Void,
      [new IrArgument(IrType.F32, 0), new IrArgument(IrType.F64, 1), new IrArgument(IrType.I16, 2)]) {
        Convention = IrCallConvention.WatcallFpc,
      };
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -4, 4, 12 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(10));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.DX, Reg.AX }));
    });
  }

  [Test]
  public void Layout_GivenLeadingDouble_ThenAllFourRegistersSpillHighToLow() {
    var function = new IrFunction("f", IrType.Void,
      [new IrArgument(IrType.F64, 0), new IrArgument(IrType.I16, 1)]) {
        Convention = IrCallConvention.WatcallFpc,
      };
    Assert.That(X86CallAbi.TryDefinitionStackLayout(function, out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -8, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(2));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.BX, Reg.CX, Reg.DX }));
    });
  }

  [Test]
  public void Layout_GivenFastcallWithFourWords_ThenThreeSpillBelowBp() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Words(IrCallConvention.Fastcall, 4), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, -4, -6, 4 }));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.DX, Reg.BX }));
    });
  }

  // ---- vendor FASTCALL identities (#586/#588) -------------------------------

  private static IrFunction Signature(IrCallConvention convention, params IrType[] types) => new("f", IrType.Void,
    [.. types.Select((type, index) => new IrArgument(type, index))]) { Convention = convention };

  // Given a near pointer and two ints, Then the pointer takes BX first and the ints AX, DX
  // (Microsoft C/C++ 7.0 clang.hlp "__fastcall": near pointer BX, AX, DX; int AX, DX, BX).
  [TestCase(IrCallConvention.MsFastcall)]
  [TestCase(IrCallConvention.BcFastcall)]
  public void Layout_GivenVendorFastcallPointerThenWords_ThenPointerTakesBxFirst(IrCallConvention convention) {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Signature(convention, IrType.Ptr, IrType.I16, IrType.I16), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, -4, -6 }));
      Assert.That(layout.ParameterBytes, Is.Zero);
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.BX, Reg.AX, Reg.DX }));
    });
  }

  // Given LONG, int, LONG, int, Then the first LONG takes DX:AX, the int BX, and the second LONG and
  // the last int - finding no register of their class - go on the stack, pushed left to right.
  [TestCase(IrCallConvention.MsFastcall)]
  [TestCase(IrCallConvention.BcFastcall)]
  public void Layout_GivenVendorFastcallLongs_ThenOnlyDxAxHoldsALong(IrCallConvention convention) {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Signature(convention, IrType.I32, IrType.I16, IrType.I32, IrType.I16), out var layout, out var decline),
      Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -4, -6, 6, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(6));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.DX, Reg.AX, Reg.BX }));
      Assert.That(X86CallAbi.For(convention).StackCleanup, Is.EqualTo(X86StackCleanup.Callee));
    });
  }

  // Given a SINGLE before an int, Then the float is pushed and the LATER int still takes AX - unlike
  // Watcom, the vendor allocators do not stop at the first stack argument.
  [TestCase(IrCallConvention.MsFastcall)]
  [TestCase(IrCallConvention.BcFastcall)]
  public void Layout_GivenVendorFastcallFloatFirst_ThenALaterWordStillTakesARegister(IrCallConvention convention) {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Signature(convention, IrType.F32, IrType.I16, IrType.F64), out var layout, out var decline), Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { 12, -2, 4 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(12));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX }));
    });
  }

  [Test]
  public void Plan_GivenFarPointer_ThenBorlandStacksItAndMicrosoftDeclines() {
    X86ArgumentClass[] classes = [X86ArgumentClass.FarPointer, X86ArgumentClass.Word];
    var borland = X86CallAbi.PlanRegisterArguments(IrCallConvention.BcFastcall, classes);
    var microsoft = X86CallAbi.PlanRegisterArguments(IrCallConvention.MsFastcall, classes);
    Assert.Multiple(() => {
      Assert.That(borland.UnsupportedRegisterArgumentIndex, Is.Null);
      Assert.That(borland.StackArguments(2), Is.EqualTo(new[] { 0 }));
      Assert.That(borland.RegisterArguments.Single().WordRegisters, Is.EqualTo(new[] { Reg.AX }));
      Assert.That(microsoft.UnsupportedRegisterArgumentIndex, Is.EqualTo(0),
        "QuickC 2.5 passes it in ES:BX, C/C++ 7.0 on the stack: no single rule to follow");
    });
  }

  [Test]
  public void Layout_GivenRepositoryFastcallLong_ThenTheWordOnlyRuleStillDeclines() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Signature(IrCallConvention.Fastcall, IrType.I32), out _, out var decline), Is.False);
    Assert.That(decline, Does.Contain("not one word"));
  }

  // ---- WATCALL float and far-pointer classes (#588) -------------------------

  // Given int, SINGLE, LONG under source WATCALL (wcc's default -fpi), Then the int takes AX, the
  // float is pushed, and the LONG follows it onto the stack although DX:AX's partner pair is free.
  [Test]
  public void Layout_GivenWatcallFloat_ThenItAndEveryLaterArgumentUseTheStack() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Signature(IrCallConvention.Watcall, IrType.I16, IrType.F32, IrType.I32), out var layout, out var decline),
      Is.True, decline);
    Assert.Multiple(() => {
      Assert.That(layout.ParameterOffsets, Is.EqualTo(new[] { -2, 4, 8 }));
      Assert.That(layout.ParameterBytes, Is.EqualTo(8));
      Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX }));
    });
  }

  [Test]
  public void Layout_GivenWatcallFpcFloat_ThenItTakesARegisterPair() {
    Assert.That(X86CallAbi.TryDefinitionStackLayout(
      Signature(IrCallConvention.WatcallFpc, IrType.I16, IrType.F32, IrType.I32), out var layout, out var decline),
      Is.True, decline);
    Assert.That(layout.Spills, Is.EqualTo(new[] { Reg.AX, Reg.CX, Reg.BX }),
      "AX is taken, so the float takes CX:BX and the LONG, with no pair left, goes on the stack");
  }

  // Given a word then a far pointer, Then the far pointer takes CX:BX - offset in BX, segment in CX
  // ("The segment value will actually be passed in register DX or CX and the offset in AX or BX").
  [TestCase(IrCallConvention.Watcall)]
  [TestCase(IrCallConvention.WatcallFpc)]
  public void Plan_GivenWatcallFarPointer_ThenOffsetLowSegmentHigh(IrCallConvention convention) {
    var plan = X86CallAbi.PlanRegisterArguments(convention, [X86ArgumentClass.Word, X86ArgumentClass.FarPointer]);
    Assert.Multiple(() => {
      Assert.That(plan.UnsupportedRegisterArgumentIndex, Is.Null);
      Assert.That(plan.RegisterArguments.Select(argument => argument.WordRegisters),
        Is.EqualTo(new[] { new[] { Reg.AX }, new[] { Reg.BX, Reg.CX } }));
    });
  }

  // Given a pb36 delegate call (environment offset, segment, then a LONG argument), Then the
  // environment pair travels in BX and CX, where a capturing lambda's prologue reads it, and only
  // the real argument is pushed. Planning nothing for it pushed the pair and left BX:CX stale.
  [Test]
  public void Plan_GivenClosureCall_ThenTheEnvironmentPairTakesBxAndCx() {
    var plan = X86CallAbi.PlanRegisterArguments(IrCallConvention.BasicClosure,
      [X86ArgumentClass.Word, X86ArgumentClass.Word, X86ArgumentClass.Long]);
    Assert.Multiple(() => {
      Assert.That(plan.UnsupportedRegisterArgumentIndex, Is.Null);
      Assert.That(plan.RegisterArguments.Select(argument => argument.WordRegisters),
        Is.EqualTo(new[] { new[] { Reg.BX }, new[] { Reg.CX } }));
      Assert.That(plan.StackArguments(3), Is.EqualTo(new[] { 2 }));
    });
  }

  [Test]
  public void Classify_GivenFarHeapPointer_ThenItIsAFarPointer()
    => Assert.That(X86CallAbi.Classify(IrType.FarPtr), Is.EqualTo(X86ArgumentClass.FarPointer));
}
