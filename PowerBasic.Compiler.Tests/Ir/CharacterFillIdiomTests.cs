using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class CharacterFillIdiomTests {

  [TestCase(0)]
  [TestCase(255)]
  [TestCase(65)]
  public void Fill_GivenPrivateInvariantCharacterLoop_ThenAllocatesOnce(int code) {
    var (module, fn, preheader, body, text) = Build(code, false, false);

    Assert.That(StringCapacityHoisting.Run(module, includeCharacterFill: true), Is.EqualTo(1));
    var fill = preheader.Instructions.OfType<IrCall>().Single();
    Assert.Multiple(() => {
      Assert.That(fill.Callee.Name, Is.EqualTo("rt_str_string"));
      Assert.That(((IrConstantInt)fill.GetOperand(1)).Value, Is.EqualTo(40));
      Assert.That(((IrConstantInt)fill.GetOperand(2)).Value, Is.EqualTo(code));
      Assert.That(body.Instructions.OfType<IrCall>(), Is.Empty);
      Assert.That(text.IncomingFrom(body), Is.SameAs(text));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(true, false, true)]
  [TestCase(false, true, true)]
  [TestCase(false, false, false)]
  public void Fill_GivenVariantCodeOrReaderOrSizeObjective_ThenKeepsTheOriginal(
      bool variant, bool reader, bool speed) {
    var (module, fn, preheader, body, _) = Build(65, variant, reader);

    Assert.That(StringCapacityHoisting.Run(module, includeCharacterFill: speed), Is.Zero);
    Assert.That(preheader.Instructions.OfType<IrCall>(), Is.Empty);
    Assert.That(body.Instructions.OfType<IrCall>().Count(), Is.GreaterThanOrEqualTo(4));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
  }

  private static (IrModule Module, IrFunction Function, IrBasicBlock Preheader, IrBasicBlock Body, IrPhi Text)
      Build(int code, bool variant, bool reader) {
    var module = new IrModule("fill");
    IrFunction Declare(string name, IrType result, params IrType[] args)
      => module.AddFunction(new IrFunction(name, result, args.Select((type, i) => new IrArgument(type, i))));
    var dup = Declare("rt_str_dup", IrType.Ptr, IrType.Ptr);
    var chr = Declare("rt_str_chr", IrType.Ptr, IrType.I32);
    var concat = Declare("rt_str_concat", IrType.Ptr, IrType.Ptr, IrType.Ptr);
    var free = Declare("rt_str_free", IrType.Void, IrType.Ptr);
    var fn = module.AddFunction(new IrFunction("f", IrType.Ptr));
    var preheader = fn.CreateBlock("pre");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    new IrBuilder(preheader).Br(header);
    var bh = new IrBuilder(header);
    var counter = bh.Phi(IrType.I16);
    var text = bh.Phi(IrType.Ptr);
    bh.CondBr(bh.Cmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 40)), body, exit);
    var bb = new IrBuilder(body);
    if (reader)
      bb.Call(IrType.Void, Declare("observe", IrType.Void, IrType.Ptr), text);
    var borrowed = bb.Call(IrType.Ptr, dup, text);
    var character = bb.Call(IrType.Ptr, chr,
      variant ? bb.Cast(IrCastOp.SExt, counter, IrType.I32) : IrBuilder.ConstI32(code));
    var built = bb.Call(IrType.Ptr, concat, borrowed, character);
    bb.Call(IrType.Void, free, text);
    var next = bb.Add(counter, new IrConstantInt(IrType.I16, 1));
    bb.Br(header);
    counter.AddIncoming(new IrConstantInt(IrType.I16, 0), preheader);
    counter.AddIncoming(next, body);
    text.AddIncoming(new IrNullPtr(), preheader);
    text.AddIncoming(built, body);
    new IrBuilder(exit).Ret(text);
    return (module, fn, preheader, body, text);
  }
}
