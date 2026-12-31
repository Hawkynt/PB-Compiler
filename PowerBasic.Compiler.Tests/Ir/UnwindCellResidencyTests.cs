using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0047, O0048 (#1020): the cells of an unwind record are read by the runtime only where an error leaves the
/// procedure, so between two instructions that can raise a cell need not be in memory. Given a record
/// with two cells, when the pass runs, then every instruction that can raise still finds each cell
/// holding what the program stored last, and the accesses nobody can observe are gone.
/// </summary>
[TestFixture]
public sealed class UnwindCellResidencyTests {

  private sealed class Frame {
    internal readonly IrFunction Fn = new("p", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    internal readonly IrBuilder B;
    internal readonly IrAlloca Record;
    internal readonly IrValue First, Second;

    internal Frame() {
      this.B = new(this.Fn.CreateBlock("entry"));
      this.Record = this.B.Block!.Append(new IrAlloca(IrType.Ptr) { Count = 4, IsUnwindRecord = true });
      this.First = this.Cell(2);
      this.Second = this.Cell(3);
    }

    internal IrValue Cell(int word) => this.B.Gep(this.Record, new IrConstantInt(IrType.I32, word), IrType.I16);
    internal IrCall Push() => this.Void("rt_unwind_push", this.Record);
    internal IrCall Pop() => this.Void("rt_unwind_pop");
    internal IrCall Raise() => this.Void("rt_print_nl");
    internal IrCall Free(IrValue handle) => this.Void("rt_str_free", handle);
    internal IrValue Make() => this.B.Call(IrType.Ptr, new IrFunction("rt_str_chr", IrType.Ptr, [new IrArgument(IrType.I32, 0)]), new IrConstantInt(IrType.I32, 65));
    internal int Run() {
      var changes = UnwindCellResidency.Run(this.Fn);
      Assert.That(IrVerifier.Verify(this.Fn), Is.Empty);
      return changes;
    }
    internal IrCall Void(string name, params IrValue[] args)
      => this.B.Call(IrType.Void, new IrFunction(name, IrType.Void, [.. args.Select((arg, index) => new IrArgument(arg.Type, index))]), args);
    internal int Stores(IrValue cell) => this.Fn.AllInstructions.OfType<IrStore>().Count(store => ReferenceEquals(store.Pointer, cell));
    internal int Loads(IrValue cell) => this.Fn.AllInstructions.OfType<IrLoad>().Count(load => ReferenceEquals(load.Pointer, cell));
  }

  private static IrConstantInt Word(long value) => new(IrType.I16, value);

  [Test]
  public void Run_GivenACellWrittenThreeTimesBetweenTwoRaises_ThenItIsStoredOnceBeforeTheSecond() {
    var f = new Frame();
    f.Push();
    f.Raise();
    f.B.Store(Word(1), f.First);
    f.B.Store(Word(2), f.First);
    f.B.Store(Word(3), f.First);
    f.Raise();
    f.B.Ret();

    f.Run();

    Assert.That(f.Stores(f.First), Is.EqualTo(1));
    Assert.That(f.Fn.AllInstructions.OfType<IrStore>().Single().Value, Is.InstanceOf<IrConstantInt>().With.Property("Value").EqualTo(3));
  }

  [Test]
  public void Run_GivenAReleaseBetweenTwoWrites_ThenTheFirstWriteIsDead() {
    var f = new Frame();
    var old = f.Make();
    f.Push();
    f.B.Store(new IrNullPtr(), f.First);
    f.Free(old);
    f.B.Store(f.Fn.Parameters[0], f.Second);
    f.B.Store(old, f.First);
    f.Raise();
    f.B.Ret();

    f.Run();

    Assert.That(f.Stores(f.First), Is.EqualTo(1), "releasing a string raises nothing");
  }

  // boundary: a runtime helper that can run out of string space, and one the effect table does not know
  [TestCase("rt_str_const")]
  [TestCase("rt_of_nobody_knows")]
  public void Run_GivenAHelperThatCanRaiseBetweenTwoWrites_ThenBothStay(string helper) {
    var f = new Frame();
    f.Push();
    f.B.Store(Word(1), f.First);
    f.Void(helper);
    f.B.Store(Word(2), f.First);
    f.Raise();
    f.B.Ret();

    f.Run();

    Assert.That(f.Stores(f.First), Is.EqualTo(2));
  }

  [Test]
  public void Run_GivenADivisionBetweenTwoWrites_ThenBothStay() {
    var f = new Frame();
    f.Push();
    f.B.Store(Word(1), f.First);
    var quotient = f.B.Binary(IrBinaryOp.SDiv, new IrConstantInt(IrType.I32, 100), f.Fn.Parameters[0]);
    f.B.Store(Word(2), f.First);
    f.Void("rt_print_i32", quotient);
    f.B.Ret();

    f.Run();

    Assert.That(f.Stores(f.First), Is.EqualTo(2));
  }

  [Test]
  public void Run_GivenAKnownCellReadBehindACall_ThenTheReadIsTheConstant() {
    var f = new Frame();
    f.B.Store(new IrNullPtr(), f.First);
    f.Push();
    f.Raise();
    var old = f.B.Load(IrType.Ptr, f.First);
    var free = f.Free(old);
    f.B.Ret();

    f.Run();

    Assert.Multiple(() => {
      Assert.That(f.Loads(f.First), Is.Zero, "no call can write a cell whose address it does not have");
      Assert.That(free.GetOperand(1), Is.InstanceOf<IrNullPtr>());
      Assert.That(f.Stores(f.First), Is.EqualTo(1), "an error in between still finds the zero");
    });
  }

  [Test]
  public void Run_GivenTheConstantTheCellHolds_ThenStoringItAgainIsDropped() {
    var f = new Frame();
    f.B.Store(Word(0), f.First);
    f.Push();
    f.Raise();
    f.B.Store(Word(0), f.First);
    f.Raise();
    f.B.Ret();

    f.Run();

    Assert.That(f.Stores(f.First), Is.EqualTo(1));
  }

  [TestCase(7, 7, 0)]
  [TestCase(7, 8, 1)]
  public void Run_GivenTwoPathsIntoARead_ThenItIsKnownOnlyWhereBothAgree(int left, int right, int loads) {
    var f = new Frame();
    f.Push();
    var one = f.Fn.CreateBlock("one");
    var two = f.Fn.CreateBlock("two");
    var join = f.Fn.CreateBlock("join");
    f.B.CondBr(f.B.Cmp(IrCmpPred.Eq, f.Fn.Parameters[0], new IrConstantInt(IrType.I32, 0)), one, two);
    f.B.Position(one);
    f.B.Store(Word(left), f.First);
    f.B.Br(join);
    f.B.Position(two);
    f.B.Store(Word(right), f.First);
    f.B.Br(join);
    f.B.Position(join);
    f.Raise();
    f.Void("rt_print_i16", f.B.Load(IrType.I16, f.First));
    f.B.Ret();

    f.Run();

    Assert.That(f.Loads(f.First), Is.EqualTo(loads));
  }

  [Test]
  public void Run_GivenALoopThatChangesTheCell_ThenItsHeadReadsMemory() {
    var f = new Frame();
    f.B.Store(Word(0), f.First);
    f.Push();
    var head = f.Fn.CreateBlock("head");
    var exit = f.Fn.CreateBlock("exit");
    f.B.Br(head);
    f.B.Position(head);
    var value = f.B.Load(IrType.I16, f.First);
    f.Raise();
    f.B.Store(Word(1), f.First);
    f.B.CondBr(f.B.Cmp(IrCmpPred.Eq, value, Word(0)), head, exit);
    f.B.Position(exit);
    f.B.Ret();

    f.Run();

    Assert.That((f.Loads(f.First), f.Stores(f.First)), Is.EqualTo((1, 2)));
  }

  /// <summary>EXIT SUB in a FOR loop lists the latch before the body that reaches it; facts then went round the loop forever.</summary>
  [Test]
  public void Run_GivenALoopWhoseLatchIsListedBeforeItsBody_ThenItSettles() {
    var f = new Frame();
    f.B.Store(Word(0), f.First);
    f.Push();
    f.Raise();
    f.B.Store(Word(1), f.First);
    var head = f.Fn.CreateBlock("head");
    var latch = f.Fn.CreateBlock("latch");
    var middle = f.Fn.CreateBlock("middle");
    var body = f.Fn.CreateBlock("body");
    var exit = f.Fn.CreateBlock("exit");
    var condition = f.B.Cmp(IrCmpPred.Eq, f.Fn.Parameters[0], new IrConstantInt(IrType.I32, 0));
    f.B.Br(head);
    f.B.Position(head);
    f.B.CondBr(condition, body, exit);
    f.B.Position(latch);
    f.B.Br(head);
    f.B.Position(middle);
    f.B.Br(latch);
    f.B.Position(body);
    f.Raise();
    f.B.CondBr(condition, middle, exit);
    f.B.Position(exit);
    f.Pop();
    f.Void("rt_print_i16", f.B.Load(IrType.I16, f.First));
    f.B.Ret();

    var run = Task.Run(f.Run);

    Assert.That(run.Wait(TimeSpan.FromSeconds(20)), Is.True, "the analysis reaches a fixed point");
    Assert.That(f.Loads(f.First), Is.Zero, "the cell is 1 on every path");
  }

  [Test]
  public void Run_GivenAWriteBehindThePop_ThenNoErrorCanSeeIt() {
    var f = new Frame();
    f.B.Store(Word(1), f.First);
    f.Push();
    f.Raise();
    f.Pop();
    f.B.Store(Word(0), f.First);
    f.Raise();
    f.B.Ret();

    f.Run();

    Assert.That(f.Stores(f.First), Is.EqualTo(1));
  }

  [Test]
  public void Run_GivenTheRecordOfAnInlinedProcedure_ThenItsPopLeavesTheOuterOneLinked() {
    var f = new Frame();
    var inner = f.Record.Parent!.InsertAt(1, new IrAlloca(IrType.Ptr) { Count = 3, IsUnwindRecord = true });
    var innerCell = f.B.Gep(inner, new IrConstantInt(IrType.I32, 2), IrType.I16);
    f.B.Store(Word(1), f.First);
    f.Push();
    f.B.Store(Word(3), innerCell);
    f.B.Store(Word(4), innerCell);
    f.Void("rt_unwind_push", inner);
    f.Raise();
    f.Pop();
    f.B.Store(Word(2), f.First);
    f.Raise();
    f.Pop();
    f.B.Ret();

    f.Run();

    Assert.That((f.Stores(f.First), f.Stores(innerCell)), Is.EqualTo((2, 1)));
  }

  [Test]
  public void Run_GivenACellPassedByReference_ThenOnlyTheOtherOneIsTouched() {
    var f = new Frame();
    f.B.Store(Word(1), f.First);
    f.B.Store(Word(1), f.Second);
    f.Push();
    f.Void("callee", f.First);
    f.Void("rt_print_i16", f.B.Load(IrType.I16, f.First));
    f.Void("rt_print_i16", f.B.Load(IrType.I16, f.Second));
    f.B.Ret();

    f.Run();

    Assert.That((f.Loads(f.First), f.Loads(f.Second)), Is.EqualTo((1, 0)));
  }

  [Test]
  public void Run_GivenAnAccessThatReachesIntoTheNextCell_ThenNeitherIsTouched() {
    var f = new Frame();
    f.Push();
    f.B.Store(Word(1), f.Second);
    f.B.Store(new IrConstantInt(IrType.I32, 0), f.First);
    f.B.Store(Word(1), f.Second);
    f.Raise();
    f.B.Ret();

    Assert.That(f.Run(), Is.Zero);
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void Run_GivenControlTheGraphDoesNotShow_ThenNothingChanges(bool handler, bool asm) {
    var f = new Frame();
    f.Push();
    f.B.Store(Word(1), f.First);
    f.B.Store(Word(2), f.First);
    if (asm)
      {
      f.B.Block!.Append(new IrInlineAsm("nop"));
      f.Fn.HasInlineAsm = true;
    }
    f.B.Ret();
    f.Fn.HasErrorHandler = handler;

    Assert.That(UnwindCellResidency.Run(f.Fn), Is.Zero);
  }
}
