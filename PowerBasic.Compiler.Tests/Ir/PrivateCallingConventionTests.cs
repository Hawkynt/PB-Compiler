using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// O0282 on the IR: <see cref="PrivateCallingConvention"/> gives a procedure the module owns
/// completely the WATCALL register convention, and leaves the BASIC stack ABI wherever something
/// outside the module's direct calls could reach it.
/// </summary>
[TestFixture]
public sealed class PrivateCallingConventionTests {

  private static IrModule Lower(string source, bool owned = true) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, why);
    module!.OwnsProcedureAbi = owned;
    return module;
  }

  private static IrCallConvention ConventionOf(IrModule module, string name)
    => module.Functions.First(function => function.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Convention;

  [Test]
  public void Run_GivenAnOwnedWordProcedure_ThenItAndEveryCallSiteTakeWatcall() {
    var module = Lower("""
      DECLARE FUNCTION addw(BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
      PRINT addw(2, 3); addw(4, 5)
      FUNCTION addw(BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
        addw = a + b
      END FUNCTION
      """);

    Assert.That(PrivateCallingConvention.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(ConventionOf(module, "addw"), Is.EqualTo(IrCallConvention.WatcallFpc));
      Assert.That(IrVerifier.Verify(module), Is.Empty, "the call sites were respecified with the definition");
    });
  }

  [Test]
  public void Run_GivenALongParameter_ThenItUsesWatcallRegisterPair() {
    var module = Lower("""
      DECLARE FUNCTION f(BYVAL x AS LONG) AS LONG
      PRINT f(1)
      FUNCTION f(BYVAL x AS LONG) AS LONG
        f = x
      END FUNCTION
      """);

    Assert.That(PrivateCallingConvention.Run(module), Is.EqualTo(1));
    Assert.That(ConventionOf(module, "f"), Is.EqualTo(IrCallConvention.WatcallFpc),
      "an owned LONG fits Watcom's documented DX:AX register pair");
  }

  [TestCase("SINGLE")]
  [TestCase("DOUBLE")]
  public void Run_GivenAnOwnedRealParameter_ThenItUsesThePrivateRegisterConvention(string type) {
    var module = Lower($"""
      DECLARE FUNCTION f(BYVAL x AS {type}) AS {type}
      PRINT f(1.25)
      FUNCTION f(BYVAL x AS {type}) AS {type}
        f = x
      END FUNCTION
      """);

    Assert.That(PrivateCallingConvention.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(ConventionOf(module, "f"), Is.EqualTo(IrCallConvention.WatcallFpc));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenIndirectCall_WhenTargetsAreComplete_ThenOnlyPossibleTargetsKeepTheirAbi(bool complete) {
    var module = new IrModule("t") { OwnsProcedureAbi = true };
    IrFunction Unary(string name) {
      var value = new IrArgument(IrType.I16, 0);
      var function = module.AddFunction(new IrFunction(name, IrType.I16, [value]));
      function.CreateBlock("entry").Append(new IrRet(value));
      return function;
    }

    var first = Unary("first");
    var second = Unary("second");
    var owned = Unary("owned");
    var pointer = new IrArgument(IrType.Ptr, 0);
    var invoke = module.AddFunction(new IrFunction("invoke", IrType.Void, [pointer]) { MayGainCallers = !complete });
    var body = invoke.CreateBlock("entry");
    body.Append(new IrCall(IrType.I16, pointer, [new IrConstantInt(IrType.I16, 7)]));
    body.Append(new IrRet());
    var main = module.AddFunction(new IrFunction("main", IrType.Void)).CreateBlock("entry");
    main.Append(new IrCall(IrType.Void, invoke, [first]));
    main.Append(new IrCall(IrType.Void, invoke, [second]));
    main.Append(new IrCall(IrType.I16, first, [new IrConstantInt(IrType.I16, 1)]));
    main.Append(new IrCall(IrType.I16, second, [new IrConstantInt(IrType.I16, 2)]));
    var direct = main.Append(new IrCall(IrType.I16, owned, [new IrConstantInt(IrType.I16, 3)]));
    main.Append(new IrRet());

    PrivateCallingConvention.Run(module);
    Assert.Multiple(() => {
      Assert.That(first.Convention, Is.EqualTo(IrCallConvention.Basic));
      Assert.That(second.Convention, Is.EqualTo(IrCallConvention.Basic));
      Assert.That(owned.Convention, Is.EqualTo(complete ? IrCallConvention.WatcallFpc : IrCallConvention.Basic));
      Assert.That(direct.Convention, Is.EqualTo(owned.Convention));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void Run_GivenOneEscapedAndOneOwnedProcedure_ThenOnlyTheOwnedOneChanges() {
    var module = Lower("""
      DECLARE FUNCTION escaped(BYVAL a AS INTEGER) AS INTEGER
      DECLARE FUNCTION owned(BYVAL a AS INTEGER) AS INTEGER
      DIM p AS INTEGER
      p = CODEPTR(escaped)
      PRINT escaped(1)
      PRINT owned(2)
      FUNCTION escaped(BYVAL a AS INTEGER) AS INTEGER
        escaped = a + 10
      END FUNCTION
      FUNCTION owned(BYVAL a AS INTEGER) AS INTEGER
        owned = a + 20
      END FUNCTION
      """);

    PrivateCallingConvention.Run(module);
    Assert.Multiple(() => {
      Assert.That(ConventionOf(module, "escaped"), Is.EqualTo(IrCallConvention.Basic),
        "a procedure whose address is taken keeps the ABI an indirect caller would use");
      Assert.That(ConventionOf(module, "owned"), Is.EqualTo(IrCallConvention.WatcallFpc));
    });
  }

  [Test]
  public void Run_GivenAnExplicitConvention_ThenItIsLeftAlone() {
    var module = Lower("""
      DECLARE FUNCTION g CDECL ALIAS "_g" (BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
      PRINT g(2, 3)
      FUNCTION g CDECL ALIAS "_g" (BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
        g = a + b
      END FUNCTION
      """);

    PrivateCallingConvention.Run(module);
    Assert.That(ConventionOf(module, "g"), Is.EqualTo(IrCallConvention.Cdecl));
  }

  [Test]
  public void Run_GivenAnUncalledProcedure_ThenThereIsNoCallTrafficToRemove() {
    var module = Lower("""
      FUNCTION unused(BYVAL a AS INTEGER) AS INTEGER
        unused = a + 1
      END FUNCTION
      """);

    Assert.That(PrivateCallingConvention.Run(module), Is.Zero);
  }

  [Test]
  public void Run_GivenAModuleThatDoesNotOwnItsCallers_ThenNothingChanges() {
    var module = Lower("""
      DECLARE FUNCTION addw(BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
      PRINT addw(2, 3)
      FUNCTION addw(BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
        addw = a + b
      END FUNCTION
      """, owned: false);

    Assert.That(PrivateCallingConvention.Run(module), Is.Zero, "a unit's or linked object's callers are elsewhere");
  }

  /// <summary>
  /// The register convention end to end, where it can go wrong: a BYREF is a near pointer in a
  /// register, and a callee that wants its arguments in each other's registers needs the entry's
  /// moves ordered - or an exchange - so that none is overwritten before it is read. The optimized
  /// program must print what the unoptimized one prints.
  /// </summary>
  [TestCase("""
    DECLARE SUB bump(value AS INTEGER, BYVAL by AS INTEGER)
    DIM n AS INTEGER
    n = 41
    bump n, 1
    bump n, INP(&H60) + 2
    PRINT n
    SUB bump(value AS INTEGER, BYVAL by AS INTEGER) NOINLINE
      value = value + by
    END SUB
    """)]
  [TestCase("""
    DECLARE FUNCTION mix(BYVAL a AS INTEGER, BYVAL b AS INTEGER, BYVAL c AS INTEGER, BYVAL d AS INTEGER) AS INTEGER
    PRINT mix(1, 2, 3, 4); mix(INP(&H60) + 7, 11, 13, 17)
    FUNCTION mix(BYVAL a AS INTEGER, BYVAL b AS INTEGER, BYVAL c AS INTEGER, BYVAL d AS INTEGER) AS INTEGER NOINLINE
      DIM i AS INTEGER, s AS INTEGER
      FOR i = 1 TO d
        s = s + (d - a) * 3 + (c XOR b) - i
      NEXT i
      mix = s
    END FUNCTION
    """)]
  [TestCase("""
    DECLARE FUNCTION mixreal(BYVAL a AS SINGLE, BYVAL b AS INTEGER, BYVAL c AS DOUBLE) AS DOUBLE
    PRINT mixreal(1.25, 3, 0.125); mixreal(-2.5, 7, 0.0625)
    FUNCTION mixreal(BYVAL a AS SINGLE, BYVAL b AS INTEGER, BYVAL c AS DOUBLE) AS DOUBLE NOINLINE
      mixreal = a * b + c
    END FUNCTION
    """)]
  [TestCase("""
    DECLARE FUNCTION mixdouble(BYVAL a AS DOUBLE, BYVAL b AS INTEGER) AS DOUBLE
    PRINT mixdouble(1.125, 3); mixdouble(-0.25, 7)
    FUNCTION mixdouble(BYVAL a AS DOUBLE, BYVAL b AS INTEGER) AS DOUBLE NOINLINE
      mixdouble = a * b
    END FUNCTION
    """)]
  public void Execute_GivenARegisterConventionCall_ThenItAnswersAsTheStackOneDoes(string source) {
    static string Run(string text) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(text, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model);
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return Exec.Cpu8086.Run(image).Output;
    }

    Assert.That(Run("$OPTIMIZE SPEED\n" + source), Is.EqualTo(Run("$OPTIMIZE OFF\n" + source)));
  }

  [Test]
  public void Execute_GivenOwnedLongParameters_ThenOptimizedRegisterPairsMatchTheStackAbi() {
    const string source = """
      DECLARE FUNCTION mix(BYVAL a AS INTEGER, BYVAL b AS LONG, BYVAL c AS INTEGER, BYVAL d AS LONG, BYVAL e AS INTEGER) AS LONG
      PRINT mix(3, 70000, 5, 900000, 7)
      FUNCTION mix(BYVAL a AS INTEGER, BYVAL b AS LONG, BYVAL c AS INTEGER, BYVAL d AS LONG, BYVAL e AS INTEGER) AS LONG NOINLINE
        mix = b + d + a * 1000 + c * 100 + e
      END FUNCTION
      """;

    static string Run(string text) {
      var model = Binder.Bind(
        Parser.Parse(Lexer.Tokenize(text, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model);
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return Exec.Cpu8086.Run(image).Output;
    }

    var optimized = Run("$OPTIMIZE SPEED\n" + source);
    var unoptimized = Run("$OPTIMIZE OFF\n" + source);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(unoptimized));
      Assert.That(optimized.Trim(), Is.EqualTo("973507"));
    });
  }

  [TestCase("""
    FUNCTION MakePair(BYVAL n AS INTEGER) AS (INTEGER, INTEGER) NOINLINE
      MakePair.Item1 = n
      MakePair.Item2 = n + 4
    END FUNCTION
    DIM a AS INTEGER, b AS INTEGER
    a, b = MakePair(19)
    PRINT a + b
    """)]
  [TestCase("""
    TYPE PairType
      First AS INTEGER
      Second AS INTEGER
    END TYPE
    FUNCTION MakePair(BYVAL n AS INTEGER) AS PairType NOINLINE
      MakePair.First = n
      MakePair.Second = n + 4
    END FUNCTION
    DIM p AS PairType
    p = MakePair(19)
    PRINT p.First + p.Second
    """)]
  public void Run_GivenSourceAggregateReturn_ThenTheBinderBufferReachesThePrivateAbi(string source) {
    var module = Lower(source);
    var callee = module.Functions.Single(function => function.Name.Equals("MakePair", StringComparison.OrdinalIgnoreCase));
    Assert.Multiple(() => {
      Assert.That(callee.IsDeclaration, Is.False);
      Assert.That(callee.ReturnType, Is.EqualTo(IrType.Void));
      Assert.That(callee.Parameters[^1].Name, Is.EqualTo("$sret"));
      Assert.That(callee.AllInstructions.OfType<IrRet>().All(ret => !ret.HasValue), Is.True);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
    PrivateCallingConvention.Run(module);
    Assert.That(callee.PrivateResultWordOffsets, Is.EqualTo(new[] { 0, 2 }));
    Assert.That(IrVerifier.Verify(module), Is.Empty);

    static string Execute(string text) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(text, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      var generator = new CodeGenerator(model);
      var image = generator.EmitExecutable();
      Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
      return Exec.Cpu8086.Run(image).Output.Trim();
    }
    Assert.That(Execute("$OPTIMIZE OFF\n" + source), Is.EqualTo("42"));
    Assert.That(Execute("$OPTIMIZE SPEED\n" + source), Is.EqualTo("42"));
  }
}
