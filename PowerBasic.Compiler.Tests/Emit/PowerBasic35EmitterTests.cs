using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Tests.Emit;

/// <summary>
/// The back-emitter (<see cref="PowerBasic35Emitter"/>): turns a bound program back into PB 3.5-compatible
/// PowerBASIC source. Each test binds a snippet, renders it, and (the round-trip contract) re-parses
/// and re-binds the rendered text under the pb35 dialect with zero errors - proving the output is
/// not just plausible text but a program the pb35 front end accepts.
/// </summary>
[TestFixture]
public sealed class PowerBasic35EmitterTests {

  private static string Render(string source, Dialect dialect = Dialect.Pb36) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return PowerBasic35Emitter.Render(model, unit);
  }

  /// <summary>Renders the source, then re-binds the rendered text under pb35; asserts no errors.</summary>
  private static string RenderAndRebind(string source, Dialect dialect = Dialect.Pb35) {
    var basic = Render(source, dialect);
    var unit2 = Parser.Parse(Lexer.Tokenize(basic, "RT.BAS", Dialect.Pb35), "RT.BAS", Dialect.Pb35);
    var model2 = Binder.Bind(unit2, Dialect.Pb35);
    Assert.That(model2.Errors, Is.Empty, $"pb35 re-bind of:\n{basic}\nerrors: " + string.Join("; ", model2.Errors));
    return basic;
  }

  /// <summary>MKQ$ and CVQ are PBC's own, so they stay calls; MKQ$ of a wide value takes its low 64 bits (#1017).</summary>
  [Test]
  public void Render_GivenTheQuadStringOfAWideValue_ThenItIsPbcsOwnCall()
    => Assert.That(RenderAndRebind("DIM u AS INT128\nu = 5\na$ = MKQ$(u)\nPRINT CVQ(a$, 1)\n", Dialect.Pb36),
      Does.Contain("MKQ$(u.q)").And.Contain("CVQ(a$, 1)"));

  /// <summary>
  /// #960: an EXIT IF in a single-line IF leaves the block IF around it. Written as a block it would
  /// leave only itself, so the single-line form is kept; a block EXIT IF stays a block.
  /// </summary>
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Render_GivenExitIfInASingleLineIf_ThenTheLineStaysSingle(Dialect dialect) {
    var basic = RenderAndRebind("n = 1\nIF n > 0 THEN\n  IF n = 1 THEN PRINT \"a\"; : EXIT IF ELSE PRINT \"b\";\n  PRINT \"x\"\n  IF n = 2 THEN\n    EXIT IF\n  END IF\nEND IF\n", dialect);
    Assert.That(basic.ReplaceLineEndings("\n"), Does.Match(@"IF [^\n]+ THEN PRINT ""a""; : EXIT IF ELSE PRINT ""b"";\n"));
    Assert.That(basic.ReplaceLineEndings("\n"), Does.Match(@"IF [^\n]+ THEN\n\s*EXIT IF\n\s*END IF"));
  }

  [Test]
  public void Render_Pb36Ternary_HoistsToTempAndRecompilesUnderPb35() {
    var basic = RenderAndRebind("DIM X AS INTEGER\nX = 0\nDIM Y AS INTEGER\nY = IF(X = 0, 42, 100 \\ X)\nPRINT Y\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("IIF").And.Not.Contain("IF("), "the value-position ternary is hoisted, not emitted as an inline IIF");
    Assert.That(basic, Does.Contain("IF X = 0 THEN"), "hoisted into a real IF/ELSE block (preserving short-circuit)");
  }

  /// <summary>#896: PBC 3.50 has no BYREF and answers it with error 414.</summary>
  [Test]
  public void Render_GivenAByReferenceParameter_ThenByrefIsNotWritten()
    => Assert.That(RenderAndRebind("CALL A(n%)\nSUB A(BYREF k AS INTEGER)\n  k = 1\nEND SUB\n", Dialect.Pb36), Does.Contain("SUB A(k AS INTEGER)"));

  /// <summary>#896: names that are keywords of PBC 3.50 get another name, and the keyword itself stays.</summary>
  [Test]
  public void Render_GivenNamesPbcReserves_ThenOnlyTheNamesChange() {
    var basic = RenderAndRebind("TYPE Point\n  x AS INTEGER\n  len AS INTEGER\nEND TYPE\nDIM p AS Point\np.len = LEN(\"Point\")\nPRINT p.len\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("TYPE Point_").And.Contain("len_ AS INTEGER").And.Contain("DIM p AS Point_").And.Contain("p.len_ = "));
    Assert.That(basic, Does.Not.Contain("LEN_"));
  }

  /// <summary>A pbv variable belongs to PBC's runtime, so it keeps its name.</summary>
  [Test]
  public void Render_GivenAnInternalVariable_ThenItsNameStays()
    => Assert.That(RenderAndRebind("n% = pbvDefSeg\nPOKE &H40:0, 1\nPRINT n%\n", Dialect.Pb36), Does.Contain("pbvDefSeg").And.Not.Contain("pbvDefSeg_"));

  /// <summary>#896: PBC 3.50 passes no TYPE by value (error 480), so the procedure copies it.</summary>
  [Test]
  public void Render_GivenARecordByValue_ThenTheProcedureCopiesIt() {
    var basic = RenderAndRebind("TYPE T\n  a AS INTEGER\nEND TYPE\nDIM v AS T\nCALL A(v)\nSUB A(BYVAL p AS T) NOINLINE\n  p.a = 1\nEND SUB\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("SUB A(p_arg AS T)").And.Contain("DIM p AS LOCAL T").And.Contain("p = p_arg"));
  }

  /// <summary>#896: LOCAL, STATIC and SHARED take no type in PBC 3.50 (error 527); DIM x AS LOCAL type does.</summary>
  [Test]
  public void Render_GivenTypedStorage_ThenItIsWrittenAsADim() {
    var basic = RenderAndRebind("CALL A\nSUB A\n  LOCAL k AS LONG, m%\n  STATIC s AS LONG\n  INCR s: k = s: m% = k: PRINT m%\nEND SUB\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM k AS LOCAL LONG").And.Contain("LOCAL m%").And.Contain("DIM s AS STATIC LONG"));
  }

  /// <summary>#896: SHARED reaches a module variable with a type only if its DIM says AS SHARED.</summary>
  [Test]
  public void Render_GivenATypedModuleVariableNamedInShared_ThenItsDimSaysShared() {
    var basic = RenderAndRebind("DIM g AS LONG, h AS LONG\nCALL A\nPRINT g; h\nSUB A\n  SHARED g\n  g = 7\nEND SUB\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM g AS SHARED LONG").And.Contain("DIM h AS LONG"));
  }

  /// <summary>#896: a label belongs to the whole program in PBC 3.50 (error 466 for the second one).</summary>
  [Test]
  public void Render_GivenTheSameLabelInTwoProcedures_ThenTheSecondIsRenamedWithItsUses() {
    const string body = "\n  GOTO done\n  PRINT 1\ndone:\n  PRINT 2\nEND SUB\n";
    var basic = RenderAndRebind("CALL A\nCALL B\nSUB A" + body + "SUB B" + body, Dialect.Pb36);
    Assert.That(basic, Does.Contain("GOTO done\n").And.Contain("GOTO done_B").And.Contain("done_B:"));
  }

  /// <summary>#896: in PBC 3.50 a function name inside its body calls the function, so a result that is read lives in a local.</summary>
  [Test]
  public void Render_GivenAFunctionThatReadsItsResult_ThenTheResultLivesInALocal() {
    var basic = RenderAndRebind("PRINT F(3)\nFUNCTION F(BYVAL n AS INTEGER) AS LONG NOINLINE\n  F = n\n  IF n > 5 THEN EXIT FUNCTION\n  F = F + 1\nEND FUNCTION\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM F_result AS LOCAL LONG").And.Contain("F_result = F_result + 1").And.Contain("F = F_result: EXIT FUNCTION"));
  }

  /// <summary>#896: ON ERROR in a PBC 3.50 procedure runs the handler in the frame of the procedure that failed.</summary>
  [Test]
  public void Render_GivenATryInAProcedure_ThenItsHandlerIsLocal() {
    var basic = RenderAndRebind("CALL A\nTRY\n  ERROR 5\nCATCH\n  PRINT ERR\nEND TRY\nSUB A\n  TRY\n    ERROR 6\n  CATCH\n    PRINT ERR\n  END TRY\nEND SUB\n", Dialect.Pb36);
    var procedure = basic.IndexOf("SUB A", StringComparison.Ordinal);
    Assert.That(basic[..procedure], Does.Contain("ON ERROR GOTO").And.Not.Contain("LOCAL"));
    Assert.That(basic[procedure..], Does.Contain("ON LOCAL ERROR GOTO").And.Not.Contain("ON ERROR"));
  }

  /// <summary>PBC 3.0 and 3.5 take ON LOCAL ERROR in a procedure and answer it at module level with error 484.</summary>
  [TestCase(Dialect.Pb30, "SUB A\n  ON LOCAL ERROR GOTO 0\nEND SUB\n", true)]
  [TestCase(Dialect.Pb35, "SUB A\n  ON LOCAL ERROR RESUME NEXT\nEND SUB\n", true)]
  [TestCase(Dialect.Pb35, "ON LOCAL ERROR GOTO 0\n", false)]
  public void Bind_GivenOnLocalError_ThenOnlyAProcedureMayUseIt(Dialect dialect, string source, bool accepted) {
    var errors = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect).Errors;
    Assert.That(errors, accepted ? Is.Empty : Is.Not.Empty);
  }

  [Test]
  public void Render_Pb36DimInitializer_EmitsPlainTypedDimPlusAssignment() {
    var basic = RenderAndRebind("DIM N = 100000\nPRINT N\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM N AS LONG"), "the fused DIM splits into a typed declaration (LONG inferred for the wide literal)");
    Assert.That(basic, Does.Contain("N = 100000"), "plus the spliced assignment");
  }

  [Test]
  public void Render_Pb36DefaultParameter_FillsOmittedArgAtCallSite() {
    var basic = RenderAndRebind("DECLARE FUNCTION Pay%(BYVAL X%, BYVAL Y%)\nPRINT Pay%(5)\nFUNCTION Pay%(BYVAL X%, BYVAL Y% = 10)\n  Pay% = X% + Y%\nEND FUNCTION\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("Pay%(5, 10)").Or.Contain("Pay(5, 10)"), "pb35 has no defaults, so the omitted trailing argument is filled in at the call");
  }

  [Test]
  public void Render_Pb36Overloading_RenamesToDistinctNamesAndRecompiles() {
    var basic = RenderAndRebind("DECLARE FUNCTION Area%(BYVAL S%)\nDECLARE FUNCTION Area%(BYVAL W%, BYVAL H%)\nPRINT Area%(4); Area%(3, 5)\nFUNCTION Area%(BYVAL S%)\n  Area% = S% * S%\nEND FUNCTION\nFUNCTION Area%(BYVAL W%, BYVAL H%)\n  Area% = W% * H%\nEND FUNCTION\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("FUNCTION Area__1"), "the second overload gets a distinct pb35 name");
    Assert.That(basic, Does.Contain("Area__1% = W% * H%"), "and its result is assigned through the renamed function, not a stray local");
  }

  [Test]
  public void Render_Pb36ScaledPointer_LowersToByteArithmetic() {
    var basic = RenderAndRebind("DIM A(2) AS INTEGER\nDIM P AS INTEGER PTR\nP = VARPTR(A(0))\nP = P +* 2\nPRINT @P\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("+*"), "scaled pointer arithmetic is lowered to unscaled byte arithmetic");
    Assert.That(basic, Does.Contain("* 2"), "index scaled by the 2-byte element size");
  }

  [Test]
  public void Render_Pb36TryCatchFinally_LowersToOnErrorAndRecompiles() {
    var basic = RenderAndRebind("DIM X AS INTEGER\nTRY\n  X = 1 \\ 0\nCATCH\n  PRINT \"caught\"\nFINALLY\n  PRINT \"done\"\nEND TRY\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("TRY").And.Not.Contain("CATCH"), "TRY/CATCH/FINALLY is lowered to ON ERROR machinery");
    Assert.That(basic, Does.Contain("ON ERROR GOTO"), "a fault routes to the catch label via ON ERROR");
  }

  [Test]
  public void Render_Pb36TryFinallyOnly_SavesErrAndSharesOneFinallyBody() {
    var basic = RenderAndRebind("TRY\n  PRINT \"b\"\nFINALLY\n  PRINT \"fin\"\nEND TRY\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("ERROR ERR"), "the fault edge re-raises the SAVED code - the finally body could change ERR before the re-raise");
      Assert.That(System.Text.RegularExpressions.Regex.Matches(basic, System.Text.RegularExpressions.Regex.Escape("PRINT \"fin\"")).Count,
        Is.EqualTo(1), "the FINALLY body appears once, shared between the normal and fault edges via GOTO");
    });
  }

  [Test]
  public void Render_Pb36TypeAlias_SubstitutesUnderlyingTypeEverywhere() {
    var basic = RenderAndRebind("TYPE Handle AS DWORD\nDIM h AS Handle\nh = 42\nSUB Take(BYVAL x AS Handle)\n  PRINT x\nEND SUB\nTake(h)\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("Handle"), "the alias is fully resolved away - pb35 never sees the name");
      Assert.That(basic, Does.Contain("AS DWORD"), "declarations carry the underlying type");
    });
  }

  [Test]
  public void Render_Pb36ReflectionAndAssert_EmitFoldedLiteralsOnly() {
    var basic = RenderAndRebind("TYPE Point\n  X AS INTEGER\n  Y AS LONG\nEND TYPE\n$ASSERT SIZEOF(Point) = 6\nDIM p AS Point\nPRINT SIZEOF(Point)\nPRINT TYPEOF$(p)\nPRINT FIELDNAME$(Point, 2); FIELDOFFSET(Point, Y)\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("SIZEOF").And.Not.Contain("TYPEOF").And.Not.Contain("FIELDNAME").And.Not.Contain("$ASSERT"), "reflection and assertions leave no trace");
      Assert.That(basic, Does.Contain("PRINT 6"), "SIZEOF folded");
      Assert.That(basic, Does.Contain("\"Point\""), "TYPEOF$ folded to the type name literal");
      Assert.That(basic, Does.Contain("\"Y\"; 2"), "FIELDNAME$/FIELDOFFSET folded");
    });
  }

  [Test]
  public void Render_Pb36TypeMethod_LiftsToSanitizedProcedureAndRecompiles() {
    var basic = RenderAndRebind("TYPE Counter\n  Value AS LONG\n  SUB Bump(BYVAL by AS LONG)\n    THIS.Value = THIS.Value + by\n  END SUB\nEND TYPE\nDIM c AS Counter\nc.Value = 10\nc.Bump(5)\nPRINT c.Value\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("SUB Counter_Bump(THIS AS Counter"), "the method lifts to a THIS-receiver SUB with a pb35-valid name and an explicit passing mode");
    Assert.That(basic, Does.Contain("Counter_Bump c, 5"), "the call resolves to the lifted name with the receiver passed first");
  }

  [Test]
  public void Render_Pb36AnonymousProperty_KeepsBackingFieldInLiftedType() {
    var basic = RenderAndRebind("TYPE Box\n  w AS INTEGER\n  PROPERTY Count AS LONG\nEND TYPE\nDIM b AS Box\nb.Count = 7\nPRINT b.Count\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("S_Count AS LONG"), "the lifted accessors read and write the hidden backing field, so the TYPE declares it");
  }

  [Test]
  public void Render_Pb36TupleFunctionKeywordResult_WritesTheResultBuffer() {
    var basic = RenderAndRebind("FUNCTION DivMod(BYVAL a AS LONG, BYVAL b AS LONG) AS (LONG, LONG)\n  FUNCTION = (a \\ b, a MOD b)\nEND FUNCTION\nq&, r& = DivMod(17, 5)\nPRINT q&; r&\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("FUNCTION.Item"), "a SUB has no FUNCTION result - the store goes through the BYREF buffer");
      Assert.That(basic, Does.Contain("S_sret.Item1 = "));
    });
  }

  [Test]
  public void Render_Pb36TupleTemporaries_AreDeclaredWithTheirType() {
    var basic = RenderAndRebind("DIM a AS LONG, b AS LONG\na = 100000: b = 3\na, b = (b, a)\nPRINT a; b\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM S_destr1 AS LONG").And.Contain("DIM S_destr2 AS LONG"),
      "an undeclared temp would default to SINGLE under pb35 and round a LONG");
  }

  [Test]
  public void Render_Pb36ShiftAndRotateOperators_LowerToPb35Statements() {
    var basic = RenderAndRebind("DIM n AS INTEGER\nn = -16\nPRINT n >> 2; n >>> 12; n <<> 1\nn <<= 3\nPRINT n\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain(" SHR ").And.Not.Contain(" ROL ").And.Not.Contain(" SHL "), "pb35 has no shift operators in expressions");
      Assert.That(basic, Does.Contain("SHIFT RIGHT pbtmp"), "a shift in an expression becomes the statement on a typed temp");
      Assert.That(basic, Does.Contain("ROTATE LEFT pbtmp"));
      Assert.That(basic, Does.Contain("= NOT pbtmp"), "an arithmetic shift of a signed value goes through its complement");
      Assert.That(basic, Does.Contain("SHIFT LEFT n, 3"), "n <<= 3 is the SHIFT statement itself");
    });
  }

  [Test]
  public void Render_Pb36SuffixedArrayInitializer_DeclaresTheBoundsOnce() {
    var basic = RenderAndRebind("DIM p%() = {2, 3}\nDIM m%() = {1, 10 TO 12, ..p%()}\nPRINT UBOUND(m%)\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM m%(5)").And.Not.Contain("AS INTEGER"), "the spread literal is sized, and the suffix is the element type");
  }

  [Test]
  public void Render_Pb36CapturingLambda_MovesTheCaptureIntoASharedCell() {
    var basic = RenderAndRebind("SUB Demo\n  DIM offset AS LONG\n  DIM add AS FUNCTION(LONG) AS LONG\n  offset = 1000\n  add = FUNCTION(x) = x + offset\n  PRINT add(5)\nEND SUB\nDemo\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Contain("DIM Scap_Demo_offset AS SHARED LONG"), "the captured local becomes a module-level cell");
      Assert.That(System.Text.RegularExpressions.Regex.Matches(basic, "SHARED Scap_Demo_offset").Count, Is.EqualTo(2), "named SHARED by the enclosing SUB and the lambda");
      Assert.That(basic, Does.Contain("FUNCTION = x + Scap_Demo_offset"), "the lambda reads the variable itself, by reference");
      Assert.That(basic, Does.Not.Contain("DIM offset"), "the local's DIM became the cell's reset");
    });
  }

  [Test]
  public void Render_Pb36NamedDelegateParameter_IsACodePointer() {
    var basic = RenderAndRebind("TYPE Cmp AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG\nFUNCTION Apply(BYVAL f AS Cmp, BYVAL a AS LONG) AS LONG\n  Apply = f(a, 1)\nEND FUNCTION\nDIM c AS Cmp\nc = FUNCTION(a, b) = a - b\nPRINT Apply(c, 5)\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Contain("BYVAL f AS DWORD"));
      Assert.That(basic, Does.Not.Contain("DIM S_lambda"), "a lambda's result is its FUNCTION name, not a local of the same name");
    });
  }

  [Test]
  public void Render_Pb36CatchReadingErr_ReadsTheSavedCodeAfterResume() {
    var basic = RenderAndRebind("DIM x AS INTEGER\nTRY\n  x = 1 \\ 0\nCATCH\n  PRINT \"caught\"; ERR\nEND TRY\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Contain("RESUME Stryjoin"), "the handler is left with RESUME, so the CATCH runs as ordinary code");
      Assert.That(basic, Does.Contain("PRINT \"caught\"; Stryerr"), "RESUME and ON ERROR GOTO 0 clear ERR, so the CATCH reads the saved code");
    });
  }

  [Test]
  public void Render_Pb36Arena_LiftsToDynamicArrayErasedOnEveryExit() {
    var basic = RenderAndRebind("SUB S(BYVAL n AS INTEGER)\n  ARENA\n    DIM ARENA a(1 TO n) AS INTEGER\n    a(1) = 42\n    PRINT a(1)\n  END ARENA\nEND SUB\nS 3\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("unsupported"));
      Assert.That(basic, Does.Contain("REDIM a(1 TO n) AS INTEGER"));
      Assert.That(basic, Does.Contain("ERASE a"), "the region's release runs on the shared exit");
    });
  }

  [Test]
  public void Render_Pb36OutcomePropagation_ReturnsTheErrorEarly() {
    var basic = RenderAndRebind("FUNCTION P(BYVAL s AS STRING) AS Outcome OF LONG\n  IF LEN(s) = 0 THEN P.ErrorCode = 5 ELSE P.Value = VAL(s)\nEND FUNCTION\nFUNCTION D(BYVAL s AS STRING) AS Outcome OF LONG\n  D.Value = PROPAGATE(P(s)) * 2\nEND FUNCTION\nDIM o AS Outcome OF LONG\no = D(\"21\")\nPRINT o.Value\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("OutcomePropagationExpr"));
      Assert.That(basic, Does.Contain("EXIT SUB"), "a failed Outcome returns from the enclosing (struct-return) FUNCTION");
      Assert.That(basic, Does.Contain("S_sret.Value = S_outcome1.Value * 2"));
    });
  }

  [Test]
  public void Render_Pb36GenericArrayField_KeepsItsLowerBound() {
    var basic = RenderAndRebind("TYPE Bag OF T\n  items(1 TO 8) AS T\nEND TYPE\nDIM b AS Bag OF LONG\nb.items(8) = 7\nPRINT b.items(8)\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("items(1 TO 8) AS LONG"), "items(7) would make b.items(8) run past the field");
  }

  [Test]
  public void Render_Pb36Reduce_DeclaresItsIteratorOnce() {
    var basic = RenderAndRebind("FUNCTION Sq(BYVAL n AS INTEGER) AS LONG\n  DIM i AS INTEGER\n  FOR i = 1 TO n\n    YIELD i * i\n  NEXT\nEND FUNCTION\nFUNCTION Sum(BYVAL a AS LONG, BYVAL v AS LONG) AS LONG\n  Sum = a + v\nEND FUNCTION\nPRINT REDUCE(Sq(4), Sum, 0)\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("$iterator"));
  }

  [Test]
  public void Render_Pb36GeneratorTryAroundYield_ArmsTheCatchAndResumesOutOfIt() {
    var basic = RenderAndRebind("FUNCTION G(BYVAL n AS INTEGER) AS LONG\n  DIM i AS INTEGER\n  FOR i = 1 TO n\n    TRY\n      YIELD 100 \\ (2 - i)\n    CATCH\n      YIELD -ERR\n    END TRY\n  NEXT\nEND FUNCTION\nDIM v AS LONG\nFOR EACH v IN G(3)\n  PRINT v;\nNEXT\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Match(@"ON LOCAL ERROR GOTO S_L\d+"), "the TRY arms its catch label");
      Assert.That(basic, Does.Match(@"RESUME S_L\d+r"), "the catch leaves handler mode before it can YIELD");
      Assert.That(basic, Does.Match(@"-S_L\d+err\b"), "and reads the saved ERR, which RESUME cleared");
    });
  }

  [Test]
  public void Render_Pb36CatchNumberWhen_GuardRunsOnlyAfterEarlierClausesFail() {
    var basic = RenderAndRebind("SUB S(BYVAL code AS INTEGER)\n  TRY\n    ERROR code\n  CATCH 11\n    PRINT \"eleven\"\n  CATCH 61 WHEN code > 60\n    PRINT \"disk\"\n  CATCH\n    PRINT \"other\"\n  END TRY\nEND SUB\nS 61\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("IIF("), "pb35 has no IIF");
      Assert.That(basic.ReplaceLineEndings("\n"), Does.Match(@"ELSE\n\s+DIM pbtmp\d+ AS INTEGER\n\s+IF Stryerr\d+% = 61 THEN"),
        "the guarded clause nests under ELSE, so its WHEN runs only once the number matched and clause 11 did not");
    });
  }

  [Test]
  public void Render_Pb36ShiftInLoopTestAndForLimit_IsHoistedIntoStatements() {
    var basic = RenderAndRebind("DIM n AS INTEGER, k AS INTEGER\nn = 64\nDO WHILE (n >> 1) > 4\n  n = n - 8\nLOOP\nFOR k = 1 TO n >> 3\n  PRINT k;\nNEXT\n", Dialect.Pb36);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Not.Contain("SHR"), "pb35 has no shift operator");
      Assert.That(basic.ReplaceLineEndings("\n"), Does.Match(@"DO\n\s+DIM pbtmp\d+ AS INTEGER\n"), "the loop test is recomputed inside the loop on every pass");
      Assert.That(basic, Does.Contain("EXIT DO"));
      Assert.That(basic, Does.Match(@"FOR k = 1 TO pbtmp\d+"), "the FOR limit, evaluated once, is hoisted before the loop");
    });
  }

  [Test]
  public void Render_Pb36GenericType_MonomorphizesAndRecompiles() {
    var basic = RenderAndRebind("TYPE Box OF T\n  Item AS T\n  SUB Put(BYVAL v AS T)\n    THIS.Item = v\n  END SUB\nEND TYPE\nDIM b AS Box OF LONG\nb.Put(42)\nPRINT b.Item\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("TYPE Box_Long"), "the generic monomorphizes to a concrete TYPE");
    Assert.That(basic, Does.Not.Contain(" AS T"), "the type parameter T is replaced by the concrete type");
  }

  [Test]
  public void Render_Pb36Generator_EmitsEnumeratorTypeStateMachineAndRecompiles() {
    var basic = RenderAndRebind("FUNCTION Squares(BYVAL n AS INTEGER) AS LONG\n  DIM i AS INTEGER\n  FOR i = 1 TO n\n    YIELD i * i\n  NEXT\nEND FUNCTION\nDIM v AS LONG\nFOR EACH v IN Squares(4)\n  PRINT v\nNEXT\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("FUNCTION Squares_MoveNext"), "the generator lowers to a MoveNext state machine");
    Assert.That(basic, Does.Match(@"DIM \w+ AS Squares"), "the enumerator local is declared as the synthesized enumerator TYPE");
  }

  [Test]
  public void Render_Pb36NestedProcedure_CallResolvesToLiftedName() {
    var basic = RenderAndRebind("FUNCTION Outer(n AS INTEGER) AS INTEGER\n  DIM total AS INTEGER\n  SUB Bump\n    total = total + n\n  END SUB\n  Bump\n  Bump\n  Outer = total\nEND FUNCTION\nPRINT Outer(7)\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("Outer_Bump"), "the nested SUB lifts to a qualified pb35 name used at both the call and the definition");
  }

  [Test]
  public void Render_Pb36TypedProcPointer_LowersToDwordThunkAndCallDword() {
    var basic = RenderAndRebind("DECLARE FUNCTION Triple&(BYVAL n AS LONG)\nDIM f AS FUNCTION(LONG) AS LONG\nf = CODEPTR32(Triple&)\nPRINT f(8)\nFUNCTION Triple&(BYVAL n AS LONG)\n  Triple& = n * 3\nEND FUNCTION\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM f AS DWORD"), "a typed proc pointer is a 32-bit code pointer in pb35");
    Assert.That(basic, Does.Contain("CALL DWORD f BDECL ("), "the call goes through CALL DWORD");
    Assert.That(basic, Does.Match(@"SUB Sthunk\d+\(Sp0 AS LONG, Sresult AS LONG\)"), "a thunk adapts the function to a BYREF result");
  }

  [Test]
  public void Render_Pb36InlineLambda_LiftsToThunkedCodePointer() {
    var basic = RenderAndRebind("DIM square AS FUNCTION(LONG) AS LONG\nsquare = FUNCTION(BYVAL x AS LONG) AS LONG = x * x\nPRINT square(9)\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("FUNCTION(BYVAL"), "the lambda is lifted, not emitted as pb36 lambda syntax");
    Assert.That(basic, Does.Match(@"square = CODEPTR32\(Sthunk\d+\)"), "its delegate value is a thunk's code pointer");
  }

  [Test]
  public void Render_Pb36NamedDelegate_RecompilesViaThunk() {
    var basic = RenderAndRebind("TYPE Comparator AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG\nDIM cmp AS Comparator\ncmp = FUNCTION(a, b) = a - b\nPRINT cmp(9, 4)\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM cmp AS DWORD"), "a named-delegate-typed variable is a DWORD code pointer");
    Assert.That(basic, Does.Contain("CALL DWORD cmp BDECL ("), "calls dispatch through the pointer");
  }

  [Test]
  public void Render_PureFunctionFold_EmitsComputedLiteralWhenFoldsSupplied() {
    var src = "FUNCTION Cube&(BYVAL n AS LONG)\n  Cube& = n * n * n\nEND FUNCTION\nPRINT Cube&(4)\n";
    var unit = Parser.Parse(Lexer.Tokenize(src, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty);

    var plain = PowerBasic35Emitter.Render(model, unit);
    Assert.That(plain, Does.Contain("Cube&(4)"), "without the fold map the call is emitted verbatim");

    var folds = PowerBasic.Compiler.CodeGen.OptPureFold.Analyze(model);
    var optimized = PowerBasic35Emitter.Render(model, unit, folds);
    Assert.That(optimized, Does.Contain("PRINT 64"), "with the fold map the pure call folds to its computed literal");
    Assert.That(optimized, Does.Not.Contain("Cube&(4)"), "the call is gone");
  }

  [Test]
  public void Render_SegmentedPokePeek_LowersToScopedDefSegPlusPlainAccess() {
    var basic = RenderAndRebind("POKE &H4000:100, 65\nDIM v AS INTEGER\nv = PEEK(&H4000:100)\nPRINT v\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DEF SEG = 16384"), "the explicit segment lowers to a DEF SEG");
    Assert.That(basic, Does.Contain("POKE 100, 65"), "the poke keeps just the offset");
    Assert.That(basic, Does.Contain("= PEEK(100)"), "the segmented peek is hoisted into a temp read as PEEK(offset)");
    Assert.That(basic, Does.Match(@"DEF SEG = pbtmp\d+"), "the program's own DEF SEG is put back after each access");
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Render_ComparisonChain_StaysLeftAssociative(Dialect dialect) {
    // 'a < b < c' is (a<b)<c in pb36 too: chained comparison was removed, so the pb35 meaning holds
    var basic = Render("DIM a AS INTEGER\nDIM b AS INTEGER\nDIM c AS INTEGER\nDIM r AS INTEGER\nr = a < b < c\n", dialect);
    Assert.That(basic, Does.Not.Contain(" AND "), "no chaining - the comparison stays left-associative");
  }

  [Test]
  public void Render_NullConditional_LowersToHasValueTernary() {
    var basic = RenderAndRebind("TYPE Point\n  X AS LONG\n  Y AS LONG\nEND TYPE\nDIM p AS Point?\np.HasValue = -1\np.Value.Y = 7\nDIM r AS LONG\nr = p?.Y ?? -1\nPRINT r\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("?."), "the null-conditional operator is lowered, not emitted verbatim");
    Assert.That(basic, Does.Contain("IF p.HasValue THEN"), "it short-circuits on HasValue");
    Assert.That(basic, Does.Contain("p.Value.Y"), "reading the value's member when present");
  }

  [Test]
  public void Render_Events_LowerToHandlerArrayAddRemoveAndCallDwordLoop() {
    var basic = RenderAndRebind("TYPE ClickProc AS SUB(BYVAL x AS LONG)\nDECLARE SUB Log1(BYVAL x AS LONG)\nEVENT OnClick AS ClickProc\nOnClick += CODEPTR32(Log1)\nOnClick(42)\nOnClick -= CODEPTR32(Log1)\nSUB Log1(BYVAL x AS LONG)\n  PRINT x\nEND SUB\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM OnClick__evh(0 TO 31) AS DWORD"), "the event lowers to a fixed DWORD handler array");
    Assert.That(basic, Does.Contain("OnClick__evh(OnClick__evn) = CODEPTR32(Log1)"), "+= appends the handler pointer");
    Assert.That(basic, Does.Contain("CALL DWORD OnClick__evh("), "invoking the event calls each handler via CALL DWORD through the array element");
    Assert.That(basic, Does.Match(@"OnClick__evh__a\d+_0& = 42"), "the raise argument is hoisted once into a typed temp (assignment-coerced to the delegate parameter type)");
    Assert.That(basic, Does.Not.Contain("IF -1"), "no artificial IF -1 grouping wrapper survives");
  }

  [Test]
  public void Render_FirstClassEventRaise_AllCallSyntaxesLowerToRaiseLoop() {
    var basic = RenderAndRebind("TYPE P AS SUB(BYVAL x AS LONG)\nDECLARE SUB H(BYVAL x AS LONG)\nEVENT E AS P\nE += H\nE(1)\nE 2\nCALL E(3)\nSUB H(BYVAL x AS LONG)\n  PRINT x\nEND SUB\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("E__evh(E__evn) = CODEPTR32(H)"), "+= with a bare name takes the address implicitly");
    Assert.That(System.Text.RegularExpressions.Regex.Matches(basic, @"CALL DWORD E__evh\(").Count, Is.EqualTo(3), "E(1), E 2 and CALL E(3) each raise");
  }

  [Test]
  public void Render_SubLambda_AndDirectDelegateInvocation_RoundTrips() {
    var basic = RenderAndRebind("DIM x = SUB(y AS INTEGER) PRINT y * 2\nx 15\nCALL x(20)\n", Dialect.Pb36);
    Assert.That(basic, Does.Match(@"SUB S_lambda_1\(BYVAL y AS INTEGER\)"), "the SUB lambda lifts to an anonymous SUB with BYVAL params");
    Assert.That(basic, Does.Contain("x = CODEPTR32(Sthunk1)"), "its value is a thunk code pointer");
    Assert.That(System.Text.RegularExpressions.Regex.Matches(basic, @"CALL DWORD x\b").Count, Is.EqualTo(2), "x 15 and CALL x(20) both invoke through the pointer");
  }

  [Test]
  public void Render_ImplicitCodePtr_OnDelegateAssignment() {
    var basic = RenderAndRebind("DECLARE FUNCTION Triple(BYVAL n AS LONG) AS LONG\nDIM f AS FUNCTION(LONG) AS LONG\nf = Triple\nPRINT f(8)\nFUNCTION Triple(BYVAL n AS LONG) AS LONG\n  Triple = n * 3\nEND FUNCTION\n", Dialect.Pb36);
    Assert.That(basic, Does.Match(@"f = CODEPTR32\(Sthunk\d+\)"), "a bare procedure name assigned to a delegate takes its address implicitly");
  }

  [Test]
  public void Render_ArraySliceSpread_ExpandsToElementReads() {
    var basic = RenderAndRebind("DIM b(4) AS INTEGER\nb(3) = 33\nDIM a = {1, ..b(2 TO 3), ..b(TO ^5), ..b(^2 TO)}\nPRINT a(2)\n", Dialect.Pb36);
    Assert.That(basic, Does.Contain("DIM a(5)"), "1 + slice(2) + slice(1) + slice(2) = 6 elements, sized at compile time");
    Assert.That(basic, Does.Contain("a(1) = b(2)"), "..b(2 TO 3) reads elements 2..3");
    Assert.That(basic, Does.Contain("a(3) = b(0)"), "..b(TO ^5) is element 0 (from-end resolved against UBOUND 4)");
    Assert.That(basic, Does.Contain("a(4) = b(3)"), "..b(^2 TO) starts at UBOUND-2+1 = 3");
  }

  [Test]
  public void Render_Assignment_RoundTripsExpressionWithMinimalParens() {
    var basic = RenderAndRebind("A% = 2 + 3 * 4\nPRINT A%\n");
    Assert.That(basic, Does.Contain("A% = 2 + 3 * 4"), "multiply binds tighter than add - no parens needed");
    Assert.That(basic, Does.Contain("PRINT A%"));
  }

  [Test]
  public void Render_AddsParens_WherePrecedenceRequiresThem() {
    var basic = RenderAndRebind("A% = (2 + 3) * 4\n");
    Assert.That(basic, Does.Contain("(2 + 3) * 4"), "the lower-precedence add under a multiply keeps its parens");
  }

  [Test]
  public void Render_IfThenElse_ReconstructsBlockWithIndentedBody() {
    var basic = RenderAndRebind("IF A% > 0 THEN\n  PRINT \"pos\"\nELSE\n  PRINT \"neg\"\nEND IF\n");
    Assert.That(basic, Does.Contain("IF A% > 0 THEN"));
    Assert.That(basic, Does.Contain("ELSE"));
    Assert.That(basic, Does.Contain("END IF"));
    Assert.That(basic, Does.Contain("  PRINT \"pos\""), "the THEN body is indented one level");
  }

  [Test]
  public void Render_ForLoop_ReconstructsHeaderAndNext() {
    var basic = RenderAndRebind("FOR I% = 1 TO 10 STEP 2\n  PRINT I%\nNEXT\n");
    Assert.That(basic, Does.Contain("FOR I% = 1 TO 10 STEP 2"));
    Assert.That(basic, Does.Contain("NEXT"));
  }

  [Test]
  public void Render_Procedure_ReconstructsSignatureAndBody() {
    var basic = RenderAndRebind("FUNCTION Add%(BYVAL X%, BYVAL Y%)\n  Add% = X% + Y%\nEND FUNCTION\n");
    Assert.That(basic, Does.Contain("FUNCTION Add"));
    Assert.That(basic, Does.Contain("END FUNCTION"));
    Assert.That(basic, Does.Contain("X% + Y%"));
  }

  [Test]
  public void Render_SelectCase_ReconstructsArmsAndElse() {
    var basic = RenderAndRebind("SELECT CASE A%\nCASE 1\n  PRINT \"one\"\nCASE ELSE\n  PRINT \"other\"\nEND SELECT\n");
    Assert.That(basic, Does.Contain("SELECT CASE A%"));
    Assert.That(basic, Does.Contain("CASE 1"));
    Assert.That(basic, Does.Contain("CASE ELSE"));
    Assert.That(basic, Does.Contain("END SELECT"));
  }

  [Test]
  public void Render_FileIo_ReconstructsOpenPrintClose() {
    var basic = RenderAndRebind("OPEN \"R.TXT\" FOR OUTPUT AS #1\nPRINT #1, 6 \\ 2\nCLOSE #1\n");
    Assert.That(basic, Does.Contain("OPEN \"R.TXT\" FOR OUTPUT AS #1"));
    Assert.That(basic, Does.Contain("PRINT #1, 6 \\ 2"), "the file-number expression renders as #1, not a fallback comment");
    Assert.That(basic, Does.Contain("CLOSE #1"));
  }

  [Test]
  public void Render_GetPutWithoutRecordNumber_KeepsThePositionalComma() {
    var basic = RenderAndRebind("DIM S AS STRING\nS = \"HDRX\"\nOPEN \"G.TMP\" FOR BINARY AS #1\nPUT #1, , S\nGET #1, , S\nCLOSE #1\n");
    Assert.That(basic, Does.Contain("PUT #1, , S"), "dropping the empty slot would make S the record number");
    Assert.That(basic, Does.Contain("GET #1, , S"));
  }

  [Test]
  public void Render_OnErrorDisable_EmitsGotoZero() {
    var basic = RenderAndRebind("ON ERROR GOTO Trap\nA% = 1\nON ERROR GOTO 0\nTrap:\nRESUME NEXT\n");
    Assert.That(basic, Does.Contain("ON ERROR GOTO 0"), "the disable form keeps its 0 target");
  }

  [Test]
  public void Render_Type_ReconstructsTypeBlock() {
    var basic = RenderAndRebind("TYPE Pt\n  X AS INTEGER\n  Y AS INTEGER\nEND TYPE\nDIM P AS Pt\nP.X = 5\n");
    Assert.That(basic, Does.Contain("TYPE Pt"));
    Assert.That(basic, Does.Contain("X AS INTEGER"));
    Assert.That(basic, Does.Contain("END TYPE"));
    Assert.That(basic, Does.Contain("P.X = 5"));
  }

  [Test]
  public void Render_Pb36FromEndIndex_LowersToPb35ViaSideTable() {
    // a pb36 value-position construct the binder records a desugar for (arr(^1) -> UBOUND(arr)-1+1)
    // must come back as the pb35 core form, not the pb36 surface syntax.
    var basic = RenderAndRebind("DIM A%(10)\nA%(10) = 7\nDIM L%\nL% = A%(^1)\nPRINT L%\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("^"), "the from-end index is lowered, not emitted as arr(^1)");
    Assert.That(basic, Does.Not.Contain("[unsupported:"), "no node is dropped to a fallback comment");
  }

  [Test]
  public void Render_Pb36InterpolatedString_LowersToConcatenation() {
    // $"...{x}..." has no pb35 form; the binder desugars it to concat/STR$, which must round-trip.
    var basic = RenderAndRebind("DIM N%\nN% = 42\nDIM S$\nS$ = $\"n={N%}\"\nPRINT S$\n", Dialect.Pb36);
    Assert.That(basic, Does.Not.Contain("$\""), "the interpolated string is lowered, not emitted as $\"...\"");
    Assert.That(basic, Does.Not.Contain("[unsupported:"));
  }

  [Test]
  public void Render_NonPb35Dialect_EmitsCompatDirective_AndReboundUnderPb35SetsCompatDialect() {
    // A non-pb35 program is transpiled with a $COMPAT directive so the pb35 recompile replicates the
    // source dialect's runtime quirks (formatting, 16-bit arithmetic, rounding, VAL, ^Z, folding).
    var unit = Parser.Parse(Lexer.Tokenize("A% = 1\nPRINT A%\n", "T.BAS", Dialect.Qb45), "T.BAS", Dialect.Qb45);
    var model = Binder.Bind(unit, Dialect.Qb45);
    var basic = PowerBasic35Emitter.Render(model, unit);
    Assert.That(basic, Does.StartWith("$COMPAT qb45"), "the source dialect is recorded for the pb35 recompile");

    var unit2 = Parser.Parse(Lexer.Tokenize(basic, "RT.BAS", Dialect.Pb35), "RT.BAS", Dialect.Pb35);
    var model2 = Binder.Bind(unit2, Dialect.Pb35);
    Assert.Multiple(() => {
      Assert.That(model2.Errors, Is.Empty, "the $COMPAT program binds clean under pb35");
      Assert.That(model2.CompatDialect, Is.EqualTo(Dialect.Qb45), "$COMPAT qb45 sets the compatibility dialect");
      Assert.That(model2.EffectiveDialect, Is.EqualTo(Dialect.Qb45), "runtime quirk emulation follows the $COMPAT dialect");
    });
  }

  [TestCase(Dialect.Qb45, "", "0")]
  [TestCase(Dialect.Qb45, "OPTION BASE 1\n", "1")]
  public void Render_GivenAnArrayUsedWithoutDim_ThenDimsItWithTheImpliedBounds(Dialect dialect, string optionBase, string lower) {
    // Microsoft BASIC creates such an array on first use (#901); pb35 needs the DIM it implied, or the
    // round-trip recompile reports "unknown array or function"
    var source = optionBase + "A(3) = 5\nB%(2, 10) = 9\nC$(1) = \"Q\"\nPRINT A(3); B%(2, 10); C$(1)\n";
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty);
    var basic = PowerBasic35Emitter.Render(model, unit);
    Assert.Multiple(() => {
      Assert.That(basic, Does.Contain($"DIM A({lower} TO 10)\n"));
      Assert.That(basic, Does.Contain($"DIM B%({lower} TO 10, {lower} TO 10)\n"));
      Assert.That(basic, Does.Contain($"DIM C$({lower} TO 10)\n"));
    });
    var unit2 = Parser.Parse(Lexer.Tokenize(basic, "RT.BAS", Dialect.Pb35), "RT.BAS", Dialect.Pb35);
    Assert.That(Binder.Bind(unit2, Dialect.Pb35).Errors, Is.Empty, "the lifted program binds clean under pb35");
  }

  [Test]
  public void Render_Pb35Source_EmitsNoCompatDirective() {
    var basic = RenderAndRebind("A% = 1\nPRINT A%\n", Dialect.Pb35);
    Assert.That(basic, Does.Not.Contain("$COMPAT"), "pb35 is the identity target - no compatibility directive");
  }

  [Test]
  public void Render_NeverDropsAStatement_NoFallbackComment() {
    var basic = RenderAndRebind("PRINT \"hi\"\n");
    Assert.That(basic, Does.Contain("PRINT \"hi\""));
    Assert.That(basic, Does.Not.Contain("[unsupported:"), "a plain PRINT needs no fallback comment");
  }

  [Test]
  public void Render_GivenCircleWithOmittedAnglesAndStyledLine_ThenPreservesPositionalArguments() {
    const string source = """
      SCREEN 12
      LINE (20, 20)-(60, 40), 6, , &HAAAA
      LINE (20, 20)-(60, 40), , B, &H5555
      CIRCLE (120, 100), 22, 9, , , 1.5
      CIRCLE (120, 100), 22, , , , 0.5
      """;
    var basic = RenderAndRebind(source, Dialect.Qb45);
    var reparsed = Parser.Parse(Lexer.Tokenize(basic, "RT.BAS", Dialect.Pb35), "RT.BAS", Dialect.Pb35);
    var lines = reparsed.Statements.OfType<LineStmt>().ToArray();
    var circles = reparsed.Statements.OfType<CircleStmt>().ToArray();
    Assert.Multiple(() => {
      Assert.That(lines, Has.Length.EqualTo(2));
      Assert.That(lines[0].Color, Is.Not.Null);
      Assert.That(lines[0].Box, Is.False);
      Assert.That(lines[0].Style, Is.Not.Null, "styled LINE must keep its style mask");
      Assert.That(lines[1].Color, Is.Null);
      Assert.That(lines[1].Box, Is.True);
      Assert.That(lines[1].Style, Is.Not.Null, "styled box LINE must keep omitted color and style mask");

      Assert.That(circles, Has.Length.EqualTo(2));
      Assert.That(circles[0].Color, Is.Not.Null);
      Assert.That(circles[0].Start, Is.Null, "omitted CIRCLE start angle must stay null");
      Assert.That(circles[0].End, Is.Null, "omitted CIRCLE end angle must stay null");
      Assert.That(circles[0].Aspect, Is.Not.Null, "CIRCLE aspect must stay in the aspect slot");
      Assert.That(circles[1].Color, Is.Null);
      Assert.That(circles[1].Start, Is.Null);
      Assert.That(circles[1].End, Is.Null);
      Assert.That(circles[1].Aspect, Is.Not.Null);
    });
  }
}
