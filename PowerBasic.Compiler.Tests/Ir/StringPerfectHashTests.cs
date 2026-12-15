using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StringPerfectHashTests {

  [TestCase(false)]
  [TestCase(true)]
  public void StaticKeywords_GivenDistinctCharacters_ThenOnlyTheVerifiedArmCanMatch(bool duplicate) {
    var module = new IrModule("keywords");
    var dup = module.AddFunction(new IrFunction("rt_str_dup", IrType.Ptr, [new IrArgument(IrType.Ptr, 0)]));
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var compare = module.AddFunction(new IrFunction("rt_str_compare", IrType.I32,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]));
    var handle = new IrArgument(IrType.Ptr, 0);
    var fn = module.AddFunction(new IrFunction("lookup", IrType.I16, [handle]));
    string[] words = ["end", "for", "get", duplicate ? "end" : "hex"];
    var tests = words.Select((_, i) => fn.CreateBlock($"test.{i}")).ToArray();
    var hits = words.Select((_, i) => fn.CreateBlock($"hit.{i}")).ToArray();
    var miss = fn.CreateBlock("miss");
    miss.Append(new IrRet(new IrConstantInt(IrType.I16, -1)));

    for (var i = 0; i < words.Length; ++i) {
      var bytes = System.Text.Encoding.ASCII.GetBytes(words[i]);
      var block = tests[i];
      var copy = block.Append(new IrCall(IrType.Ptr, dup, [handle]));
      var constant = block.Append(new IrCall(IrType.Ptr, literal,
        [module.AddStringConstant(bytes), new IrConstantInt(IrType.I32, bytes.Length)]));
      var answer = block.Append(new IrCall(IrType.I32, compare, [copy, constant]));
      var equal = block.Append(new IrCmp(IrCmpPred.Eq, answer, new IrConstantInt(IrType.I32, 0)));
      block.Append(new IrCondBr(equal, hits[i], i + 1 == words.Length ? miss : tests[i + 1]));
      hits[i].Append(new IrRet(new IrConstantInt(IrType.I16, i)));
    }

    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    Assert.That(StaticSearchRecognition.Run(module), Is.EqualTo(duplicate ? 0 : 1));
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    if (duplicate) {
      Assert.That(fn.AllInstructions.OfType<IrSwitch>(), Is.Empty);
      return;
    }

    var dispatch = (IrSwitch)fn.Entry!.Terminator!;
    Assert.Multiple(() => {
      Assert.That(dispatch.DefaultTarget, Is.SameAs(miss));
      Assert.That(dispatch.Cases.Select(arm => arm.Target), Is.EquivalentTo(tests));
      Assert.That(fn.Entry.Instructions.OfType<IrCall>().Any(call =>
        call.Callee is IrFunction { Name: "rt_str_char_at" }), Is.True);
      for (var i = 0; i < words.Length; ++i) {
        var branch = (IrCondBr)tests[i].Terminator!;
        Assert.That(branch.IfTrue, Is.SameAs(hits[i]));
        Assert.That(branch.IfFalse, Is.SameAs(miss));
        Assert.That(tests[i].Instructions.OfType<IrCall>().Count(), Is.EqualTo(3));
      }
    });
  }
}
