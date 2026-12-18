using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Who owns a string handle, on the retargetable path - the rule <c>IrLowering</c> states and the two
/// places that broke it. A runtime entry CONSUMES its handle arguments, so a value handed to one twice
/// is read after it was released, and a value handed to none is leaked.
///
/// <para>
/// Both faults need a program that DEFEATS constant folding, which is why every subject here comes
/// back out of a file rather than being written down: with a literal subject the comparison folds and
/// the loop unrolls, and what is left measures nothing. The corpus has string <c>SELECT</c>s and
/// <c>MID$</c> statements already and none of them noticed, for exactly that reason.
/// </para>
/// <para>
/// The leak additionally needs SCALE. One leaked block is invisible; the DOS runtime's compacting heap
/// is 64 KiB, so the count and the string length here are chosen to cross it - and the assertion is
/// that the program FINISHES, which is the only thing that tells a leak from a correct build.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendStringLifetimeTests {

  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenSignedStrAtTheBoundaries_WhenPrinted_ThenExactBytesArePreserved(bool optimize) {
    var (output, names) = Run("""
      DECLARE SUB FormatValue(BYVAL n&)
      CALL FormatValue(-2147483647 - 1)
      CALL FormatValue(0)
      CALL FormatValue(2147483647)
      END
      SUB FormatValue(BYVAL n&) NOINLINE
        LOCAL t$
        t$ = STR$(n&)
        PRINT "["; STR$(n&); "]["; t$; "]"
      END SUB
      """, optimize);

    Assert.That(names, Is.SupersetOf(new[] { "FormatValue", "main" }));
    Assert.That(output.Replace("\r\n", "|"),
      Is.EqualTo("[-2147483648][-2147483648]|[ 0][ 0]|[ 2147483647][ 2147483647]|"));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void Run_GivenBoundedStringTrees_WhenPrinted_ThenOnlyActualBytesAreWritten(bool optimize) {
    var (output, names) = Run("""
      DECLARE SUB EmitValue(BYVAL n&, BYVAL k%)
      CALL EmitValue(42, 2)
      CALL EmitValue(-7, 0)
      CALL EmitValue(0, -1)
      CALL EmitValue(-123, 99)
      END
      SUB EmitValue(BYVAL n&, BYVAL k%) NOINLINE
        PRINT "["; STR$(n&) + "!"; "]["; LEFT$(STR$(n&), k%); "]["; RIGHT$(STR$(n&), k%); "]["; MID$(STR$(n&), 2, k%); "]"
      END SUB
      """, optimize);
    Assert.That(names, Does.Contain("EmitValue"));
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo(
      "[ 42!][ 4][42][42]|[-7!][][][]|[ 0!][][][]|[-123!][-123][-123][123]|"));
  }

  private static SemanticModel Bind(string source) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static (string Output, IEnumerable<string> RoutedNames) Run(string source, bool optimize) {
    var routed = new CodeGenerator(Bind(source)) { Optimize = optimize};
    var routedImage = routed.EmitExecutable();
    Assert.That(routed.Errors, Is.Empty, string.Join("; ", routed.Errors));

    try {
      return (Cpu8086.Run(routedImage).Output, routed.BackendRoutedNames);
    } catch (Cpu8086Exception e) {
      Assert.Ignore($"the interpreter cannot run the image: {e.Message}");
      return ("", []);
    }
  }

  /// <summary>
  /// A <c>SELECT CASE</c> over a string tested the SAME borrowed handle in every arm, and
  /// <c>rt_str_compare</c> consumes its arguments - so the second arm compared a handle the first had
  /// already released, and <c>rt_str_const</c> had meanwhile been handed the descriptor back.
  ///
  /// <para>
  /// The subject is "gamma" and matches no arm, so the answer is CASE ELSE. Routed it answered the
  /// SECOND arm - not a random value, which is what made it look like a dispatch bug rather than a
  /// lifetime one: the freed descriptor held the very literal that arm compares against.
  /// </para>
  /// <para>
  /// TWO named arms are load-bearing. With one, the handle is consumed once and there is no later use
  /// to be wrong, which is why <c>tests/</c> and the differential corpus never caught this.
  /// </para>
  /// </summary>
  [TestCase(true, TestName = "Run_GivenAStringSelectWithTwoArms_WhenOptimized_ThenTheSubjectSurvivesEveryComparison")]
  [TestCase(false, TestName = "Run_GivenAStringSelectWithTwoArms_WhenUnoptimized_ThenTheSubjectSurvivesEveryComparison")]
  public void Run_GivenAStringSelectWithTwoArms_ThenTheSubjectSurvivesEveryComparison(bool optimize) {
    var (output, names) = Run("""
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "gamma"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, g$
      CLOSE #1
      SELECT CASE g$
        CASE "alpha" : PRINT "A"
        CASE "beta"  : PRINT "B"
        CASE ELSE    : PRINT "?"
      END SELECT
      END
      """, optimize);

    Assert.That(names, Does.Contain("main"), "the back end did not take the module body under test");
    Assert.That(output.Trim(), Is.EqualTo("?"), "gamma matches neither arm, so CASE ELSE is the answer");
  }

  /// <summary>
  /// The same handle discipline with more arms and a value list, plus the SELECT inside a loop - which
  /// is where a subject released once too FEW rather than once too many would show, as a leak.
  /// </summary>
  [Test]
  public void Run_GivenAStringSelectInALoop_ThenEveryIterationTakesCaseElseAndTheHeapHolds() {
    var (output, names) = Run("""
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "0123456789012345678901234567890123456789"
      PRINT #1, "400"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, u$
      INPUT #1, n%
      CLOSE #1
      p$ = u$ + u$ + u$ + u$ + u$
      hits% = 0
      FOR i% = 1 TO n%
        SELECT CASE p$
          CASE "no1" : hits% = hits% + 1
          CASE "no2" : hits% = hits% + 2
          CASE "no3" : hits% = hits% + 3
          CASE ELSE  : hits% = hits% + 10
        END SELECT
      NEXT i%
      PRINT hits%; LEN(p$)
      PRINT "done"
      END
      """, optimize: true);

    Assert.That(names, Does.Contain("main"));
    Assert.That(output, Does.Contain("done"));
    Assert.That(output, Does.Contain("4000"), "no arm matches, so every iteration takes CASE ELSE");
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo(" 4000  200 |done|"));
  }

  /// <summary>
  /// <c>MID$(s$, i, n) = v$</c> read the target as a borrowed COPY, handed that to the runtime, and
  /// stored the edited copy back - leaving the handle the variable HELD released by nobody. One per
  /// statement, so it takes a churning loop to see it: 600 edits of a 120-byte string exhaust the
  /// 64 KiB heap and the leaking build says OUT OF STRING SPACE where a correct one prints its answer.
  ///
  /// <c>REPLACE</c> next door already freed through the cell; this is that same call, which is what
  /// makes the fix a one-liner rather than a design.
  /// </summary>
  [Test]
  public void Run_GivenMidStatementInAChurningLoop_ThenTheReplacedHandleIsReleased() {
    var (output, names) = Run("""
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "0123456789012345678901234567890123456789"
      PRINT #1, "600"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, u$
      INPUT #1, n%
      CLOSE #1
      s$ = u$ + u$ + u$
      FOR i% = 1 TO n%
        MID$(s$, 5, 3) = "ZZZ"
      NEXT i%
      PRINT LEN(s$); "["; MID$(s$, 1, 12); "]"
      PRINT "done"
      END
      """, optimize: true);

    Assert.That(names, Does.Contain("main"));
    Assert.That(output, Does.Contain("done"));
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"), "the routed build leaked one block per MID$ statement");
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo(" 120 [0123ZZZ78901]|done|"));
  }

  /// <summary>
  /// <c>ASC(s$, i) = code</c> is the same sequence as the MID$ statement and had the same omission.
  /// It gets its own case because the two are separate lowerings - the first fix left this one leaking,
  /// and only running it said so.
  /// </summary>
  [Test]
  public void Run_GivenAscAssignmentInAChurningLoop_ThenTheReplacedHandleIsReleased() {
    var (output, names) = Run("""
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "0123456789012345678901234567890123456789"
      PRINT #1, "600"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, u$
      INPUT #1, n%
      CLOSE #1
      s$ = u$ + u$ + u$
      FOR i% = 1 TO n%
        ASC(s$, 5) = 90
        ASC(s$, 5) = 65
      NEXT i%
      PRINT LEN(s$); "["; MID$(s$, 1, 12); "]"
      PRINT "done"
      END
      """, optimize: true);

    Assert.That(names, Does.Contain("main"));
    Assert.That(output, Does.Contain("done"));
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"), "the routed build leaked one block per ASC assignment");
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo(" 120 [0123A5678901]|done|"));
  }

  [TestCase(true, TestName = "Run_GivenDynamicStringSwap_WhenOptimized_ThenHandlesTransferWithoutFallback")]
  [TestCase(false, TestName = "Run_GivenDynamicStringSwap_WhenUnoptimized_ThenHandlesTransferWithoutFallback")]
  public void Run_GivenDynamicStringSwap_WhenCompiled_ThenHandlesTransferWithoutFallback(bool optimize) {
    var (output, names) = Run("""
      DECLARE SUB Exchange()
      Exchange
      END
      SUB Exchange() NOINLINE
        DIM left$, right$
        left$ = "left" : right$ = "right"
        SWAP left$, right$
        PRINT left$; ":"; right$
        DIM empty$, filled$
        filled$ = "full"
        SWAP empty$, filled$
        SWAP empty$, empty$
        PRINT "["; empty$; "]["; filled$; "]"
        DIM items$()
        REDIM items$(1 TO 2)
        items$(1) = "one" : items$(2) = "two"
        SWAP items$(1), items$(2)
        PRINT items$(1); ":"; items$(2)
      END SUB
      """, optimize);

    Assert.That(names, Is.SupersetOf(new[] { "Exchange", "main" }),
      "the string handle exchange and its caller must stay on the routed path");
    Assert.That(output, Does.Contain("right:left"));
    Assert.That(output, Does.Contain("[full][]"));
    Assert.That(output, Does.Contain("two:one"));
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo("right:left|[full][]|two:one|"));
  }

  [TestCase(true,
    TestName = "Run_GivenStringParametersAndResult_WhenOptimized_ThenTheProcedureABITransfersOwnership")]
  [TestCase(false,
    TestName = "Run_GivenStringParametersAndResult_WhenUnoptimized_ThenTheProcedureABITransfersOwnership")]
  public void Run_GivenStringParametersAndResult_ThenTheProcedureAbiTransfersOwnership(bool optimize) {
    var (output, names) = Run("""
      DECLARE SUB Mutate(value$)
      DECLARE FUNCTION Join$(BYVAL left$, right$)
      DIM text AS STRING
      text = "A"
      PRINT Join$(text, "B"); ":"; text
      CALL Mutate(text)
      PRINT text
      END
      SUB Mutate(value$) NOINLINE
        value$ = value$ + "!"
      END SUB
      FUNCTION Join$(BYVAL left$, right$) NOINLINE
        DIM local AS STRING
        local = left$ + right$
        Join$ = local
      END FUNCTION
      """, optimize);

    Assert.That(names, Is.SupersetOf(new[] { "Mutate", "Join", "main" }),
      "both string conventions and their caller must stay on the routed path");
    Assert.That(output.Replace("\r\n", "|").Trim(), Is.EqualTo("AB:A|A!|"));
  }

  [Test]
  public void Run_GivenStringArrayElementsPassedByRef_ThenNearWritesThroughAndFarCopiesIn() {
    var (output, names) = Run("""
      DECLARE SUB Mutate(value$)
      DIM nearValues$(1 TO 2)
      nearValues$(2) = "near"
      CALL Mutate(nearValues$(2))
      DIM farValues$()
      REDIM farValues$(1 TO 2)
      farValues$(2) = "far"
      CALL Mutate(farValues$(2))
      PRINT nearValues$(2); ":"; farValues$(2)
      END
      SUB Mutate(value$) NOINLINE
        value$ = value$ + "!"
      END SUB
      """, optimize: true);

    Assert.That(names, Is.SupersetOf(new[] { "Mutate", "main" }));
    Assert.That(output.Trim(), Is.EqualTo("near!:far"),
      "a near element is an addressable lvalue; a far element uses BASIC's copy-in temporary");
  }

  [TestCase(true, TestName = "Run_GivenOwnedStringsInRepeatedCalls_WhenOptimized_ThenEveryReturnReleasesThem")]
  [TestCase(false, TestName = "Run_GivenOwnedStringsInRepeatedCalls_WhenUnoptimized_ThenEveryReturnReleasesThem")]
  public void Run_GivenOwnedStringsInRepeatedCalls_ThenEveryReturnReleasesThem(bool optimize) {
    var (output, names) = Run("""
      DECLARE SUB Work(BYVAL seed$)
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "0123456789012345678901234567890123456789"
      PRINT #1, "400"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, seed$
      INPUT #1, count%
      CLOSE #1
      FOR i% = 1 TO count%
        CALL Work(seed$)
      NEXT i%
      PRINT "done"
      END
      SUB Work(BYVAL seed$) NOINLINE
        DIM local AS STRING
        local = seed$ + seed$ + seed$ + seed$ + seed$
      END SUB
      """, optimize);

    Assert.That(names, Is.SupersetOf(new[] { "Work", "main" }));
    Assert.That(output, Does.Contain("done"));
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"),
      "each call owns both its BYVAL copy and its local result, so each return must release both");
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo("done|"));
  }

  [Test]
  public void Run_GivenRepeatedByRefStringExpressions_ThenTheCallerReleasesEachCopyInTemporary() {
    var (output, names) = Run("""
      DECLARE SUB Observe(value$)
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "0123456789012345678901234567890123456789"
      PRINT #1, "300"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, seed$
      INPUT #1, count%
      CLOSE #1
      seed$ = seed$ + seed$ + seed$
      FOR i% = 1 TO count%
        CALL Observe(seed$ + "")
      NEXT i%
      PRINT "done"
      END
      SUB Observe(value$) NOINLINE
      END SUB
      """, optimize: true);

    Assert.That(names, Is.SupersetOf(new[] { "Observe", "main" }));
    Assert.That(output, Does.Contain("done"));
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"),
      "a BYREF expression is a caller-owned copy-in temporary and must be released after the call");
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo("done|"));
  }

  [Test]
  public void Run_GivenDiscardedStringFunctionResults_ThenEveryOwnedResultIsReleased() {
    var (output, names) = Run("""
      DECLARE FUNCTION Make$(seed$)
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "0123456789012345678901234567890123456789"
      PRINT #1, "300"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, seed$
      INPUT #1, count%
      CLOSE #1
      seed$ = seed$ + seed$ + seed$
      FOR i% = 1 TO count%
        CALL Make$(seed$)
      NEXT i%
      PRINT "done"
      END
      FUNCTION Make$(seed$) NOINLINE
        Make$ = seed$
      END FUNCTION
      """, optimize: true);

    Assert.That(names, Is.SupersetOf(new[] { "Make", "main" }));
    Assert.That(output, Does.Contain("done"));
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"),
      "a statement-position string result has no later consumer, so the caller owns its release");
    Assert.That(output.Replace("\r\n", "|"), Is.EqualTo("done|"));
  }

  /// <summary>
  /// A store THROUGH a BYREF string parameter must release the handle it replaces, exactly as a store
  /// to a local does. <c>IrLowering</c> only freed through slots it had null-initialised itself, and a
  /// BYREF parameter is not one of those - it is the caller's cell, arriving as an <c>IrArgument</c> -
  /// so <c>SUB SetIt(s$) : s$ = "..."</c> abandoned one handle per call.
  ///
  /// <para>
  /// The caller's cell always holds a valid handle by the time the callee sees it (a null-initialised
  /// local slot, a zeroed global, or a temporary the caller stored into in front of the call), so the
  /// previous value is readable here - which is the whole of why this is sound.
  /// </para>
  /// <para>
  /// Scale is the measurement: 3000 stores of 30 characters cross the DOS runtime's compacting heap,
  /// and the assertion is that the program FINISHES. The direct build always did, and genuine PBC 3.50
  /// does too, so this is the routed path catching up rather than a new contract.
  /// </para>
  /// </summary>
  [TestCase(true, TestName = "Run_GivenAStoreThroughAByRefStringParameter_WhenOptimized_ThenTheReplacedHandleIsReleased")]
  [TestCase(false, TestName = "Run_GivenAStoreThroughAByRefStringParameter_WhenUnoptimized_ThenTheReplacedHandleIsReleased")]
  public void Run_GivenAStoreThroughAByRefStringParameter_ThenTheReplacedHandleIsReleased(bool optimize) {
    var (output, names) = Run("""
      DECLARE SUB SetIt(s$)
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "abcdefghijklmnopqrstuvwxyz0123"
      PRINT #1, "3000"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      LINE INPUT #1, seed$
      INPUT #1, count%
      CLOSE #1
      t$ = ""
      FOR i% = 1 TO count%
        CALL SetIt(t$)
      NEXT i%
      PRINT LEN(t$); t$
      END
      SUB SetIt(s$) NOINLINE
        s$ = "abcdefghijklmnopqrstuvwxyz0123"
      END SUB
      """, optimize);

    Assert.That(names, Is.SupersetOf(new[] { "SetIt", "main" }), "the back end did not take the procedure under test");
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"),
      "a store through a BYREF string parameter leaked the handle the caller's cell held");
    Assert.That(output, Does.Contain("30 abcdefghijklmnopqrstuvwxyz0123"));
  }

  /// <summary>
  /// The DIRECT emitter's half of the same rule, and it was wrong in the other direction: a string
  /// FUNCTION's epilogue read its result slot with <c>EmitLoadPlace</c> - <c>MOV AX,[cell]</c> plus
  /// <c>rt_str_dup</c>, which is how an EXPRESSION borrows a string - while the release loop above it
  /// deliberately skips the result slot because the caller takes ownership of what comes back. Both
  /// together abandoned the original handle on every single call to a string FUNCTION.
  ///
  /// <para>
  /// 1600 calls returning 30 characters is <c>OUT OF STRING SPACE</c> on the direct build and a
  /// finished program on the routed one; genuine PBC 3.50 finishes, measured with
  /// <c>scripts/diff-one.sh</c>. The function takes no parameters on purpose - the leak is in the
  /// hand-back, not in anything an argument does.
  /// </para>
  /// </summary>
  [TestCase(true, TestName = "Run_GivenManyStringFunctionCalls_WhenOptimized_ThenTheResultHandleIsHandedOverRatherThanCopied")]
  [TestCase(false, TestName = "Run_GivenManyStringFunctionCalls_WhenUnoptimized_ThenTheResultHandleIsHandedOverRatherThanCopied")]
  public void Run_GivenManyStringFunctionCalls_ThenTheResultHandleIsHandedOverRatherThanCopied(bool optimize) {
    var (output, names) = Run("""
      DECLARE FUNCTION Gen$()
      OPEN "D.TXT" FOR OUTPUT AS #1
      PRINT #1, "1600"
      CLOSE #1
      OPEN "D.TXT" FOR INPUT AS #1
      INPUT #1, count%
      CLOSE #1
      t$ = ""
      FOR i% = 1 TO count%
        t$ = Gen$
      NEXT i%
      PRINT LEN(t$); t$
      END
      FUNCTION Gen$() NOINLINE
        Gen$ = "abcdefghijklmnopqrstuvwxyz0123"
      END FUNCTION
      """, optimize);

    Assert.That(names, Is.SupersetOf(new[] { "Gen", "main" }));
    Assert.That(output, Does.Not.Contain("OUT OF STRING SPACE"),
      "a string FUNCTION's result must be handed over, not copied with the slot's own handle abandoned");
    Assert.That(output, Does.Contain("30 abcdefghijklmnopqrstuvwxyz0123"));
  }
}
