using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>Global value numbering: redundant pure computations and unchanged loads use dominating leaders.</summary>
[TestFixture]
public sealed class GvnTests {

  private static int Count<T>(IrFunction fn) => fn.AllInstructions.OfType<T>().Count();

  /// <summary>
  /// A straight run of thousands of blocks is a dominator tree thousands of levels deep. The walk recursed
  /// once per level and overflowed the stack (which kills the process, so without the fix this takes the
  /// test host down); it runs here on a 256 KiB thread.
  /// </summary>
  [Test]
  public void Run_OverAChainOfTenThousandBlocks_DoesNotRecursePerBlock() {
    const int blocks = 10_000;
    var x = new IrArgument(IrType.I32, 0, "x");
    var fn = new IrFunction("chain", IrType.I32, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var sum = b.Mul(x, x);
    for (var i = 1; i <= blocks; ++i) {
      var next = fn.CreateBlock($"b{i}");
      b.Br(next);
      b.Position(next);
      sum = b.Add(sum, b.Mul(x, x));
    }
    b.Ret(sum);

    var removed = 0;
    var runner = new Thread(() => removed = Gvn.Run(fn), 256 * 1024);
    runner.Start();
    runner.Join();

    Assert.That(removed, Is.EqualTo(blocks));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_EliminatesRedundantComputationWithinABlock() {
    // %a = mul x,x ; %b = mul x,x ; ret a + b  ->  b folds into a
    var x = new IrArgument(IrType.I32, 0, "x");
    var fn = new IrFunction("f", IrType.I32, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var a = b.Mul(x, x);
    var dup = b.Mul(x, x);
    b.Ret(b.Add(a, dup));

    var removed = Gvn.Run(fn);

    Assert.That(removed, Is.EqualTo(1));
    Assert.That(Count<IrBinary>(fn), Is.EqualTo(2));       // one mul + the add
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_RecognisesCommutativeOperands() {
    // add x,y and add y,x are congruent
    var x = new IrArgument(IrType.I32, 0, "x");
    var y = new IrArgument(IrType.I32, 1, "y");
    var fn = new IrFunction("f", IrType.I32, [x, y]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var s1 = b.Add(x, y);
    var s2 = b.Add(y, x);
    b.Ret(b.Add(s1, s2));

    Gvn.Run(fn);

    Assert.That(Count<IrBinary>(fn), Is.EqualTo(2));       // one add(x,y) + the outer add
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_EliminatesRedundancyAcrossDominatingBlocks() {
    // %a = add x,1 in entry; %b = add x,1 in a block entry dominates -> b folds into a
    var x = new IrArgument(IrType.I32, 0, "x");
    var c = new IrArgument(IrType.I1, 1, "c");
    var fn = new IrFunction("f", IrType.I32, [x, c]);
    var entry = fn.CreateBlock("entry");
    var t = fn.CreateBlock("t");
    var e = fn.CreateBlock("e");
    var be = new IrBuilder(entry);
    var a = be.Add(x, IrBuilder.ConstI32(1));
    be.CondBr(c, t, e);
    var bt = new IrBuilder(t);
    var dup = bt.Add(x, IrBuilder.ConstI32(1));            // congruent with a, dominated by entry
    bt.Ret(dup);
    new IrBuilder(e).Ret(a);

    var removed = Gvn.Run(fn);

    Assert.That(removed, Is.EqualTo(1));
    Assert.That(Count<IrBinary>(fn), Is.EqualTo(1));       // only entry's add remains
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_MergesTwoCallsToAPureRuntimeEntry() {
    // SQR(x) twice is one computation: llvm.sqrt takes a float by value, touches no memory and
    // answers the same for the same bits, so the second call is redundant.
    var x = new IrArgument(IrType.F64, 0, "x");
    var fn = new IrFunction("f", IrType.F64, [x]);
    var sqrt = new IrFunction("llvm.sqrt.f64", IrType.F64, [new IrArgument(IrType.F64, 0)]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = b.Call(IrType.F64, sqrt, x);
    var second = b.Call(IrType.F64, sqrt, x);
    b.Ret(b.Binary(IrBinaryOp.FAdd, first, second));

    Assert.That(Gvn.Run(fn), Is.EqualTo(1));
    Assert.That(Count<IrCall>(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  /// <summary>Two LENs of one string's descriptor over the same memory are one read.</summary>
  [Test]
  public void Run_MergesTwoBorrowedLengthsOfOneHandle() {
    var s = new IrArgument(IrType.Ptr, 0, "s");
    var fn = new IrFunction("f", IrType.I32, [s]);
    var borrow = new IrFunction("rt_str_len_borrow", IrType.I32, [new IrArgument(IrType.Ptr, 0)]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = b.Call(IrType.I32, borrow, s);
    var second = b.Call(IrType.I32, borrow, s);
    b.Ret(b.Add(first, second));

    Assert.That(Gvn.Run(fn), Is.EqualTo(1));
    Assert.That(Count<IrCall>(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  /// <summary>...but not across a release, which is a new memory version: the second read stands.</summary>
  [Test]
  public void Run_DoesNotMergeBorrowedLengthsAcrossARelease() {
    var s = new IrArgument(IrType.Ptr, 0, "s");
    var t = new IrArgument(IrType.Ptr, 1, "t");
    var fn = new IrFunction("f", IrType.I32, [s, t]);
    var borrow = new IrFunction("rt_str_len_borrow", IrType.I32, [new IrArgument(IrType.Ptr, 0)]);
    var free = new IrFunction("rt_str_free", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = b.Call(IrType.I32, borrow, s);
    b.Call(IrType.Void, free, t);
    var second = b.Call(IrType.I32, borrow, s);
    b.Ret(b.Add(first, second));

    Gvn.Run(fn);
    Assert.That(fn.AllInstructions.OfType<IrCall>().Count(call => ReferenceEquals(call.Callee, borrow)), Is.EqualTo(2));
  }

  [Test]
  public void Run_DoesNotMergeCallsToDefinitionNamedLikeIntrinsic() {
    var input = new IrArgument(IrType.F64, 0, "input");
    var intrinsicNamedDefinition = new IrFunction("llvm.sin.f64", IrType.F64, [input]);
    new IrBuilder(intrinsicNamedDefinition.CreateBlock("entry")).Ret(input);
    var x = new IrArgument(IrType.F64, 0, "x");
    var fn = new IrFunction("f", IrType.F64, [x]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = b.Call(IrType.F64, intrinsicNamedDefinition, x);
    var second = b.Call(IrType.F64, intrinsicNamedDefinition, x);
    b.Ret(b.Binary(IrBinaryOp.FAdd, first, second));

    Assert.That(Gvn.Run(fn), Is.EqualTo(0));
    Assert.That(Count<IrCall>(fn), Is.EqualTo(2));
  }

  [Test]
  public void Run_DoesNotMergeTwoCallsToAStringRuntimeEntry() {
    // the boundary that keeps the purity list honest: rt_str_len looks like a pure read and is not
    // one - the DOS entry FREES the handle it is given, so merging two of them would free one block
    // twice. Nothing outside the checked list is numbered.
    var p = new IrArgument(IrType.Ptr, 0, "p");
    var fn = new IrFunction("f", IrType.I32, [p]);
    var len = new IrFunction("rt_str_len", IrType.I32, [new IrArgument(IrType.Ptr, 0)]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var first = b.Call(IrType.I32, len, p);
    var second = b.Call(IrType.I32, len, p);
    b.Ret(b.Add(first, second));

    Assert.That(Gvn.Run(fn), Is.EqualTo(0));
    Assert.That(Count<IrCall>(fn), Is.EqualTo(2));
  }

  [Test]
  public void Run_DoesNotMergeAcrossNonDominatingBlocks() {
    // identical adds on two sibling arms: neither dominates the other -> both survive
    var x = new IrArgument(IrType.I32, 0, "x");
    var c = new IrArgument(IrType.I1, 1, "c");
    var fn = new IrFunction("f", IrType.I32, [x, c]);
    var entry = fn.CreateBlock("entry");
    var t = fn.CreateBlock("t");
    var e = fn.CreateBlock("e");
    new IrBuilder(entry).CondBr(c, t, e);
    var bt = new IrBuilder(t);
    bt.Ret(bt.Add(x, IrBuilder.ConstI32(1)));
    var bel = new IrBuilder(e);
    bel.Ret(bel.Add(x, IrBuilder.ConstI32(1)));

    var removed = Gvn.Run(fn);

    Assert.That(removed, Is.EqualTo(0));
    Assert.That(Count<IrBinary>(fn), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_EliminatesDominatedLoadAcrossNonAliasingStore() {
    var fn = new IrFunction("f", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var tail = fn.CreateBlock("tail");
    var b = new IrBuilder(entry);
    var observed = b.Alloca(IrType.I16);
    var other = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 3), observed);
    var first = b.Load(IrType.I16, observed);
    b.Store(IrBuilder.ConstInt(IrType.I16, 9), other);
    b.Br(tail);
    b.Position(tail);
    var second = b.Load(IrType.I16, observed);
    b.Ret(b.Add(first, second));

    var removed = Gvn.Run(fn);

    Assert.That(removed, Is.EqualTo(1));
    Assert.That(Count<IrLoad>(fn), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_DoesNotMergeLoadsAcrossAliasingStore() {
    var fn = new IrFunction("f", IrType.I16);
    var entry = fn.CreateBlock("entry");
    var tail = fn.CreateBlock("tail");
    var b = new IrBuilder(entry);
    var observed = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 3), observed);
    var first = b.Load(IrType.I16, observed);
    b.Store(IrBuilder.ConstInt(IrType.I16, 9), observed);
    b.Br(tail);
    b.Position(tail);
    var second = b.Load(IrType.I16, observed);
    b.Ret(b.Add(first, second));

    var removed = Gvn.Run(fn);

    Assert.That(removed, Is.Zero);
    Assert.That(Count<IrLoad>(fn), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  [Test]
  public void Run_DoesNotMergeLoadsAcrossOpaqueCall() {
    var fn = new IrFunction("f", IrType.I16);
    var opaque = new IrFunction("opaque", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var observed = b.Alloca(IrType.I16);
    b.Store(IrBuilder.ConstInt(IrType.I16, 3), observed);
    var first = b.Load(IrType.I16, observed);
    b.Call(IrType.Void, opaque);
    var second = b.Load(IrType.I16, observed);
    b.Ret(b.Add(first, second));

    var removed = Gvn.Run(fn);

    Assert.That(removed, Is.Zero);
    Assert.That(Count<IrLoad>(fn), Is.EqualTo(2));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }
}
