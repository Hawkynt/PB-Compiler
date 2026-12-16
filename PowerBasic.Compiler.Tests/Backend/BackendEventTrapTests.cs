using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendEventTrapTests {

  private static string Run(string source, bool optimize, IEnumerable<ushort>? keys = null) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, keys: keys);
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

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenEnabledFunctionKey_WhenPressed_ThenHandlerConsumesIt(bool optimize) {
    const string source = """
      k% = 1
      ON KEY(k%) GOSUB Pressed
      KEY(k%) ON
      PRINT "finished"
      PRINT LEN(INKEY$)
      END
      Pressed:
      PRINT "pressed"
      RETURN
      """;
    var output = Run(source, optimize, [0x3B00]);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "pressed", "finished", "0" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedFunctionKey_WhenEnabled_ThenHandlerRunsOnce(bool optimize) {
    const string source = """
      ON KEY(1) GOSUB Pressed
      KEY(1) STOP
      PRINT "stopped"
      KEY(0) ON
      PRINT "finished"
      END
      Pressed:
      PRINT "pressed"
      RETURN
      """;
    var output = Run(source, optimize, [0x3B00]);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "stopped", "pressed", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenDisabledFunctionKey_WhenPressed_ThenNormalInputReceivesIt(bool optimize) {
    const string source = """
      ON KEY(1) GOSUB Pressed
      KEY(1) OFF
      PRINT LEN(INKEY$)
      END
      Pressed:
      PRINT "unexpected"
      RETURN
      """;
    var output = Run(source, optimize, [0x3B00]);
    Assert.That(output.Trim(), Is.EqualTo("2"));
  }
}
