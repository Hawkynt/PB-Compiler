using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0290 loop-temporary reuse: allocation lifetime, escape and fresh-zero proofs.</summary>
[TestFixture]
public sealed class O0290LoopTemporaryReuseTests {

  [Test]
  public void Run_GivenPrivateFullyInitializedArrayHeapTemporary_ThenAllocatesOnceAroundTheLoop() {
    var fixture = BuildLoop(readBeforeWrite: false, escape: false, allocationBytes: 2, readType: IrType.I16);

    var changed = LoopTemporaryReuse.Run(fixture.Function);

    Assert.Multiple(() => {
      Assert.That(changed, Is.EqualTo(1));
      Assert.That(fixture.Allocation.Parent, Is.SameAs(fixture.Preheader));
      Assert.That(fixture.Free.Parent, Is.SameAs(fixture.Exit));
      Assert.That(fixture.Body.Instructions.OfType<IrCall>(), Is.Empty);
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenReadBeforeOverwrite_ThenFreshZeroSemanticsPreventReuse() {
    var fixture = BuildLoop(readBeforeWrite: true, escape: false, allocationBytes: 2, readType: IrType.I16);

    Assert.Multiple(() => {
      Assert.That(LoopTemporaryReuse.Run(fixture.Function), Is.Zero);
      Assert.That(fixture.Allocation.Parent, Is.SameAs(fixture.Body));
      Assert.That(fixture.Free.Parent, Is.SameAs(fixture.Body));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenOnlyPartOfAReadIsOverwritten_ThenFreshZeroSemanticsPreventReuse() {
    var fixture = BuildLoop(readBeforeWrite: false, escape: false, allocationBytes: 4, readType: IrType.I32,
      storedType: IrType.I16);

    Assert.That(LoopTemporaryReuse.Run(fixture.Function), Is.Zero);
    Assert.That(fixture.Allocation.Parent, Is.SameAs(fixture.Body));
    Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
  }

  [Test]
  public void Run_GivenPointerPassedToAnotherCall_ThenTheTemporaryIsNotProvenPrivate() {
    var fixture = BuildLoop(readBeforeWrite: false, escape: true, allocationBytes: 2, readType: IrType.I16);

    Assert.Multiple(() => {
      Assert.That(LoopTemporaryReuse.Run(fixture.Function), Is.Zero);
      Assert.That(fixture.Allocation.Parent, Is.SameAs(fixture.Body));
      Assert.That(fixture.Free.Parent, Is.SameAs(fixture.Body));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenLoweredRedimEraseInsideFor_ThenMatchesTheRealForAndConstantExtentShape() {
    const string source = """
      FOR i% = 1 TO 4
        REDIM a%(0 TO 0)
        a%(0) = i%
        x% = a%(0)
        ERASE a%
      NEXT i%
      END
      """;
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var module = IrLowering.TryLowerModule(Binder.Bind(unit, Dialect.Pb35));

    Assert.That(module, Is.Not.Null);
    var function = module!.Functions.Single(fn => fn.Name == "main");
    Mem2Reg.Run(function);
    var allocation = function.AllInstructions.OfType<IrCall>()
      .Single(call => call.Callee is IrFunction { Name: "rt_arr_alloc" });
    // REDIM releases what the array held before as well; the ERASE releases this allocation
    var free = function.AllInstructions.OfType<IrCall>()
      .Single(call => call.Callee is IrFunction { Name: "rt_arr_free" } && ReferenceEquals(call.GetOperand(1), allocation));

    var changed = LoopTemporaryReuse.Run(function);

    Assert.Multiple(() => {
      Assert.That(changed, Is.EqualTo(1));
      Assert.That(allocation.Parent, Is.Not.Null);
      Assert.That(free.Parent, Is.Not.Null.And.Not.SameAs(allocation.Parent));
      Assert.That(allocation.GetOperand(1), Is.InstanceOf<IrConstantInt>());
      Assert.That(((IrConstantInt)allocation.GetOperand(1)).Value, Is.EqualTo(2));
      Assert.That(free.GetOperand(2), Is.InstanceOf<IrConstantInt>());
      Assert.That(((IrConstantInt)free.GetOperand(2)).Value, Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(false, 1)]
  [TestCase(true, 0)]
  public void Run_GivenArrayLifetimeSpansStraightLineBlocks_ThenRequiresCurrentTripWrites(bool readFirst,
      int expected) {
    var fixture = BuildLoop(readBeforeWrite: readFirst, escape: false, allocationBytes: 2,
      readType: IrType.I16, splitLifetime: true);
    var oldFreeBlock = fixture.Free.Parent;

    Assert.Multiple(() => {
      Assert.That(LoopTemporaryReuse.Run(fixture.Function), Is.EqualTo(expected));
      Assert.That(fixture.Allocation.Parent, Is.SameAs(expected == 1 ? fixture.Preheader : fixture.Body));
      Assert.That(fixture.Free.Parent, Is.SameAs(expected == 1 ? fixture.Exit : oldFreeBlock));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [TestCase(false, false, 1)]
  [TestCase(true, false, 0)]
  [TestCase(false, true, 0)]
  public void Run_GivenStringTemporary_ThenOnlyInvariantBorrowedLifetimeIsReused(bool variant,
      bool consumes, int expected) {
    var function = new IrFunction("f", IrType.Void, [new IrArgument(IrType.I32, 0)]);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    counter.AddIncoming(new IrConstantInt(IrType.I32, 1), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I32, 4)), body, exit);

    var make = new IrFunction("rt_str_space", IrType.Ptr, [new IrArgument(IrType.I32, 0)]);
    var read = new IrFunction(consumes ? "rt_str_len" : "rt_str_len_borrow", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]);
    var free = new IrFunction("rt_str_free", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var bb = new IrBuilder(body);
    var allocation = bb.Call(IrType.Ptr, make, variant ? counter : function.Parameters[0]);
    var observation = bb.Call(IrType.I32, read, allocation);
    var release = consumes ? null : bb.Call(IrType.Void, free, allocation);
    var next = bb.Add(counter, new IrConstantInt(IrType.I32, 1));
    bb.Br(header);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret();

    Assert.Multiple(() => {
      Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
      Assert.That(allocation.Parent, Is.SameAs(expected == 1 ? preheader : body));
      Assert.That(observation.Parent, Is.SameAs(body));
      if (release is not null)
        Assert.That(release.Parent, Is.SameAs(expected == 1 ? exit : body));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
      Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
    });
  }

  [TestCase(1, false, 1, false)]
  [TestCase(1, false, 1, true)]
  [TestCase(4, false, 1, false)]
  [TestCase(4, false, 1, true)]
  [TestCase(0, false, 0, false)]
  [TestCase(0, false, 0, true)]
  [TestCase(4, true, 1, false)]
  [TestCase(4, true, 1, true)]
  public void Run_GivenChangingFillByte_ThenOnlyStablePositiveLengthIsRefilled(int length,
      bool changingLength, int expected, bool file) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.Void));
    var make = module.AddFunction(new IrFunction("rt_str_string", IrType.Ptr,
      [new IrArgument(IrType.I32, 0), new IrArgument(IrType.I32, 1)]));
    var print = module.AddFunction(new IrFunction(file ? "rt_fprint_strvar" : "rt_print_strvar", IrType.Void,
      file ? [new IrArgument(IrType.I32, 0), new IrArgument(IrType.Ptr, 1)] : [new IrArgument(IrType.Ptr, 0)]));
    var fileNumber = IrBuilder.ConstI32(1);
    var viewName = file ? "rt_fprint_strview" : "rt_print_strview";
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    counter.AddIncoming(IrBuilder.ConstI32(65), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, IrBuilder.ConstI32(68)), body, exit);
    var bb = new IrBuilder(body);
    IrValue[] arguments = [changingLength ? counter : IrBuilder.ConstI32(length), counter];
    var allocation = bb.Call(IrType.Ptr, make, arguments);
    IrValue[] printArguments = file ? [fileNumber, allocation] : [allocation];
    bb.Call(IrType.Void, print, printArguments);
    var next = bb.Add(counter, IrBuilder.ConstI32(1));
    bb.Br(header);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret();

    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
    if (expected == 1 && changingLength) {
      Assert.Multiple(() => {
        Assert.That(preheader.Instructions.OfType<IrCall>(), Is.Empty);
        var reuse = body.Instructions.OfType<IrCall>().First();
        Assert.That(((IrFunction)reuse.Callee).Name, Is.EqualTo("rt_str_reuse_fill"));
        Assert.That(reuse.GetOperand(1), Is.InstanceOf<IrPhi>());
        Assert.That(((IrPhi)reuse.GetOperand(1)).IncomingFrom(body), Is.SameAs(reuse));
        Assert.That(reuse.GetOperand(2), Is.SameAs(counter));
        var view = body.Instructions.OfType<IrCall>().Last();
        Assert.That(((IrFunction)view.Callee).Name, Is.EqualTo(viewName));
        Assert.That(view.GetOperand(file ? 2 : 1), Is.SameAs(reuse));
        if (file)
          Assert.That(view.GetOperand(1), Is.SameAs(fileNumber));
        Assert.That(exit.Instructions.OfType<IrCall>().Single().GetOperand(1), Is.SameAs(reuse.GetOperand(1)));
      });
    } else if (expected == 1) {
      Assert.Multiple(() => {
        Assert.That(preheader.Instructions.OfType<IrCall>().Count(), Is.EqualTo(1));
        Assert.That(body.Instructions.OfType<IrCall>().Select(c => ((IrFunction)c.Callee).Name),
          Is.EqualTo(new[] { "rt_str_refill", viewName }));
        Assert.That(body.Instructions.OfType<IrCall>().First().GetOperand(2), Is.SameAs(counter));
        Assert.That(exit.Instructions.OfType<IrCall>().Single().Callee,
          Is.SameAs(module.FindFunction("rt_str_free")));
      });
    } else
      Assert.That(allocation.Parent, Is.SameAs(body));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
  }

  [TestCase(true, 1)]
  [TestCase(false, 0)]
  public void Run_GivenBranchingArrayLifetime_ThenEveryPathMustCoverTheRead(bool writesBothPaths, int expected) {
    var allocate = new IrFunction("rt_arr_alloc", IrType.FarPtr, [new IrArgument(IrType.I32, 0)]);
    var free = new IrFunction("rt_arr_free", IrType.Void,
      [new IrArgument(IrType.FarPtr, 0), new IrArgument(IrType.I32, 1)]);
    var function = new IrFunction("f", IrType.Void);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var entry = function.CreateBlock("work.entry");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var latch = function.CreateBlock("latch");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 1), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, 4)), entry, exit);
    var be = new IrBuilder(entry);
    var allocation = be.Call(IrType.FarPtr, allocate, IrBuilder.ConstI32(2));
    be.CondBr(be.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, 2)), left, right);
    var bl = new IrBuilder(left);
    bl.Store(counter, allocation);
    bl.Br(latch);
    var br = new IrBuilder(right);
    if (writesBothPaths)
      br.Store(new IrConstantInt(IrType.I16, 7), allocation);
    br.Br(latch);
    var bb = new IrBuilder(latch);
    bb.Load(IrType.I16, allocation);
    var release = bb.Call(IrType.Void, free, allocation, IrBuilder.ConstI32(2));
    var next = bb.Add(counter, new IrConstantInt(IrType.I16, 1));
    bb.Br(header);
    counter.AddIncoming(next, latch);
    new IrBuilder(exit).Ret();

    Assert.Multiple(() => {
      Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
      Assert.That(allocation.Parent, Is.SameAs(expected == 1 ? preheader : entry));
      Assert.That(release.Parent, Is.SameAs(expected == 1 ? exit : latch));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(true, false, 1)]
  [TestCase(false, false, 0)]
  [TestCase(true, true, 0)]
  public void Run_GivenPointerElements_ThenOnlyWholeElementWritesEstablishCoverage(
      bool overwrite, bool mixedByteAccess, int expected) {
    var function = new IrFunction("f", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var allocate = new IrFunction("rt_arr_alloc_ptr", IrType.FarPtr, [new IrArgument(IrType.I32, 0)]);
    var free = new IrFunction("rt_arr_free_ptr", IrType.Void,
      [new IrArgument(IrType.FarPtr, 0), new IrArgument(IrType.I32, 1)]);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    counter.AddIncoming(IrBuilder.ConstI32(1), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, IrBuilder.ConstI32(4)), body, exit);
    var bb = new IrBuilder(body);
    var allocation = bb.Call(IrType.FarPtr, allocate, IrBuilder.ConstI32(2));
    var element = bb.Gep(allocation, IrBuilder.ConstI32(1), IrType.Ptr);
    if (overwrite)
      bb.Store(function.Parameters[0], element);
    if (mixedByteAccess)
      bb.Store(new IrConstantInt(IrType.I8, 1), allocation);
    bb.Load(IrType.Ptr, element);
    var release = bb.Call(IrType.Void, free, allocation, IrBuilder.ConstI32(2));
    var next = bb.Add(counter, IrBuilder.ConstI32(1));
    bb.Br(header);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret();

    Assert.Multiple(() => {
      Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
      Assert.That(allocation.Parent, Is.SameAs(expected == 1 ? preheader : body));
      Assert.That(release.Parent, Is.SameAs(expected == 1 ? exit : body));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenConditionalFill_ThenSkippedPathRetainsCapacity(bool changingLength) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.Void));
    var make = module.AddFunction(new IrFunction("rt_str_string", IrType.Ptr,
      [new IrArgument(IrType.I32, 0), new IrArgument(IrType.I32, 1)]));
    var print = module.AddFunction(new IrFunction("rt_print_strvar", IrType.Void,
      [new IrArgument(IrType.Ptr, 0)]));
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var entry = function.CreateBlock("entry");
    var fill = function.CreateBlock("fill");
    var latch = function.CreateBlock("latch");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    counter.AddIncoming(IrBuilder.ConstI32(1), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, IrBuilder.ConstI32(4)), entry, exit);
    var be = new IrBuilder(entry);
    be.CondBr(be.Cmp(IrCmpPred.Sgt, counter, IrBuilder.ConstI32(2)), fill, latch);
    var bf = new IrBuilder(fill);
    var allocation = bf.Call(IrType.Ptr, make,
      changingLength ? counter : IrBuilder.ConstI32(3), IrBuilder.ConstI32(88));
    bf.Call(IrType.Void, print, allocation);
    bf.Br(latch);
    var bl = new IrBuilder(latch);
    var next = bl.Add(counter, IrBuilder.ConstI32(1));
    bl.Br(header);
    counter.AddIncoming(next, latch);
    new IrBuilder(exit).Ret();

    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(1));
    var reuse = fill.Instructions.OfType<IrCall>().First();
    var capacity = (IrPhi)reuse.GetOperand(1);
    var joined = (IrPhi)capacity.IncomingFrom(latch)!;
    Assert.Multiple(() => {
      Assert.That(preheader.Instructions.OfType<IrCall>(), Is.Empty);
      Assert.That(capacity.IncomingFrom(preheader), Is.InstanceOf<IrNullPtr>());
      Assert.That(joined.IncomingFrom(entry), Is.SameAs(capacity));
      Assert.That(joined.IncomingFrom(fill), Is.SameAs(reuse));
      Assert.That(exit.Instructions.OfType<IrCall>().Single().GetOperand(1), Is.SameAs(capacity));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenIntegerStrTemporary_ThenFormatsIntoPrivateCapacity(bool file) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.Void));
    var make = module.AddFunction(new IrFunction("rt_str_from_i16", IrType.Ptr,
      [new IrArgument(IrType.I16, 0)]));
    var print = module.AddFunction(new IrFunction(file ? "rt_fprint_strvar" : "rt_print_strvar", IrType.Void,
      file ? [new IrArgument(IrType.I32, 0), new IrArgument(IrType.Ptr, 1)] : [new IrArgument(IrType.Ptr, 0)]));
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, -12), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, 12)), body, exit);
    var bb = new IrBuilder(body);
    var allocation = bb.Call(IrType.Ptr, make, counter);
    IrValue[] printArguments = file ? [IrBuilder.ConstI32(1), allocation] : [allocation];
    bb.Call(IrType.Void, print, printArguments);
    var next = bb.Add(counter, new IrConstantInt(IrType.I16, 1));
    bb.Br(header);
    counter.AddIncoming(next, body);
    new IrBuilder(exit).Ret();

    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(1));
    var calls = body.Instructions.OfType<IrCall>().ToList();
    var reuse = calls[0];
    Assert.Multiple(() => {
      Assert.That(calls.Select(call => ((IrFunction)call.Callee).Name),
        Is.EqualTo(new[] { "rt_str_reuse_i32", "rt_str_len_borrow", file ? "rt_fprint_strview" : "rt_print_strview" }));
      Assert.That(reuse.GetOperand(1), Is.InstanceOf<IrPhi>());
      Assert.That(reuse.GetOperand(2), Is.InstanceOf<IrCast>());
      Assert.That(calls[1].GetOperand(1), Is.SameAs(reuse));
      Assert.That(calls[2].GetOperand(file ? 4 : 3), Is.SameAs(calls[1]));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
      Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
    });
  }

  [TestCase(true, 1)]
  [TestCase(false, 0)]
  public void Run_GivenConditionalArray_ThenAllocateOnlyOnFirstVisitedPath(bool overwrite, int expected) {
    var function = new IrFunction("f", IrType.Void);
    var allocate = new IrFunction("rt_arr_alloc", IrType.FarPtr, [new IrArgument(IrType.I32, 0)]);
    var free = new IrFunction("rt_arr_free", IrType.Void,
      [new IrArgument(IrType.FarPtr, 0), new IrArgument(IrType.I32, 1)]);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var entry = function.CreateBlock("entry");
    var work = function.CreateBlock("work");
    var latch = function.CreateBlock("latch");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    counter.AddIncoming(IrBuilder.ConstI32(1), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, IrBuilder.ConstI32(4)), entry, exit);
    var be = new IrBuilder(entry);
    be.CondBr(be.Cmp(IrCmpPred.Sgt, counter, IrBuilder.ConstI32(2)), work, latch);
    var bw = new IrBuilder(work);
    var allocation = bw.Call(IrType.FarPtr, allocate, IrBuilder.ConstI32(4));
    if (overwrite)
      bw.Store(counter, allocation);
    bw.Load(IrType.I32, allocation);
    var release = bw.Call(IrType.Void, free, allocation, IrBuilder.ConstI32(4));
    bw.Br(latch);
    var bl = new IrBuilder(latch);
    var next = bl.Add(counter, IrBuilder.ConstI32(1));
    bl.Br(header);
    counter.AddIncoming(next, latch);
    new IrBuilder(exit).Ret();

    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
    if (overwrite) {
      Assert.Multiple(() => {
        Assert.That(allocation.Parent!.Predecessors.Single().Terminator, Is.InstanceOf<IrCondBr>());
        Assert.That(release.Parent!.Predecessors.Single(), Is.SameAs(exit));
        Assert.That(exit.Terminator, Is.InstanceOf<IrCondBr>());
        Assert.That(preheader.Instructions.OfType<IrCall>(), Is.Empty);
        Assert.That(header.Phis.Any(phi => phi.Type.Equals(IrType.I1)), Is.True);
      });
    } else {
      Assert.That(allocation.Parent, Is.SameAs(work));
      Assert.That(release.Parent, Is.SameAs(work));
    }
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
  }

  [TestCase(false, false, 1)]
  [TestCase(true, false, 1)]
  [TestCase(true, true, 0)]
  public void Run_GivenLiteralPrefixAndIntegerStr_ThenOnlyPrivateResultsAreReused(
      bool assigned, bool escapes, int expected) {
    var module = new IrModule("test");
    var function = module.AddFunction(new IrFunction("f", IrType.Void));
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var make = module.AddFunction(new IrFunction("rt_str_from_i16", IrType.Ptr,
      [new IrArgument(IrType.I16, 0)]));
    var concat = module.AddFunction(new IrFunction("rt_str_concat", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]));
    var duplicate = module.AddFunction(new IrFunction("rt_str_dup", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0)]));
    var free = module.AddFunction(new IrFunction("rt_str_free", IrType.Void,
      [new IrArgument(IrType.Ptr, 0)]));
    var print = module.AddFunction(new IrFunction("rt_print_strvar", IrType.Void,
      [new IrArgument(IrType.Ptr, 0)]));
    var bytes = module.AddStringConstant([(byte)'r', (byte)'o', (byte)'w', (byte)' ']);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 8), preheader);
    var previous = assigned ? header.AppendPhi(new IrPhi(IrType.Ptr)) : null;
    previous?.AddIncoming(new IrNullPtr(), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, 12)), body, exit);
    var bb = new IrBuilder(body);
    var prefix = bb.Call(IrType.Ptr, literal, bytes, IrBuilder.ConstI32(4));
    var number = bb.Call(IrType.Ptr, make, counter);
    var result = bb.Call(IrType.Ptr, concat, prefix, number);
    if (previous is not null) {
      bb.Call(IrType.Void, free, previous);
      previous.AddIncoming(result, body);
      bb.Call(IrType.Void, print, bb.Call(IrType.Ptr, duplicate, result));
    } else
      bb.Call(IrType.Void, print, result);
    var next = bb.Add(counter, new IrConstantInt(IrType.I16, 1));
    bb.Br(header);
    counter.AddIncoming(next, body);
    var bx = new IrBuilder(exit);
    if (previous is not null) {
      if (escapes)
        bx.Call(IrType.Void, print, bx.Call(IrType.Ptr, duplicate, previous));
      bx.Call(IrType.Void, free, previous);
    }
    bx.Ret();

    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
    if (expected == 1) {
      var calls = body.Instructions.OfType<IrCall>().ToList();
      Assert.Multiple(() => {
        Assert.That(calls.Select(call => ((IrFunction)call.Callee).Name),
          Is.EqualTo(new[] { "rt_str_reuse_prefix_i32", "rt_str_len_borrow", "rt_print_strview" }));
        Assert.That(calls[0].GetOperand(3), Is.SameAs(bytes));
        Assert.That(exit.Instructions.OfType<IrCall>().Single().Callee, Is.SameAs(free));
      });
    } else
      Assert.That(result.Parent, Is.SameAs(body));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
  }

  [Test]
  public void Run_GivenLoweredLiteralPrefixAssignment_ThenReusesTheRealForLoop() {
    const string source = """
      DIM i%, line$
      FOR i% = 8 TO 12
        line$ = "row " + STR$(i%)
        PRINT line$
      NEXT i%
      END
      """;
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var module = IrLowering.TryLowerModule(Binder.Bind(unit, Dialect.Pb35));
    Assert.That(module, Is.Not.Null);
    var function = module!.Functions.Single(fn => fn.Name == "main");
    Mem2Reg.Run(function);
    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(1));
    Assert.That(function.AllInstructions.OfType<IrCall>().Any(call =>
      call.Callee is IrFunction { Name: "rt_str_reuse_prefix_i32" }), Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(true, false, 1)]
  [TestCase(false, false, 0)]
  [TestCase(true, true, 0)]
  public void Run_GivenConditionalMultiBlockArray_ThenProveReleaseAndCoverageOnEveryPath(
      bool writesBothPaths, bool bypassRelease, int expected) {
    var function = new IrFunction("f", IrType.Void);
    var allocate = new IrFunction("rt_arr_alloc", IrType.FarPtr, [new IrArgument(IrType.I32, 0)]);
    var free = new IrFunction("rt_arr_free", IrType.Void,
      [new IrArgument(IrType.FarPtr, 0), new IrArgument(IrType.I32, 1)]);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("header");
    var entry = function.CreateBlock("entry");
    var work = function.CreateBlock("work");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var release = function.CreateBlock("release");
    var latch = function.CreateBlock("latch");
    var exit = function.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I32));
    counter.AddIncoming(IrBuilder.ConstI32(1), preheader);
    bh.CondBr(bh.Cmp(IrCmpPred.Sle, counter, IrBuilder.ConstI32(4)), entry, exit);
    var be = new IrBuilder(entry);
    be.CondBr(be.Cmp(IrCmpPred.Sgt, counter, IrBuilder.ConstI32(1)), work, latch);
    var bw = new IrBuilder(work);
    var allocation = bw.Call(IrType.FarPtr, allocate, IrBuilder.ConstI32(4));
    bw.CondBr(bw.Cmp(IrCmpPred.Sgt, counter, IrBuilder.ConstI32(3)), left, right);
    var bl = new IrBuilder(left);
    bl.Store(counter, allocation);
    bl.Br(release);
    var br = new IrBuilder(right);
    if (writesBothPaths)
      br.Store(counter, allocation);
    br.Br(bypassRelease ? latch : release);
    var bf = new IrBuilder(release);
    bf.Load(IrType.I32, allocation);
    var destroy = bf.Call(IrType.Void, free, allocation, IrBuilder.ConstI32(4));
    bf.Br(latch);
    var bi = new IrBuilder(latch);
    var next = bi.Add(counter, IrBuilder.ConstI32(1));
    bi.Br(header);
    counter.AddIncoming(next, latch);
    new IrBuilder(exit).Ret();

    Assert.That(LoopTemporaryReuse.Run(function), Is.EqualTo(expected));
    if (expected == 1) {
      Assert.That(allocation.Parent!.Predecessors.Single().Terminator, Is.InstanceOf<IrCondBr>());
      Assert.That(destroy.Parent!.Predecessors.Single(), Is.SameAs(exit));
    } else {
      Assert.That(allocation.Parent, Is.SameAs(work));
      Assert.That(destroy.Parent, Is.SameAs(release));
    }
    Assert.That(IrVerifier.Verify(function), Is.Empty);
    Assert.That(LoopTemporaryReuse.Run(function), Is.Zero);
  }

  private static Fixture BuildLoop(bool readBeforeWrite, bool escape, int allocationBytes, IrType readType,
      IrType? storedType = null, bool splitLifetime = false) {
    storedType ??= readType;
    var allocate = new IrFunction("rt_arr_alloc", IrType.FarPtr, [new IrArgument(IrType.I32, 0)]);
    var free = new IrFunction("rt_arr_free", IrType.Void,
      [new IrArgument(IrType.FarPtr, 0), new IrArgument(IrType.I32, 1)]);
    var observe = new IrFunction("observe", IrType.Void, [new IrArgument(IrType.FarPtr, 0)]);
    var function = new IrFunction("f", IrType.Void);
    var preheader = function.CreateBlock("preheader");
    var header = function.CreateBlock("loop.header");
    var body = function.CreateBlock("loop.body");
    var continuation = splitLifetime ? function.CreateBlock("loop.continuation") : body;
    var exit = function.CreateBlock("exit");

    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, 1), preheader);
    var test = bh.Cmp(IrCmpPred.Sle, counter, new IrConstantInt(IrType.I16, 4));
    bh.CondBr(test, body, exit);

    var bb = new IrBuilder(body);
    var allocation = bb.Call(IrType.FarPtr, allocate, new IrConstantInt(IrType.I32, allocationBytes));
    if (escape)
      bb.Call(IrType.Void, observe, allocation);
    if (readBeforeWrite)
      bb.Load(readType, allocation);
    bb.Store(ValueFor(storedType), allocation);
    if (splitLifetime) {
      bb.Br(continuation);
      bb = new IrBuilder(continuation);
    }
    if (!readBeforeWrite)
      bb.Load(readType, allocation);
    var next = bb.Add(counter, new IrConstantInt(IrType.I16, 1));
    var release = bb.Call(IrType.Void, free, allocation, new IrConstantInt(IrType.I32, allocationBytes));
    bb.Br(header);
    counter.AddIncoming(next, continuation);
    new IrBuilder(exit).Ret();

    return new(function, preheader, body, exit, allocation, release);
  }

  private static IrValue ValueFor(IrType type) => type switch {
    { IsInteger: true } => new IrConstantInt(type, 7),
    _ => throw new ArgumentException("the test helper only needs integer stores", nameof(type)),
  };

  private sealed record Fixture(IrFunction Function, IrBasicBlock Preheader, IrBasicBlock Body,
    IrBasicBlock Exit, IrCall Allocation, IrCall Free);
}
