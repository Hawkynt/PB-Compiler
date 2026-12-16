using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

[TestFixture]
public sealed class BackendEventTrapTests {

  private static string Run(string source, bool optimize, IEnumerable<ushort>? keys = null,
      IReadOnlyDictionary<ushort, byte[]>? serialStatus = null, IEnumerable<byte>? penStatus = null,
      IEnumerable<byte>? joystickStatus = null, Dialect dialect = Dialect.Pb35, uint clockTicksPerRead = 1) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var cpu = Cpu8086.Run(image, new Dictionary<string, byte[]>(), out var fault, keys: keys, serialStatus: serialStatus,
      penStatus: penStatus, joystickStatus: joystickStatus, clockTicksPerRead: clockTicksPerRead);
    Assert.That(fault, Is.Null);
    return cpu.Output;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenTimerRegisteredInProcedure_WhenItReturns_ThenModuleHandlerRemainsArmed(bool optimize) {
    const string source = """
      DECLARE SUB Arm(n%)
      interval% = 1
      CALL Arm(interval%)
      FOR i% = 1 TO 60
      NEXT i%
      PRINT "finished"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      SUB Arm(n%)
        IF n% > 0 THEN
          ON TIMER(n%) GOSUB Tick
          TIMER ON
        END IF
      END SUB
      """;
    var output = Run(source, optimize, dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "tick", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenKeyRegisteredInProcedure_WhenPressed_ThenModuleHandlerReturnsToProcedure(bool optimize) {
    const string source = """
      DECLARE SUB Arm(n%)
      keyNumber% = 2
      CALL Arm(keyNumber%)
      PRINT "finished"
      END
      Pressed:
      KEY(2) OFF
      PRINT "pressed"
      RETURN
      SUB Arm(n%)
        ON KEY(n%) GOSUB Pressed
        KEY(n%) ON
        PRINT "procedure"
      END SUB
      """;
    var output = Run(source, optimize, keys: [0x3C00], dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "pressed", "procedure", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenTwoProcedures_WhenSecondCancelsTimer_ThenNoHandlerRuns(bool optimize) {
    const string source = """
      DECLARE SUB Arm()
      DECLARE SUB Cancel()
      CALL Arm
      CALL Cancel
      TIMER ON
      FOR i% = 1 TO 60
      NEXT i%
      PRINT "finished"
      END
      Tick:
      PRINT "unexpected"
      RETURN
      SUB Arm
        ON TIMER(1) GOSUB Tick
        TIMER ON
      END SUB
      SUB Cancel
        ON TIMER(1) GOSUB 0
      END SUB
      """;
    Assert.That(Run(source, optimize, dialect: Dialect.Qb45).Trim(), Is.EqualTo("finished"));
  }

  [Test]
  public void Bind_GivenMicrosoftProcedureLocalLabel_WhenRegistered_ThenTargetIsRejected() {
    const string source = """
      DECLARE SUB Arm()
      CALL Arm
      END
      SUB Arm
        ON TIMER(1) GOSUB LocalHandler
        EXIT SUB
        LocalHandler:
        RETURN
      END SUB
      """;
    const Dialect dialect = Dialect.Qb45;
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors.Select(error => error.Message), Has.Some.Contains("undefined label LocalHandler").IgnoreCase);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenFullDayTimer_WhenClockWraps_ThenHandlerRunsAfterOneDay(bool optimize) {
    const string source = """
      ON TIMER(86400) GOSUB Tick
      TIMER ON
      PRINT "one"
      PRINT "two"
      PRINT "three"
      PRINT "four"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      """;
    var output = Run(source, optimize, dialect: Dialect.Qb45, clockTicksPerRead: 400000);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "one", "two", "three", "tick", "four" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedFullDayTimer_WhenClockWraps_ThenDeliveryWaitsForOn(bool optimize) {
    const string source = """
      ON TIMER(86400) GOSUB Tick
      TIMER STOP
      PRINT "one"
      PRINT "two"
      PRINT "three"
      PRINT "stopped"
      TIMER ON
      PRINT "resumed"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      """;
    var output = Run(source, optimize, dialect: Dialect.Qb45, clockTicksPerRead: 400000);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "one", "two", "three", "stopped", "tick", "resumed" }));
  }

  [TestCase(false, 0)]
  [TestCase(true, 0)]
  [TestCase(false, 86401)]
  [TestCase(true, 86401)]
  public void Execute_GivenTimerOutsideSupportedRange_WhenRegistered_ThenRaisesErrorFive(bool optimize, int seconds) {
    var source = $"""
      ON ERROR GOTO Failed
      ON TIMER({seconds}) GOSUB Tick
      PRINT "unexpected"
      END
      Tick:
      RETURN
      Failed:
      PRINT ERR
      END
      """;
    Assert.That(Run(source, optimize, dialect: Dialect.Qb45).Trim(), Is.EqualTo("5"));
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
  public void Execute_GivenMicrosoftKeyHandlerStopsItself_WhenReturned_ThenPendingKeyFires(bool optimize) {
    const string source = """
      ON KEY(1) GOSUB Pressed
      KEY(1) ON
      dummy% = 0
      PRINT "finished"
      END
      Pressed:
      hits% = hits% + 1
      IF hits% = 1 THEN
        KEY(1) STOP
        GOSUB Nested
        PRINT "first"
      ELSE
        KEY(1) OFF
        PRINT "second"
      END IF
      RETURN
      Nested:
      PRINT "nested"
      RETURN
      """;
    var output = Run(source, optimize, keys: [0x3B00, 0x3B00], dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "nested", "first", "second", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenMicrosoftTimerHandlerStopsItself_WhenReturned_ThenItIsRearmed(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      FOR i% = 1 TO 120
      NEXT i%
      PRINT "finished"
      END
      Tick:
      hits% = hits% + 1
      IF hits% = 1 THEN
        TIMER STOP
        PRINT "first"
      ELSE
        TIMER OFF
        PRINT "second"
      END IF
      RETURN
      """;
    var output = Run(source, optimize, dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "first", "second", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenEnhancedFunctionKeys_WhenPressed_ThenEachHandlerRuns(bool optimize) {
    const string source = """
      ON KEY(30) GOSUB FirstKey
      ON KEY(31) GOSUB SecondKey
      KEY(0) ON
      a% = 1
      PRINT "finished"
      END
      FirstKey:
      KEY(30) OFF
      PRINT "F11"
      RETURN
      SecondKey:
      KEY(31) OFF
      PRINT "F12"
      RETURN
      """;
    var output = Run(source, optimize, keys: [0x8500, 0x8600], dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "F12", "F11", "finished" }).Or.EqualTo(new[] { "F11", "F12", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedF12_WhenAllKeysEnabled_ThenPendingF12Runs(bool optimize) {
    const string source = """
      ON KEY(31) GOSUB Pressed
      KEY(31) STOP
      PRINT "stopped"
      KEY(0) ON
      PRINT "finished"
      END
      Pressed:
      KEY(31) OFF
      PRINT "F12"
      RETURN
      """;
    var output = Run(source, optimize, keys: [0x8600], dialect: Dialect.Pds71);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "stopped", "F12", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenUnsupportedKeyNumber_WhenRegistered_ThenRaisesErrorFive(bool optimize) {
    const string source = """
      ON ERROR GOTO Failed
      ON KEY(15) GOSUB Pressed
      PRINT "unexpected"
      END
      Pressed:
      RETURN
      Failed:
      PRINT ERR
      END
      """;
    Assert.That(Run(source, optimize, dialect: Dialect.Qb45).Trim(), Is.EqualTo("5"));
  }

  [TestCase(false, 0x4800, true)]
  [TestCase(true, 0x4800, true)]
  [TestCase(false, 0x48E0, false)]
  [TestCase(true, 0x48E0, false)]
  public void Execute_GivenCursorKeys_WhenPressed_ThenOnlyNumericKeypadArrowIsTrapped(bool optimize, int key, bool trapped) {
    const string source = """
      ON KEY(11) GOSUB Pressed
      KEY(11) ON
      PRINT "finished"
      END
      Pressed:
      KEY(11) OFF
      PRINT "up"
      RETURN
      """;
    var output = Run(source, optimize, keys: [(ushort)key], dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(trapped ? new[] { "up", "finished" } : new[] { "finished" }));
  }

  [TestCase(false, 1, 0x5400)]
  [TestCase(true, 1, 0x5E00)]
  [TestCase(false, 10, 0x7100)]
  [TestCase(true, 10, 0x5D00)]
  [TestCase(false, 30, 0x8700)]
  [TestCase(true, 30, 0x8900)]
  [TestCase(false, 31, 0x8C00)]
  [TestCase(true, 31, 0x8A00)]
  public void Execute_GivenModifiedFunctionKey_WhenPressed_ThenPredefinedHandlerRuns(bool optimize, int number, int key) {
    var source = $"""
      ON KEY({number}) GOSUB Pressed
      KEY({number}) ON
      PRINT "finished"
      END
      Pressed:
      KEY({number}) OFF
      PRINT "pressed"
      RETURN
      """;
    var output = Run(source, optimize, keys: [(ushort)key], dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "pressed", "finished" }));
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

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenCom2Ready_WhenPolled_ThenOnlyItsHandlerRunsOnce(bool optimize) {
    const string source = """
      ON COM(1) GOSUB WrongPort
      ON COM(2) GOSUB Received
      COM(1) ON
      COM(2) ON
      FOR i% = 1 TO 5
      NEXT i%
      PRINT "finished"
      END
      WrongPort:
      PRINT "wrong"
      RETURN
      Received:
      PRINT "received"
      RETURN
      """;
    var output = Run(source, optimize, serialStatus: new Dictionary<ushort, byte[]> {
      [0] = [0x80, 0x81], // timeout, including stale data-ready bit
      [1] = Enumerable.Repeat((byte)1, 20).ToArray(),
    });
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "received", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedCom_WhenReadyAndEnabled_ThenPendingEventIsDelivered(bool optimize) {
    const string source = """
      ON COM(1) GOSUB Received
      COM(1) STOP
      PRINT "stopped"
      COM(1) ON
      PRINT "finished"
      END
      Received:
      PRINT "received"
      RETURN
      """;
    var output = Run(source, optimize, serialStatus: new Dictionary<ushort, byte[]> {
      [0] = [1, 0, 0, 0],
    });
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "stopped", "received", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenEventOffRegion_WhenClockAdvances_ThenDeliveryWaitsForEventOn(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      $EVENT OFF
      FOR i% = 1 TO 60
        t! = TIMER
      NEXT i%
      PRINT "excluded"
      $EVENT ON
      PRINT "finished"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "excluded", "tick", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenEnabledUserEvent_WhenSignaled_ThenHandlerReturns(bool optimize) {
    const string source = """
      ON UEVENT GOSUB Received
      UEVENT ON
      ! CALL SetUevent
      PRINT "finished"
      END
      Received:
      PRINT "received"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "received", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedUserEvent_WhenEnabled_ThenPendingSignalIsDeliveredOnce(bool optimize) {
    const string source = """
      ON UEVENT GOSUB Received
      UEVENT STOP
      ! CALL SetUevent
      ! CALL SetUevent
      PRINT "stopped"
      UEVENT ON
      PRINT "finished"
      END
      Received:
      PRINT "received"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "stopped", "received", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenDisabledUserEvent_WhenSignaled_ThenEnablingDoesNotDeliverOldSignal(bool optimize) {
    const string source = """
      ON UEVENT GOSUB Received
      UEVENT OFF
      ! CALL SetUevent
      UEVENT ON
      PRINT "finished"
      END
      Received:
      PRINT "unexpected"
      RETURN
      """;
    Assert.That(Run(source, optimize).Trim(), Is.EqualTo("finished"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedPen_WhenEnabled_ThenLatchedTriggerRunsOnce(bool optimize) {
    const string source = """
      ON PEN GOSUB Touch
      PEN STOP
      PRINT "stopped"
      PEN ON
      PRINT "finished"
      END
      Touch:
      PRINT "touch"
      RETURN
      """;
    var output = Run(source, optimize, penStatus: [1, 0, 0]);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "stopped", "touch", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenJoystickTraps_WhenOnlyB1Pressed_ThenOnlyItsHandlerRuns(bool optimize) {
    const string source = """
      ON STRIG(2) GOSUB ButtonB
      ON STRIG(4) GOSUB ButtonA
      STRIG(2) ON
      STRIG(4) ON
      PRINT "finished"
      END
      ButtonB:
      PRINT "B1"
      RETURN
      ButtonA:
      PRINT "unexpected"
      RETURN
      """;
    var output = Run(source, optimize, joystickStatus: [0xF0, 0xB0, 0xB0, 0xB0, 0xB0, 0xB0]);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "B1", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStoppedTimer_WhenRegistrationCancelled_ThenOnDoesNotReviveHandler(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER STOP
      FOR i% = 1 TO 60
        t! = TIMER
      NEXT i%
      ON TIMER(1) GOSUB 0
      TIMER ON
      FOR i% = 1 TO 60
        t! = TIMER
      NEXT i%
      PRINT "finished"
      END
      Tick:
      PRINT "unexpected"
      RETURN
      """;
    Assert.That(Run(source, optimize, dialect: Dialect.Qb45).Trim(), Is.EqualTo("finished"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenTwoKeyTraps_WhenFirstCancelled_ThenOnlySecondRemainsRegistered(bool optimize) {
    const string source = """
      ON KEY(1) GOSUB FirstKey
      ON KEY(2) GOSUB SecondKey
      KEY(1) STOP
      KEY(2) STOP
      ON KEY(1) GOSUB 0
      KEY(1) ON
      KEY(2) ON
      PRINT "finished"
      END
      FirstKey:
      PRINT "unexpected"
      RETURN
      SecondKey:
      PRINT "second"
      RETURN
      """;
    var output = Run(source, optimize, keys: [0x3C00], dialect: Dialect.Qb45);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "second", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenCancelledKey_WhenEnabled_ThenKeyRemainsAvailableToInkey(bool optimize) {
    const string source = """
      ON KEY(1) GOSUB FirstKey
      ON KEY(1) GOSUB 0
      KEY(1) ON
      PRINT LEN(INKEY$)
      END
      FirstKey:
      PRINT "unexpected"
      RETURN
      """;
    Assert.That(Run(source, optimize, keys: [0x3B00], dialect: Dialect.Qb45).Trim(), Is.EqualTo("2"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenPdsEventOffRegion_WhenClockAdvances_ThenDeliveryWaitsForEventOn(bool optimize) {
    const string source = """
      ON TIMER(1) GOSUB Tick
      TIMER ON
      EVENT OFF
      FOR i% = 1 TO 60
        t! = TIMER
      NEXT i%
      PRINT "excluded"
      EVENT ON
      PRINT "finished"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      """;
    var output = Run(source, optimize, dialect: Dialect.Pds71);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "excluded", "tick", "finished" }));
  }

  [TestCase(false, "OFF")]
  [TestCase(true, "OFF")]
  [TestCase(false, "STOP")]
  [TestCase(true, "STOP")]
  public void Execute_GivenExcludedUserSignal_WhenEnabled_ThenPreviousModeDeterminesDelivery(bool optimize, string mode) {
    var source = $$"""
      ON UEVENT GOSUB Received
      UEVENT {{mode}}
      $EVENT OFF
      ! CALL SetUevent
      UEVENT ON
      PRINT "excluded"
      $EVENT ON
      PRINT "finished"
      END
      Received:
      PRINT "received"
      RETURN
      """;
    var expected = mode == "STOP" ? new[] { "excluded", "received", "finished" } : new[] { "excluded", "finished" };
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(expected));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenModuleTimer_WhenProcedureLoops_ThenHandlerRunsBeforeProcedureReturns(bool optimize) {
    const string source = """
      DECLARE SUB Work()
      ON TIMER(1) GOSUB Tick
      TIMER ON
      CALL Work
      PRINT "finished"
      END
      Tick:
      TIMER OFF
      PRINT "tick"
      RETURN
      SUB Work
        FOR i% = 1 TO 60
        NEXT i%
        PRINT "work"
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "tick", "work", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenModuleUserTrap_WhenProcedureSignals_ThenModuleAndLocalStateSurviveReturn(bool optimize) {
    const string source = """
      DECLARE SUB Work()
      total% = 10
      ON UEVENT GOSUB Received
      UEVENT ON
      CALL Work
      PRINT total%
      END
      Received:
      total% = total% + 1
      PRINT "received"
      RETURN
      SUB Work
        n% = 42
        GOSUB SignalIt
        PRINT n%
        EXIT SUB
        SignalIt:
        ! CALL SetUevent
        RETURN
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "received", "42", "11" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenModuleTimer_WhenProcedureDisablesIt_ThenItStaysDisabled(bool optimize) {
    const string source = """
      DECLARE SUB Work()
      ON TIMER(1) GOSUB Tick
      TIMER ON
      CALL Work
      FOR i% = 1 TO 60
        t! = TIMER
      NEXT i%
      PRINT "finished"
      END
      Tick:
      PRINT "unexpected"
      RETURN
      SUB Work
        TIMER OFF
        FOR j% = 1 TO 60
          t! = TIMER
        NEXT j%
      END SUB
      """;
    Assert.That(Run(source, optimize).Trim(), Is.EqualTo("finished"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenActiveModuleHandler_WhenItCallsAnotherProcedure_ThenItDoesNotReenterItself(bool optimize) {
    const string source = """
      DECLARE SUB SignalAgain()
      ON UEVENT GOSUB Received
      UEVENT ON
      ! CALL SetUevent
      PRINT "finished"
      END
      Received:
      PRINT "enter"
      CALL SignalAgain
      UEVENT OFF
      PRINT "leave"
      RETURN
      SUB SignalAgain
        ! CALL SetUevent
        PRINT "inside"
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "enter", "inside", "leave", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenProcedureInterrupt_WhenHandlerReturnsToLabel_ThenOriginalModuleResumes(bool optimize) {
    const string source = """
      DECLARE SUB Work()
      n% = 17
      ON UEVENT GOSUB Received
      UEVENT ON
      CALL Work
      PRINT "unexpected"
      END
      Received:
      PRINT "received"
      RETURN Done
      Done:
      PRINT n%
      END
      SUB Work
        ! CALL SetUevent
        PRINT "unexpected"
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "received", "17" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenModuleGosub_WhenNestedProcedureTrapReturnsToLabel_ThenOlderGosubIsPreserved(bool optimize) {
    const string source = """
      DECLARE SUB Work()
      ON UEVENT GOSUB Received
      UEVENT ON
      GOSUB Outer
      PRINT "finished"
      END
      Outer:
      CALL Work
      PRINT "unexpected"
      RETURN
      Received:
      PRINT "received"
      RETURN Done
      Done:
      RETURN
      SUB Work
        ! CALL SetUevent
        PRINT "unexpected"
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "received", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenNonlocalEventReturn_WhenNextSignalArrives_ThenHandlerIsNotStuckBusy(bool optimize) {
    const string source = """
      DECLARE SUB Work()
      ON UEVENT GOSUB Received
      UEVENT ON
      CALL Work
      PRINT "unexpected"
      END
      Received:
      n% = n% + 1
      IF n% = 1 THEN RETURN Done
      PRINT "second"
      RETURN
      Done:
      ! CALL SetUevent
      PRINT "finished"
      END
      SUB Work
        ! CALL SetUevent
        PRINT "unexpected"
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "second", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenDeclaredSetUevent_WhenCalled_ThenHandlerRuns(bool optimize) {
    const string source = """
      DECLARE SUB SetUevent()
      ON UEVENT GOSUB Received
      UEVENT ON
      CALL SetUevent
      PRINT "finished"
      END
      Received:
      PRINT "received"
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "received", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenSourceDefinedSetUevent_WhenCalled_ThenSourceBodyRuns(bool optimize) {
    const string source = """
      DECLARE SUB SetUevent()
      CALL SetUevent
      PRINT "finished"
      END
      SUB SetUevent
        PRINT "user-defined"
      END SUB
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "user-defined", "finished" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenRuntimeStep_WhenHandlerChangesItsSource_ThenLoopRetainsCapturedStep(bool optimize) {
    const string source = """
      delta% = 2
      ON UEVENT GOSUB Handler
      UEVENT ON
      FOR i% = 1 TO 5 STEP delta%
        IF i% = 1 THEN
          ! CALL SetUevent
        END IF
        PRINT i%
      NEXT i%
      END
      Handler:
      delta% = 10
      UEVENT OFF
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "1", "3", "5" }));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStringSelect_WhenHandlerRunsInArm_ThenSubjectSurvivesUntilRelease(bool optimize) {
    const string source = """
      s$ = "match"
      ON UEVENT GOSUB Handler
      UEVENT ON
      SELECT CASE s$
      CASE "match"
        ! CALL SetUevent
        PRINT "matched"
      CASE ELSE
        PRINT "unexpected"
      END SELECT
      PRINT s$
      END
      Handler:
      s$ = "changed"
      UEVENT OFF
      RETURN
      """;
    var output = Run(source, optimize);
    Assert.That(output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()), Is.EqualTo(new[] { "matched", "changed" }));
  }
}
