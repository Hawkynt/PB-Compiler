using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class EventPollingLoweringTests {

  private static IrFunction Lower(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, out var why);
    Assert.That(module, Is.Not.Null, $"lowering declined: {why}");
    return module!.FindFunction("main")!;
  }

  [Test]
  public void Lower_GivenSeveralPollingBoundaries_ThenKeyAcquisitionIsEmittedOnce() {
    var main = Lower("""
      ON KEY(1) GOSUB Handler
      KEY(1) ON
      FOR i% = 1 TO 5
        PRINT i%
      NEXT i%
      PRINT "finished"
      END
      Handler:
      KEY(1) OFF
      GOSUB Nested
      RETURN
      Nested:
      PRINT "key"
      RETURN
      """);
    var calls = main.Blocks.SelectMany(b => b.Instructions).OfType<IrCall>();
    Assert.That(calls.Count(c => c.Callee is IrFunction { Name: "rt_event_key_peek" }), Is.EqualTo(1));
  }

  [Test]
  public void Lower_GivenNoEventRegistrations_ThenNoPollingContinuationStorageIsAllocated() {
    var main = Lower("PRINT 1\nEND\n");
    Assert.That(main.Blocks.SelectMany(b => b.Instructions).OfType<IrAlloca>()
      .Any(a => a.Name == "event.poll.resume"), Is.False);
  }

  [TestCase("FOR i% = 1 TO 5 STEP delta%\nPRINT i%\nNEXT i%")]
  [TestCase("FOR x! = 1 TO 5 STEP delta!\nPRINT x!\nNEXT x!")]
  [TestCase("SELECT CASE s$\nCASE \"a\"\nPRINT 1\nCASE ELSE\nPRINT 2\nEND SELECT")]
  public void Lower_GivenValuesLiveAcrossPolling_ThenIrIsVerifiable(string body) {
    var main = Lower("ON UEVENT GOSUB Handler\n" + body + "\nEND\nHandler:\nRETURN\n");
    Assert.That(IrVerifier.Verify(main), Is.Empty);
  }
}
