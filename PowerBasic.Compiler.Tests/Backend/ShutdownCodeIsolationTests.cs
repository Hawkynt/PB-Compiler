using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Runtime;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class ShutdownCodeIsolationTests {

  [TestCase(true, false, false)]
  [TestCase(false, false, false)]
  [TestCase(true, true, false)]
  [TestCase(true, false, true)]
  public void Selection_GivenExplicitTermination_ThenOnlyOptimizedVisibleCfgMovesExit(
      bool optimize, bool hasErrorHandler, bool hasInlineAsm) {
    var arg = new IrArgument(IrType.I16, 0);
    var function = new IrFunction("Work", IrType.Void, [arg]) {
      HasErrorHandler = hasErrorHandler,
      HasInlineAsm = hasInlineAsm,
    };
    var entry = function.CreateBlock("entry");
    var normal = function.CreateBlock("normal");
    var shutdown = function.CreateBlock("shutdown");
    var exit = new IrFunction("rt_end", IrType.Void, [new IrArgument(IrType.I16, 0)]);
    entry.Append(new IrCondBr(arg, normal, shutdown));
    normal.Append(new IrRet());
    shutdown.Append(new IrCall(IrType.Void, exit, [arg]));
    shutdown.Append(new IrUnreachable());

    var machine = InstructionSelector.TrySelect(function, out var reason, new SelectionTarget(Optimize: optimize));

    Assert.That(machine, Is.Not.Null, reason);
    var moves = optimize && !hasErrorHandler && !hasInlineAsm;
    Assert.Multiple(() => {
      Assert.That(machine!.Blocks.Select(block => block.Label),
        Is.EqualTo(moves ? new[] { "entry", "normal", "shutdown" } : new[] { "entry", "shutdown", "normal" }));
      Assert.That(machine.Blocks[0].Successors, Is.EquivalentTo(new[] { "normal", "shutdown" }));
      Assert.That(function.Blocks, Is.EqualTo(new[] { entry, normal, shutdown }));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Runtime_GivenSelectedSections_ThenExitIsLastOnlyWhenRequested(bool isolate) {
    var asm = new Assembler();
    var runtime = new DosRuntime();
    runtime.EmitEntry(asm, asm.DefineLabel());
    runtime.BindDeferred(asm);
    var sections = new List<string>();
    runtime.EmitProcedures(asm, name => name is "exit" or "print_nl",
      (name, _, _) => sections.Add(name), isolateShutdown: isolate);

    Assert.That(sections, Is.EqualTo(isolate ? new[] { "print_nl", "exit" } : new[] { "exit", "print_nl" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Program_GivenEarlyEnd_ThenLaterOutputDoesNotExecute(bool optimize) {
    const string source = """
      FOR i% = 1 TO 5
        PRINT "tick"
        IF i% = 2 THEN END
      NEXT i%
      PRINT "not reached"
      END
      """;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36),
      "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    Assert.That(Cpu8086.Run(image).Output.Trim(), Is.EqualTo("tick\r\ntick"));
  }
}
