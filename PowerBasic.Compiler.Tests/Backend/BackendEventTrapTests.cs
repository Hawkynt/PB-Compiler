using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendEventTrapTests {

  private static string Run(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault);
    Assert.That(fault, Is.Null);
    return cpu.Output;
  }

  // The interpreter advances the BIOS clock on each read; no wall-clock assertion is needed.
  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenEnabledTimer_WhenLoopRuns_ThenHandlerReturnsAndOffPersists(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      FOR i% = 1 TO 60
      NEXT i%
      PRINT "finished"
      END
      Tick:
      TIMER OFF
      GOSUB Nested
      PRINT "tick"
      RETURN
      Nested:
      PRINT "nested"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "nested", "tick", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedTimer_WhenEnabledAgain_ThenPendingEventIsDelivered(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      TIMER STOP
      FOR i% = 1 TO 60
      NEXT i%
      PRINT "stopped"
      TIMER ON
      PRINT "resumed"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "stopped", "tick", "resumed" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenPendingStoppedTimer_WhenDisabledAndReenabled_ThenPendingEventIsDiscarded(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      TIMER STOP
      FOR i% = 1 TO 60
      NEXT i%
      TIMER OFF
      TIMER ON
      PRINT "finished"
      END
      Tick:
      TIMER OFF
      PRINT "unexpected"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output, Does.Contain("finished").And.Not.Contain("unexpected"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenDisabledTimer_WhenTimePasses_ThenNoEventIsRemembered(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      TIMER OFF
      FOR i% = 1 TO 60
        t! = TIMER
      NEXT i%
      TIMER ON
      PRINT "finished"
      END
      Tick:
      PRINT "unexpected"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output, Does.Contain("finished").And.Not.Contain("unexpected"));
  }
}
