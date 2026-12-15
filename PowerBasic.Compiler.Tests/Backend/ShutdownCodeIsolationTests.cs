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

  [Test]
  public void Emission_GivenFallthroughIntoShutdown_ThenDeferredBlockRetainsItsOriginalEdge() {
    var function = new X86MachineFunction("Work");
    var entry = new MBlock("entry");
    var shutdown = new MBlock("shutdown");
    var normal = new MBlock("normal");
    function.Blocks.AddRange([entry, shutdown, normal]);
    entry.Instructions.Add(new(MOpcode.Jcc, [new MOperand.LabelRef("normal")], MInstrEffect.None, Condition.Equal));
    entry.Successors.AddRange(["normal", "shutdown"]);
    shutdown.Instructions.Add(new(MOpcode.Call, [new MOperand.LabelRef("rt_exit")], MInstrEffect.None));
    shutdown.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
    normal.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));

    var asm = new Assembler();
    var deferred = new List<Action>();
    MachineEmitter.EmitFunction(asm, function, new Dictionary<int, Reg>(), [], 0, deferShutdown: deferred.Add);

    Assert.That(deferred, Has.Count.EqualTo(1));
    var target = asm.LabelReferences().Single(reference => reference.Target.Name == "shutdown").Target;
    Assert.That(target.IsBound, Is.False, "the implicit fallthrough has become a forward jump");
    var warmEnd = asm.Position;
    asm.Nop();
    deferred.Single()();
    asm.MarkLabel("rt_exit");
    asm.Ret();

    Assert.Multiple(() => {
      Assert.That(target.Position, Is.GreaterThan(warmEnd));
      Assert.That(asm.ToArray(), Is.Not.Empty);
    });
  }

  [Test]
  public void Placement_GivenCleanupWithOnlyShutdownSuccessors_ThenItJoinsTheRegion() {
    var function = new X86MachineFunction("Work");
    var entry = new MBlock("entry");
    var cleanup = new MBlock("cleanup");
    var shutdown = new MBlock("shutdown");
    var normal = new MBlock("normal");
    function.Blocks.AddRange([entry, cleanup, shutdown, normal]);
    entry.Instructions.Add(new(MOpcode.Jcc, [new MOperand.LabelRef("normal")], MInstrEffect.None, Condition.Equal));
    entry.Successors.AddRange(["cleanup", "normal"]);
    cleanup.Instructions.Add(new(MOpcode.Call, [new MOperand.LabelRef("rt_fcloseall")], MInstrEffect.None));
    cleanup.Successors.Add("shutdown");
    shutdown.Instructions.Add(new(MOpcode.Call, [new MOperand.LabelRef("rt_exit")], MInstrEffect.None));
    shutdown.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
    normal.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));

    Assert.That(ShutdownCodeIsolation.PlanMachine(function, isMain: false), Is.EquivalentTo(new[] { cleanup, shutdown }));
    cleanup.Successors.Add("normal");
    Assert.That(ShutdownCodeIsolation.PlanMachine(function, isMain: false), Is.EquivalentTo(new[] { shutdown }));
  }

  [Test]
  public void Placement_GivenExclusiveAndSharedHelpers_ThenOnlyExclusiveCallGraphIsCold() {
    var main = new X86MachineFunction("main");
    var entry = new MBlock("entry");
    var ordinary = new MBlock("ordinary");
    var shutdown = new MBlock("shutdown");
    main.Blocks.AddRange([entry, ordinary, shutdown]);
    entry.Instructions.Add(new(MOpcode.Jcc, [new MOperand.LabelRef("shutdown")], MInstrEffect.None, Condition.Equal));
    entry.Successors.AddRange(["ordinary", "shutdown"]);
    ordinary.Instructions.Add(Call("Shared"));
    ordinary.Instructions.Add(new(MOpcode.Jmp, [new MOperand.LabelRef("shutdown")], MInstrEffect.None));
    ordinary.Successors.Add("shutdown");
    shutdown.Instructions.Add(Call("Only"));
    shutdown.Instructions.Add(Call("Shared"));
    shutdown.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));

    var only = Helper("Only", "Leaf");
    var leaf = Helper("Leaf");
    var shared = Helper("Shared");
    X86MachineFunction[] functions = [main, only, leaf, shared];
    var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Only", "Leaf", "Shared" };

    Assert.That(ShutdownCodeIsolation.PlanFunctions(functions, visible), Is.EquivalentTo(new[] { "Only", "Leaf" }));

    ordinary.Instructions.Insert(0, Call("Only"));
    Assert.That(ShutdownCodeIsolation.PlanFunctions(functions, visible), Is.Empty);
  }

  private static MInstr Call(string name) => new(MOpcode.Call, [new MOperand.LabelRef(name)], MInstrEffect.None);

  private static X86MachineFunction Helper(string name, params string[] calls) {
    var function = new X86MachineFunction(name);
    var block = new MBlock("entry");
    block.Instructions.AddRange(calls.Select(Call));
    block.Instructions.Add(new(MOpcode.Ret, [], MInstrEffect.None));
    function.Blocks.Add(block);
    return function;
  }

  [Test]
  public void Program_GivenEarlyEnd_ThenLaterOutputDoesNotExecute([Values] Dialect dialect, [Values] bool optimize) {
    const string source = """
      FOR i% = 1 TO 5
        PRINT "tick"
        IF i% = 2 THEN END
      NEXT i%
      PRINT "not reached"
      END
      """;
    var program = dialect.IsGwBasica()
      ? string.Join("\n", source.Split('\n').Select((line, index) => $"{(index + 1) * 10} {line}")) + "\n"
      : source;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(program, "T.BAS", dialect),
      "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    var cpu = Cpu8086.Run(image);
    Assert.Multiple(() => {
      Assert.That(cpu.Output.Trim(), Is.EqualTo("tick\r\ntick"));
      Assert.That(cpu.ExitCode, Is.Zero);
    });
  }
}
