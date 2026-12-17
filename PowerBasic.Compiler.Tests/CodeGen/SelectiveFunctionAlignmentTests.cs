using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture]
public sealed class SelectiveFunctionAlignmentTests {

  [TestCase(CpuTier.I8086, CostObjective.Speed, false)]
  [TestCase(CpuTier.I80386, CostObjective.Speed, false)]
  [TestCase(CpuTier.I80486, CostObjective.Balanced, true)]
  [TestCase(CpuTier.Pentium, CostObjective.Speed, true)]
  [TestCase(CpuTier.P6, CostObjective.Size, false)]
  public void Target_GivenTierAndObjective_ThenOnlyProfitableTargetsAlign(
      CpuTier tier, CostObjective objective, bool expected)
    => Assert.That(new TargetCost(tier, objective).AlignHotFunctions, Is.EqualTo(expected));

  [Test]
  public void Analyze_GivenLoopAndSingleCallAndUnreachableCall_ThenOnlyHotCalleesQualify() {
    var module = new IrModule("test");
    var hot = Define(module, "hot");
    var cold = Define(module, "cold");
    var repeated = Define(module, "repeated");
    var caller = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = caller.CreateBlock("entry");
    var loop = caller.CreateBlock("loop");
    var dead = caller.CreateBlock("dead");
    entry.Append(new IrCall(IrType.Void, cold, []));
    entry.Append(new IrCall(IrType.Void, repeated, []));
    entry.Append(new IrCall(IrType.Void, repeated, []));
    entry.Append(new IrBr(loop));
    loop.Append(new IrCall(IrType.Void, hot, []));
    loop.Append(new IrBr(loop));
    dead.Append(new IrCall(IrType.Void, cold, []));
    dead.Append(new IrRet());

    Assert.That(SelectiveFunctionAlignment.FindHotFunctions(module), Is.EquivalentTo(new[] { "hot", "repeated" }));

    module.Profile = new IrProfile();
    module.Profile.RecordBlock(hot.Entry!, 1);
    module.Profile.RecordBlock(cold.Entry!, ulong.MaxValue);
    Assert.That(SelectiveFunctionAlignment.FindHotFunctions(module), Is.EquivalentTo(new[] { "cold", "repeated" }));
    module.Profile.AddBlockCount(hot.Name, hot.Entry!.ProfileId!.Value, 1);
    Assert.That(SelectiveFunctionAlignment.FindHotFunctions(module),
      Is.EquivalentTo(new[] { "hot", "cold", "repeated" }));
  }

  private static IrFunction Define(IrModule module, string name) {
    var function = module.AddFunction(new IrFunction(name, IrType.Void));
    function.CreateBlock("entry").Append(new IrRet());
    return function;
  }

  [TestCase("80486", true, true)]
  [TestCase("80586", true, true)]
  [TestCase("80386", true, false)]
  [TestCase("80486", false, false)]
  public void Emit_GivenRepeatedAndColdCalls_ThenOnlyHotEntryAlignsAndOutputAgrees(
      string cpu, bool optimize, bool expectAlignment) {
    var source = "$CPU " + cpu + "\n" + """
      DECLARE SUB Hot()
      DECLARE SUB Cold()
      CALL Hot
      CALL Cold
      CALL Hot
      END
      SUB Hot() NOINLINE
        PRINT "H";
      END SUB
      SUB Cold() NOINLINE
        PRINT "C";
      END SUB
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("Hot").IgnoreCase);
    Assert.That(generator.BackendRoutedNames, Does.Contain("Cold").IgnoreCase);
    Assert.That(generator.AlignedBackendFunctionsForTesting.Select(name => name.ToLowerInvariant()),
      Is.EquivalentTo(expectAlignment ? new[] { "hot" } : Array.Empty<string>()));
    var run = Cpu8086.Run(image);
    Assert.That(run.ExitCode, Is.Zero);
    Assert.That(run.Output.Trim(), Is.EqualTo("HCH"));
  }
}
