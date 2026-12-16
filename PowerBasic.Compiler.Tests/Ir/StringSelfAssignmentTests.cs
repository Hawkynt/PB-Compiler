using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StringSelfAssignmentTests {
  private const string _SELF = """
    s$ = "hello"
    S$ = s$
    PRINT s$
    END
    """;

  private static SemanticModel Bind(string source, Dialect dialect) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    return model;
  }

  private static IrModule Lower(string source) {
    var module = IrLowering.TryLowerModule(Bind(source, Dialect.Pb36), out var why);
    Assert.That(module, Is.Not.Null, why);
    return module!;
  }

  private static int Calls(IrFunction fn, string name)
    => fn.AllInstructions.OfType<IrCall>().Count(call => (call.Callee as IrFunction)?.Name == name);

  [TestCase(false)]
  [TestCase(true)]
  public void GivenSelfAssignment_WhenPromoted_ThenOnlyOptimizingModeRemovesBothOwnershipCalls(bool optimize) {
    var module = Lower(_SELF);
    var main = module.FindFunction("main")!;
    var copies = Calls(main, "rt_str_dup");
    var frees = Calls(main, "rt_str_free");
    Assert.That(copies, Is.GreaterThanOrEqualTo(1));
    Assert.That(frees, Is.GreaterThanOrEqualTo(1));

    if (optimize)
      Mem2Reg.Run(main);
    else
      Mem2Reg.RunForFaithfulSelection(main);

    Assert.Multiple(() => {
      Assert.That(Calls(main, "rt_str_dup"), Is.EqualTo(copies - (optimize ? 1 : 0)));
      Assert.That(Calls(main, "rt_str_free"), Is.EqualTo(frees - (optimize ? 1 : 0)));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void GivenSelfComparison_WhenPromoted_ThenBothCopiesAndConsumingCompareDisappear() {
    var module = Lower("""
      s$ = CHR$(INP(&H60))
      PRINT s$ = s$
      PRINT s$ <> s$
      END
      """);
    var main = module.FindFunction("main")!;
    Assert.That(Calls(main, "rt_str_compare"), Is.EqualTo(2));

    Mem2Reg.Run(main);

    Assert.Multiple(() => {
      Assert.That(Calls(main, "rt_str_compare"), Is.Zero);
      Assert.That(Calls(main, "rt_str_dup"), Is.Zero);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void GivenDifferentStringCells_WhenPromoted_ThenCopiesAndComparisonRemain() {
    var module = Lower("""
      a$ = "one"
      b$ = a$
      PRINT a$ = b$
      PRINT a$
      END
      """);
    var main = module.FindFunction("main")!;
    var copies = Calls(main, "rt_str_dup");

    Mem2Reg.Run(main);

    Assert.Multiple(() => {
      Assert.That(Calls(main, "rt_str_dup"), Is.EqualTo(copies));
      Assert.That(Calls(main, "rt_str_compare"), Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void GivenIdenticalByRefCell_WhenElided_ThenItsOriginalOwnerAndReturnRemain(bool hasRelease) {
    var (function, entry, _) = BuildAssignment(hasRelease, false);

    Assert.That(StringSelfAssignment.Run(function), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(entry.Instructions, Has.Count.EqualTo(1));
      Assert.That(entry.Terminator, Is.TypeOf<IrRet>());
      Assert.That(StringSelfAssignment.Run(function), Is.Zero);
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [Test]
  public void GivenInterveningObservation_WhenOptimized_ThenTheOwnershipSequenceRemains() {
    var (function, entry, store) = BuildAssignment(true, true);
    var instructions = entry.Instructions.ToArray();

    Assert.That(StringSelfAssignment.Run(function), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(entry.Instructions, Is.EqualTo(instructions));
      Assert.That(store.Parent, Is.SameAs(entry));
      Assert.That(IrVerifier.Verify(function), Is.Empty);
    });
  }

  [TestCase(true, false)]
  [TestCase(false, true)]
  public void GivenOpaqueControlFlow_WhenOptimized_ThenTheOwnershipSequenceRemains(bool handler, bool asm) {
    var (function, entry, _) = BuildAssignment(true, false);
    function.HasErrorHandler = handler;
    function.HasInlineAsm = asm;
    var instructions = entry.Instructions.ToArray();

    Assert.That(StringSelfAssignment.Run(function), Is.Zero);
    Assert.That(entry.Instructions, Is.EqualTo(instructions));
  }

  private static (IrFunction Function, IrBasicBlock Entry, IrStore Store) BuildAssignment(
      bool hasRelease, bool observe) {
    var slot = new IrArgument(IrType.Ptr, 0, "slot");
    var function = new IrFunction("test", IrType.Void, [slot]);
    var entry = function.CreateBlock("entry");
    var builder = new IrBuilder(entry);
    var dup = new IrFunction("rt_str_dup", IrType.Ptr, [new IrArgument(IrType.Ptr, 0)]);
    var free = new IrFunction("rt_str_free", IrType.Void, [new IrArgument(IrType.Ptr, 0)]);
    var copy = builder.Call(IrType.Ptr, dup, builder.Load(IrType.Ptr, slot));
    if (observe)
      builder.Call(IrType.Void, new IrFunction("observe", IrType.Void, [new IrArgument(IrType.Ptr, 0)]), slot);
    if (hasRelease)
      builder.Call(IrType.Void, free, builder.Load(IrType.Ptr, slot));
    var store = entry.Append(new IrStore(copy, slot));
    builder.Ret();
    return (function, entry, store);
  }

  private static readonly Dialect[] _allDialects = Enum.GetValues<Dialect>();

  [TestCaseSource(nameof(_allDialects))]
  public void GivenEmptyAndNonemptyStrings_WhenExecuted_ThenBothModesPreserveValueAndIndependence(Dialect dialect) {
    const string source = """
      10 S$ = S$
      20 IF S$ = S$ THEN PRINT "empty"
      30 S$ = "hello"
      40 FOR I% = 1 TO 5
      50 S$ = S$
      60 NEXT I%
      70 IF S$ = S$ THEN PRINT S$
      80 IF S$ <> S$ THEN PRINT "wrong"
      90 T$ = S$
      100 S$ = "new"
      110 PRINT T$
      120 PRINT S$
      130 S$ = CHR$(0) + "x"
      140 S$ = S$
      150 IF LEN(S$) = 2 THEN PRINT "nul"
      160 END
      """;
    var faithful = Execute(source, dialect, false);
    var optimized = Execute(source, dialect, true);
    Assert.Multiple(() => {
      Assert.That(faithful.Replace("\r\n", "\n").TrimEnd(), Is.EqualTo("empty\nhello\nhello\nnew\nnul"));
      Assert.That(optimized, Is.EqualTo(faithful));
    });
  }

  private static string Execute(string source, Dialect dialect, bool optimize) {
    var generator = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    return result.Output;
  }
}
