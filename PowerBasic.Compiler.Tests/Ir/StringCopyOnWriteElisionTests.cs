using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0293 — statically delayed duplication for non-escaping SSA string ownership lifetimes.</summary>
[TestFixture]
public sealed class StringCopyOnWriteElisionTests {

  [Test]
  public void Run_GivenTheCopyDiesFirst_ThenTheAssignmentCopyAndEarlyReleaseDisappear() {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    var copyRead = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [copy]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Sink, [copyRead]));
    var copyFree = fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    var sourceRead = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Sink, [sourceRead]));
    var sourceFree = fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    fixture.Entry.Append(new IrRet());

    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.EqualTo(1));

    Assert.Multiple(() => {
      Assert.That(copy.Parent, Is.Null, "the eager assignment duplicate must be gone");
      Assert.That(copyFree.Parent, Is.Null, "the first owner death only drops an alias, not the shared block");
      Assert.That(sourceFree.Parent, Is.SameAs(fixture.Entry), "the last owner still releases the block");
      Assert.That(copyRead.GetOperand(1), Is.SameAs(source));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenTheSourceDiesFirst_ThenTheCopyOwnsTheSharedHandleUntilItsLaterRelease() {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    var sourceRead = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Sink, [sourceRead]));
    var sourceFree = fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    var copyRead = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [copy]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Sink, [copyRead]));
    var copyFree = fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    fixture.Entry.Append(new IrRet());

    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.EqualTo(1));

    Assert.Multiple(() => {
      Assert.That(sourceFree.Parent, Is.Null, "the earlier source death must not free storage still named by the copy");
      Assert.That(copyFree.Parent, Is.SameAs(fixture.Entry));
      Assert.That(copyFree.GetOperand(1), Is.SameAs(source), "the later owner releases the shared handle exactly once");
      Assert.That(copyRead.GetOperand(1), Is.SameAs(source));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenTheCopiedHandleEscapesToAnOpaqueConsumer_ThenItIsNotShared() {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Sink, [copy]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    fixture.Entry.Append(new IrRet());

    Assert.Multiple(() => {
      Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.Zero);
      Assert.That(copy.Parent, Is.SameAs(fixture.Entry));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenTheTwoOwnershipDeathsAreInAnotherBlock_ThenTheLastReleaseSurvives() {
    var fixture = BuildFixture();
    var exit = fixture.Function.CreateBlock("exit");
    var source = fixture.Function.Parameters[0];
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrBr(exit));
    var sourceFree = exit.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    var copyFree = exit.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    exit.Append(new IrRet());

    Assert.Multiple(() => {
      Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.EqualTo(1));
      Assert.That(copy.Parent, Is.Null);
      Assert.That(sourceFree.Parent, Is.Null);
      Assert.That(copyFree.Parent, Is.SameAs(exit));
      Assert.That(copyFree.GetOperand(1), Is.SameAs(source));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenOppositeReleaseOrdersOnEachArm_ThenEachLastReleaseSurvives() {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var left = fixture.Function.CreateBlock("left");
    var right = fixture.Function.CreateBlock("right");
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrCondBr(fixture.Function.Parameters[1], left, right));
    var leftFirst = left.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    var leftRead = left.Append(new IrCall(IrType.Ptr, fixture.Dup, [copy]));
    left.Append(new IrCall(IrType.Void, fixture.Sink, [leftRead]));
    var leftLast = left.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    left.Append(new IrRet());
    var rightFirst = right.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    var rightRead = right.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    right.Append(new IrCall(IrType.Void, fixture.Sink, [rightRead]));
    var rightLast = right.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    right.Append(new IrRet());

    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(copy.Parent, Is.Null);
      Assert.That(leftFirst.Parent, Is.Null);
      Assert.That(rightFirst.Parent, Is.Null);
      Assert.That(leftLast.Parent, Is.SameAs(left));
      Assert.That(rightLast.Parent, Is.SameAs(right));
      Assert.That(leftRead.GetOperand(1), Is.SameAs(source));
      Assert.That(leftLast.GetOperand(1), Is.SameAs(source));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenAJoin_ThenOnlyUnambiguousReleasesAreElided(bool bothArmsReleaseCopy) {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var left = fixture.Function.CreateBlock("left");
    var right = fixture.Function.CreateBlock("right");
    var join = fixture.Function.CreateBlock("join");
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrCondBr(fixture.Function.Parameters[1], left, right));
    var leftFree = left.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    left.Append(new IrBr(join));
    if (bothArmsReleaseCopy)
      right.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    right.Append(new IrBr(join));
    var sourceFree = join.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    join.Append(new IrRet());

    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.EqualTo(bothArmsReleaseCopy ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(copy.Parent, bothArmsReleaseCopy ? Is.Null : Is.SameAs(fixture.Entry));
      Assert.That(leftFree.Parent, bothArmsReleaseCopy ? Is.Null : Is.SameAs(left));
      Assert.That(sourceFree.Parent, Is.SameAs(join));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenAPathBypassingTheCopy_ThenItsUnsharedReleaseIsPreserved() {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var taken = fixture.Function.CreateBlock("taken");
    var join = fixture.Function.CreateBlock("join");
    fixture.Entry.Append(new IrCondBr(fixture.Function.Parameters[1], taken, join));
    var copy = taken.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    taken.Append(new IrBr(join));
    var sourceFree = join.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    join.Append(new IrRet());

    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(copy.Parent, Is.SameAs(taken));
      Assert.That(sourceFree.Parent, Is.SameAs(join));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenARepeatedCopy_ThenSharingRequiresThePreviousCopyToBeDead(bool releaseEachIteration) {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var loop = fixture.Function.CreateBlock("loop");
    var exit = fixture.Function.CreateBlock("exit");
    fixture.Entry.Append(new IrBr(loop));
    var copy = loop.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    var read = loop.Append(new IrCall(IrType.Ptr, fixture.Dup, [copy]));
    loop.Append(new IrCall(IrType.Void, fixture.Sink, [read]));
    if (releaseEachIteration)
      loop.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    loop.Append(new IrCondBr(fixture.Function.Parameters[1], loop, exit));
    var sourceFree = exit.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    exit.Append(new IrRet());

    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.EqualTo(releaseEachIteration ? 1 : 0));
    Assert.Multiple(() => {
      Assert.That(copy.Parent, releaseEachIteration ? Is.Null : Is.SameAs(loop));
      Assert.That(read.GetOperand(1), Is.SameAs(releaseEachIteration ? source : copy));
      Assert.That(sourceFree.Parent, Is.SameAs(exit));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenAReleaseOnABackedge_ThenRepeatedReleaseIsNotElided() {
    var fixture = BuildFixture();
    var source = fixture.Function.Parameters[0];
    var loop = fixture.Function.CreateBlock("loop");
    var exit = fixture.Function.CreateBlock("exit");
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrBr(loop));
    var release = loop.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    loop.Append(new IrCondBr(fixture.Function.Parameters[1], loop, exit));
    exit.Append(new IrCall(IrType.Void, fixture.Free, [source]));
    exit.Append(new IrRet());

    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.Zero);
    Assert.That(release.Parent, Is.SameAs(loop));
    Assert.That(copy.Parent, Is.SameAs(fixture.Entry));
  }

  [Test]
  public void Run_GivenAHandleLoadedFromMutableStorage_ThenTheCopyRemainsIndependent() {
    var fixture = BuildFixture();
    var exit = fixture.Function.CreateBlock("exit");
    var slot = fixture.Entry.Append(new IrAlloca(IrType.Ptr));
    fixture.Entry.Append(new IrStore(fixture.Function.Parameters[0], slot));
    var source = fixture.Entry.Append(new IrLoad(IrType.Ptr, slot));
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrBr(exit));
    var sameHandle = exit.Append(new IrLoad(IrType.Ptr, slot));
    exit.Append(new IrCall(IrType.Void, fixture.Free, [sameHandle]));
    var read = exit.Append(new IrCall(IrType.Ptr, fixture.Dup, [copy]));
    exit.Append(new IrCall(IrType.Void, fixture.Sink, [read]));
    exit.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    exit.Append(new IrRet());

    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(copy.Parent, Is.SameAs(fixture.Entry));
      Assert.That(read.GetOperand(1), Is.SameAs(copy));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenAnUnknownPointerProducer_ThenTheCopyRemainsIndependent() {
    var fixture = BuildFixture();
    var opaque = fixture.Module.AddFunction(new IrFunction("opaque_pointer", IrType.Ptr));
    var source = fixture.Entry.Append(new IrCall(IrType.Ptr, opaque, []));
    var copy = fixture.Entry.Append(new IrCall(IrType.Ptr, fixture.Dup, [source]));
    fixture.Entry.Append(new IrCall(IrType.Void, fixture.Free, [copy]));
    fixture.Entry.Append(new IrRet());

    Assert.That(StringCopyOnWriteElision.Run(fixture.Function), Is.Zero);
    Assert.That(copy.Parent, Is.SameAs(fixture.Entry));
  }

  [Test]
  public void LoweredAssignment_GivenTheDestinationMutatesLater_ThenDuplicationIsDelayedToThatMutation() {
    var unit = Parser.Parse(Lexer.Tokenize("""
      a$ = "one"
      b$ = a$
      b$ = b$ + "x"
      PRINT a$
      PRINT b$
      END
      """, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var module = IrLowering.TryLowerModule(Binder.Bind(unit, Dialect.Pb35));

    Assert.That(module, Is.Not.Null);
    var main = module!.FindFunction("main")!;
    Assert.That(Mem2Reg.Run(main), Is.GreaterThan(0));
    Assert.That(DupCalls(main), Has.Count.EqualTo(4), "assignment, mutation read and two PRINT reads start owned");

    Assert.That(StringCopyOnWriteElision.Run(main), Is.EqualTo(1));

    Assert.Multiple(() => {
      Assert.That(DupCalls(main), Has.Count.EqualTo(3), "the mutation borrow remains; only the assignment copy is delayed away");
      Assert.That(IrVerifier.Verify(main), Is.Empty);
    });
  }

  private static List<IrCall> DupCalls(IrFunction function)
    => function.AllInstructions.OfType<IrCall>()
      .Where(call => call.Callee is IrFunction { Name: "rt_str_dup" })
      .ToList();

  private static Fixture BuildFixture() {
    var module = new IrModule("O0293");
    var dup = module.AddFunction(new IrFunction("rt_str_dup", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0, "value")]));
    var free = module.AddFunction(new IrFunction("rt_str_free", IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "value")]));
    var sink = module.AddFunction(new IrFunction("rt_sink", IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "value")]));
    var function = module.AddFunction(new IrFunction("test", IrType.Void,
      [new IrArgument(IrType.Ptr, 0, "source"), new IrArgument(IrType.I1, 1, "condition")]));
    var entry = function.CreateBlock("entry");
    return new(module, function, dup, free, sink, entry);
  }

  private sealed record Fixture(
    IrModule Module,
    IrFunction Function,
    IrFunction Dup,
    IrFunction Free,
    IrFunction Sink,
    IrBasicBlock Entry);
}
