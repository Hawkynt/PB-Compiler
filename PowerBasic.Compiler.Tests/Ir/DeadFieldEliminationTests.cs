using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class DeadFieldEliminationTests {

  private const string _RECORD = """
    TYPE Particle
      x AS INTEGER
      debugId AS LONG
      y AS INTEGER
    END TYPE
    """;

  private const string _ARRAY = """
    DIM p(1 TO 10) AS Particle, i%
    FOR i% = 1 TO 10
      p(i%).x = i%
      p(i%).debugId = i%
      p(i%).y = i% + 1
    NEXT
    PRINT p(3).x
    PRINT p(3).y
    """;

  private static SemanticModel Bind(string source, Dialect dialect) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static IrModule Lower(string source) {
    var module = IrLowering.TryLowerModule(Bind(source, Dialect.Pb36), out var why);
    Assert.That(module, Is.Not.Null, why);
    Assert.That(module!.ProcedureLoweringDeclines, Is.Empty);
    module.OwnsProcedureAbi = true;
    return module;
  }

  private static IrAlloca Slot(IrModule module, string name)
    => module.Functions.SelectMany(f => f.AllInstructions).OfType<IrAlloca>()
      .Single(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

  [Test]
  public void GivenFixedRecordArray_WhenFieldIsNeverRead_ThenStorageAndStrideShrink() {
    var module = Lower(_RECORD + "\n" + _ARRAY);
    Assert.That(Slot(module, "p").Count, Is.EqualTo(80));

    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(1));
    Assert.That(Slot(module, "p").Count, Is.EqualTo(40));
    Assert.That(Slot(module, "p").Users.OfType<IrGep>(), Is.Not.Empty);
    Assert.That(Slot(module, "p").Users.OfType<IrGep>().All(g =>
      g.ByteOffset is IrBinary { Op: IrBinaryOp.Mul, Rhs: IrConstantInt { Value: 4 } }), Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    Assert.That(DeadFieldElimination.Run(module), Is.Zero);
  }

  [Test]
  public void GivenMultipleInstances_WhenOneReadsAField_ThenAllInstancesRetainIt() {
    var module = Lower(_RECORD + "\n" + """
      DIM a AS Particle, b AS Particle
      a.x = 1
      a.debugId = 4
      b.y = 2
      b.debugId = 5
      PRINT a.x; b.y
      """);

    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(Slot(module, "a").Count, Is.EqualTo(4));
      Assert.That(Slot(module, "b").Count, Is.EqualTo(4));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void GivenAddressTakenInstance_WhenAnotherIsPrivate_ThenNeitherLayoutChanges() {
    var module = Lower(_RECORD + "\n" + """
      DIM a AS Particle, b AS Particle
      a.x = 1
      b.debugId = 5
      PRINT a.x; VARPTR(b)
      """);

    Assert.That(DeadFieldElimination.Run(module), Is.Zero);
    Assert.That(Slot(module, "a").Count, Is.EqualTo(8));
  }

  [TestCase("PACKED")]
  [TestCase("ALIGN 4")]
  [TestCase("SIZE 8")]
  public void GivenExplicitLayout_WhenAFieldIsUnread_ThenLayoutIsRetained(string layout) {
    var module = Lower(_RECORD.Replace("TYPE Particle", "TYPE Particle " + layout) + "\n" + _ARRAY);
    var count = Slot(module, "p").Count;
    Assert.That(DeadFieldElimination.Run(module), Is.Zero);
    Assert.That(Slot(module, "p").Count, Is.EqualTo(count));
  }

  [Test]
  public void GivenEffectfulDeadStore_WhenEliminated_ThenTheCallIsRetained() {
    var module = Lower(_RECORD + "\n" + """
      DECLARE FUNCTION Side%()
      DIM p AS Particle
      p.x = 3
      p.debugId = Side%()
      PRINT p.x
      FUNCTION Side%()
        PRINT 7
        Side% = 9
      END FUNCTION
      """);

    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(1));
    Assert.That(Slot(module, "p").Count, Is.EqualTo(2));
    var side = module.Functions.Single(f => f.Name.Equals("Side", StringComparison.OrdinalIgnoreCase));
    Assert.That(module.Functions.SelectMany(f => f.AllInstructions).OfType<IrCall>()
      .Any(c => ReferenceEquals(c.Callee, side)), Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenEveryFieldIsWriteOnly_WhenCompacted_ThenTheEntireArrayDisappears() {
    var module = Lower(_RECORD + "\n" + """
      DIM p(0 TO 7) AS Particle, i%
      FOR i% = 0 TO 7
        p(i%).debugId = i%
      NEXT i%
      PRINT 42
      """);
    var slot = Slot(module, "p");
    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(1));
    Assert.That(slot.Parent, Is.Null);
    Assert.That(module.Functions.SelectMany(f => f.AllInstructions).OfType<IrAlloca>()
      .Any(a => a.Name == slot.Name), Is.False);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenWholeRecordCopy_WhenAFieldLooksDead_ThenBothLayoutsRemain() {
    var module = Lower(_RECORD + "\n" + """
      DIM a AS Particle, b AS Particle
      a.x = 1
      a.debugId = 2
      b = a
      PRINT b.x
      """);
    Assert.That(DeadFieldElimination.Run(module), Is.Zero);
    Assert.That(Slot(module, "a").Count, Is.EqualTo(8));
    Assert.That(Slot(module, "b").Count, Is.EqualTo(8));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenUnknownUncheckedIndex_WhenCompactionCouldChangeAliasing_ThenTheLayoutRemains() {
    var module = Lower("$ERROR BOUNDS OFF\n" + _RECORD + "\n" + """
      DIM p(1 TO 10) AS Particle, i%
      INPUT i%
      p(i%).debugId = 7
      PRINT p(1).x
      """);
    Assert.That(DeadFieldElimination.Run(module), Is.Zero);
    Assert.That(Slot(module, "p").Count, Is.EqualTo(80));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenCheckedRuntimeIndex_WhenTheDeadStoreDisappears_ThenBoundsChecksRemain() {
    var module = Lower("$ERROR BOUNDS ON\n" + _RECORD + "\n" + """
      DIM p(1 TO 10) AS Particle, i%
      INPUT i%
      p(i%).debugId = 7
      PRINT p(1).x
      """);
    var main = module.FindFunction("main")!;
    var checks = main.AllInstructions.OfType<IrCall>().Count(c => c.Callee.Name == "rt_error");
    Assert.That(checks, Is.Positive);
    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(1));
    Assert.That(Slot(module, "p").Count, Is.EqualTo(20));
    Assert.That(main.AllInstructions.OfType<IrCall>().Count(c => c.Callee.Name == "rt_error"), Is.EqualTo(checks));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenAnOpenCompilation_WhenAFieldIsUnread_ThenItsLayoutIsNotChanged() {
    var module = Lower(_RECORD + "\n" + _ARRAY);
    module.OwnsProcedureAbi = false;
    Assert.That(DeadFieldElimination.Run(module), Is.Zero);
    Assert.That(Slot(module, "p").Count, Is.EqualTo(80));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void GivenPrivateStaticAndLocalRecords_WhenGlobalLayoutIsOwned_ThenBothShrink(bool ownsLayout) {
    var source = _RECORD + "\n" + """
      DECLARE SUB Tick()
      DIM p AS Particle
      p.x = 2
      p.debugId = 15
      PRINT p.x
      CALL Tick
      CALL Tick
      SUB Tick()
        STATIC q AS Particle
        q.debugId = 9
        q.y = q.y + 1
        PRINT q.y
      END SUB
      """;
    var module = IrLowering.TryLowerModule(Bind(source, Dialect.Pb36), flatArrayDescriptors: true, out var why);
    Assert.That(module, Is.Not.Null, why);
    Assert.That(module!.ProcedureLoweringDeclines, Is.Empty);
    module.OwnsGlobalStorageLayout = ownsLayout;
    // Even owning the call ABI is insufficient to change independently laid-out static storage.
    module.OwnsProcedureAbi = true;
    var global = module.Globals.Single(g => g.Name.StartsWith("static.", StringComparison.OrdinalIgnoreCase));
    Assert.That(global.Count, Is.EqualTo(8));

    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(ownsLayout ? 1 : 0));
    Assert.That(Slot(module, "p").Count, Is.EqualTo(ownsLayout ? 4 : 8));
    Assert.That(module.FindGlobal(global.Name)!.Count, Is.EqualTo(ownsLayout ? 4 : 8));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void GivenPrivateStaticArray_WhenGlobalLayoutIsOwned_ThenItsStrideShrinks() {
    var source = _RECORD + "\n" + """
      DECLARE SUB Tick()
      CALL Tick
      SUB Tick()
        STATIC q(1 TO 10) AS Particle
        q(2).debugId = 9
        q(3).y = q(3).y + 1
        PRINT q(3).y
      END SUB
      """;
    var module = IrLowering.TryLowerModule(Bind(source, Dialect.Pb36), flatArrayDescriptors: true, out var why);
    Assert.That(module, Is.Not.Null, why);
    Assert.That(module!.ProcedureLoweringDeclines, Is.Empty);
    module.OwnsGlobalStorageLayout = true;
    var global = module.Globals.Single(g => g.Name.StartsWith("static.", StringComparison.OrdinalIgnoreCase));
    Assert.That(global.Count, Is.EqualTo(80));

    Assert.That(DeadFieldElimination.Run(module), Is.EqualTo(1));
    var compact = module.FindGlobal(global.Name)!;
    Assert.That(compact.Count, Is.EqualTo(20));
    Assert.That(compact.Users.OfType<IrGep>().All(g =>
      g.ByteOffset is IrBinary { Op: IrBinaryOp.Mul, Rhs: IrConstantInt { Value: 2 } }), Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Pb31)]
  [TestCase(Dialect.Pb32)]
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Qb40)]
  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Qbasic)]
  [TestCase(Dialect.Pds70)]
  [TestCase(Dialect.Pds71)]
  public void GivenRecordArray_WhenBothOptimizerModesExecute_ThenOutputIsIdentical(Dialect dialect) {
    var source = _RECORD + "\n" + _ARRAY;
    byte[] Emit(bool optimize) {
      var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return image;
    }
    var expected = Cpu8086.Run(Emit(false), maxSteps: 4_000_000);
    var actual = Cpu8086.Run(Emit(true), maxSteps: 4_000_000);
    Assert.That(expected.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[] { "3", "4" }));
    Assert.That(actual.Output, Is.EqualTo(expected.Output));
    Assert.That(actual.ExitCode, Is.EqualTo(expected.ExitCode));
  }
}
