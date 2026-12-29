using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
using static PowerBasic.Compiler.Tests.Syntax.ParserTestHelper;

namespace PowerBasic.Compiler.Tests.Syntax;

[TestFixture]
public sealed class ParserDeclarationTests {

  #region assignment & equates

  [Test]
  public void Parse_GivenSimpleAssignment_WhenParsed_ThenTargetAndValueAreCaptured() {
    var stmt = ParseSingle<AssignStmt>("x = 1");
    Assert.Multiple(() => {
      Assert.That(((NameExpr)stmt.Target).Name, Is.EqualTo("x"));
      Assert.That(((IntegerLiteralExpr)stmt.Value).Value, Is.EqualTo(1));
    });
  }

  [Test]
  public void Parse_GivenLetAssignment_WhenParsed_ThenItIsAnAssignStmt()
    => Assert.That(((NameExpr)ParseSingle<AssignStmt>("LET x = 1").Target).Name, Is.EqualTo("x"));

  [Test]
  public void Parse_GivenArrayElementAssignment_WhenParsed_ThenTargetIsCallOrIndex() {
    var stmt = ParseSingle<AssignStmt>("paletteV(i * 3 + 1) = g");
    Assert.That(stmt.Target, Is.InstanceOf<CallOrIndexExpr>());
  }

  [Test]
  public void Parse_GivenIndexedMemberAssignment_WhenParsed_ThenTargetIsMemberOfIndex() {
    var stmt = ParseSingle<AssignStmt>("ctx.NamedTimers(n).Active = 1");
    Assert.That(((MemberExpr)stmt.Target).Target, Is.InstanceOf<IndexExpr>());
  }

  [Test]
  public void Parse_GivenEquateDefinition_WhenParsed_ThenEquateStmtIsProduced() {
    var stmt = ParseSingle<EquateStmt>("%MAX_SPRITES = 32");
    Assert.Multiple(() => {
      Assert.That(stmt.Name, Is.EqualTo("MAX_SPRITES"));
      Assert.That(((IntegerLiteralExpr)stmt.Value).Value, Is.EqualTo(32));
    });
  }

  #endregion

  #region DIM family

  [Test]
  public void Parse_GivenDimWithType_WhenParsed_ThenTypeIsAttached() {
    var stmt = ParseSingle<DimStmt>("DIM x AS WORD");
    Assert.Multiple(() => {
      Assert.That(stmt.Storage, Is.EqualTo(StorageClass.Dim));
      Assert.That(stmt.Variables, Has.Count.EqualTo(1));
      Assert.That(stmt.Variables[0].Type!.Builtin, Is.EqualTo(BuiltinType.Word));
    });
  }

  [Test]
  public void Parse_GivenLambdaWithUntypedParameters_WhenParsedAsPb36_ThenTypesLeftForTheDelegate() {
    var value = ((AssignStmt)Parse("x = FUNCTION(a, b) = a + b", Dialect.Pb36).Statements[0]).Value;
    Assert.That(value, Is.InstanceOf<LambdaExpr>());
    var lambda = (LambdaExpr)value;
    Assert.Multiple(() => {
      Assert.That(lambda.Parameters, Has.Count.EqualTo(2));
      Assert.That(lambda.Parameters[0].Name, Is.EqualTo("a"));
      Assert.That(lambda.Parameters[0].Type, Is.Null); // inferred later from the delegate
      Assert.That(lambda.ReturnType, Is.Null);
      Assert.That(lambda.Body, Is.InstanceOf<BinaryExpr>());
    });
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  public void Parse_GivenArrowAfterAName_WhenParsed_ThenItIsGreaterEqualAsInPb35(Dialect dialect) {
    // pb36 has no lambda arrow: 'x => e' is the pb35 tolerance for 'x >= e'
    var value = ((AssignStmt)Parse("y = x => x * 2", dialect).Statements[0]).Value;
    Assert.That(value, Is.InstanceOf<BinaryExpr>());
    Assert.That(((BinaryExpr)value).Op, Is.EqualTo(BinaryOp.GreaterEqual));
  }

  [TestCase("y = (a, b) => a + b", "'(a, b) => expression' lambdas were removed in pb36 ('=>' is '>=' again): write FUNCTION(a, b) = <expression>")]
  [TestCase("y = () => 5", "'() => expression' lambdas were removed in pb36 ('=>' is '>=' again): write FUNCTION() = <expression>")]
  [TestCase("y = FUNCTION(BYVAL a AS LONG) AS LONG => a", "'=>' was removed from lambdas in pb36: write FUNCTION(<params>) [AS <type>] = <expression>")]
  [TestCase("y = SUB(BYVAL a AS LONG) => PRINT a", "'=>' was removed from SUB lambdas in pb36: write SUB(<params>) <statement>, with no arrow")]
  [TestCase("FUNCTION Twice(BYVAL n AS INTEGER) AS LONG => n + n", "'=>' was removed from expression-bodied FUNCTIONs in pb36: write FUNCTION Twice(...) [AS <type>] = <expression>")]
  [TestCase("TYPE P\nx AS INTEGER\nFUNCTION Twice() AS INTEGER => THIS.x * 2\nEND TYPE", "'=>' was removed from expression-bodied methods in pb36: write FUNCTION Twice(...) [AS <type>] = <expression>")]
  public void Parse_GivenRetiredArrowForm_WhenPb36_ThenDiagnosticNamesTheEqualsForm(string source, string message) {
    var ex = Assert.Throws<ParserException>(() => Parse(source, Dialect.Pb36));
    Assert.That(ex!.Message, Does.EndWith(message));
  }

  [Test]
  public void Parse_GivenGreaterEqual_WhenParsedAsPb36_ThenComparisonNotLambda() {
    var value = ((AssignStmt)Parse("y = x >= x * 2", Dialect.Pb36).Statements[0]).Value;
    Assert.That(value, Is.InstanceOf<BinaryExpr>());
    Assert.That(((BinaryExpr)value).Op, Is.EqualTo(BinaryOp.GreaterEqual));
  }

  [Test]
  public void Parse_GivenProcPointerType_WhenParsedAsPb36_ThenSignatureIsKept() {
    var unit = Parse("DIM f AS FUNCTION(LONG, INTEGER) AS LONG", Dialect.Pb36);
    var type = ((DimStmt)unit.Statements[0]).Variables[0].Type!;
    Assert.Multiple(() => {
      Assert.That(type.IsProcPtr, Is.True);
      Assert.That(type.ProcParameterTypes, Has.Count.EqualTo(2));
      Assert.That(type.ProcParameterTypes![0].Builtin, Is.EqualTo(BuiltinType.Long));
      Assert.That(type.ProcParameterTypes![1].Builtin, Is.EqualTo(BuiltinType.Integer));
      Assert.That(type.ProcReturnType!.Builtin, Is.EqualTo(BuiltinType.Long));
    });
  }

  [Test]
  public void Parse_GivenSubPointerType_WhenParsedAsPb36_ThenNoReturnType() {
    var unit = Parse("DIM g AS SUB(INTEGER)", Dialect.Pb36);
    var type = ((DimStmt)unit.Statements[0]).Variables[0].Type!;
    Assert.Multiple(() => {
      Assert.That(type.IsProcPtr, Is.True);
      Assert.That(type.ProcParameterTypes, Has.Count.EqualTo(1));
      Assert.That(type.ProcReturnType, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenDimWithMultipleVariables_WhenParsed_ThenAllAreCaptured() {
    var stmt = ParseSingle<DimStmt>("DIM a AS BYTE, b(10) AS WORD, c$");
    Assert.Multiple(() => {
      Assert.That(stmt.Variables, Has.Count.EqualTo(3));
      Assert.That(stmt.Variables[1].ArrayBounds, Has.Count.EqualTo(1));
      Assert.That(stmt.Variables[2].Suffix, Is.EqualTo(TypeSuffix.String));
      Assert.That(stmt.Variables[2].Type, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenDimWithExplicitBounds_WhenParsed_ThenLowerAndUpperAreKept() {
    var stmt = ParseSingle<DimStmt>("DIM y(1 TO 5, 0 TO 3) AS WORD");
    var bounds = stmt.Variables[0].ArrayBounds!;
    Assert.Multiple(() => {
      Assert.That(bounds, Has.Count.EqualTo(2));
      Assert.That(((IntegerLiteralExpr)bounds[0].Lower!).Value, Is.EqualTo(1));
      Assert.That(((IntegerLiteralExpr)bounds[1].Upper).Value, Is.EqualTo(3));
    });
  }

  [Test]
  public void Parse_GivenAStorageWordInATypeClause_WhenParsed_ThenItCountsForThatVariableOnly() {
    var stmt = ParseSingle<DimStmt>("DIM a AS SHARED INTEGER, b AS INTEGER, c AS STATIC LONG, d AS LOCAL LONG");
    Assert.That(stmt.Variables.Select(stmt.StorageOf),
      Is.EqualTo(new[] { StorageClass.Shared, StorageClass.Dim, StorageClass.Static, StorageClass.Local }));
  }

  [Test]
  public void Parse_GivenDimAsSharedType_WhenParsed_ThenItsTypeIsKept() {
    var stmt = ParseSingle<DimStmt>("DIM ctx AS SHARED CursorContextType");
    Assert.Multiple(() => {
      Assert.That(stmt.StorageOf(stmt.Variables[0]), Is.EqualTo(StorageClass.Shared));
      Assert.That(stmt.Variables[0].Type!.UserTypeName, Is.EqualTo("CursorContextType"));
    });
  }

  [Test]
  public void Parse_GivenFixedStringDim_WhenParsed_ThenFixedLengthIsKept() {
    var stmt = ParseSingle<DimStmt>("DIM s AS STRING * 12");
    var type = stmt.Variables[0].Type!;
    Assert.Multiple(() => {
      Assert.That(type.Builtin, Is.EqualTo(BuiltinType.FixedString));
      Assert.That(((IntegerLiteralExpr)type.FixedLength!).Value, Is.EqualTo(12));
    });
  }

  [TestCase("LOCAL i AS INTEGER", StorageClass.Local)]
  [TestCase("STATIC i AS INTEGER", StorageClass.Static)]
  [TestCase("SHARED i AS INTEGER", StorageClass.Shared)]
  [TestCase("PUBLIC i AS INTEGER", StorageClass.Public)]
  public void Parse_GivenStorageKeyword_WhenParsed_ThenStorageClassMatches(string source, StorageClass expected)
    => Assert.That(ParseSingle<DimStmt>(source).Storage, Is.EqualTo(expected));

  /// <summary>
  /// EXT needs its own dialect: PBC 3.0 and 3.5 do not know the word - they read it as a call and
  /// answer "Undefined SUB/FUNCTION reference" - so it is gated to pb36 and cannot be parsed under
  /// the default dialect alongside the storage keywords above.
  /// </summary>
  [Test]
  public void Parse_GivenExtStorage_WhenPb36_ThenStorageClassMatches() {
    var statement = Parse("EXT i AS INTEGER", Dialect.Pb36).Statements.Single();
    Assert.That(statement, Is.InstanceOf<DimStmt>());
    Assert.That(((DimStmt)statement).Storage, Is.EqualTo(StorageClass.Ext));
  }

  [Test]
  public void Parse_GivenCommonSharedBlock_WhenParsed_ThenBlockNameIsKept() {
    var stmt = ParseSingle<DimStmt>("COMMON SHARED /video/ a, b()");
    Assert.Multiple(() => {
      Assert.That(stmt.Storage, Is.EqualTo(StorageClass.Common));
      Assert.That(stmt.SharedFlag, Is.True);
      Assert.That(stmt.CommonBlock, Is.EqualTo("video"));
      Assert.That(stmt.Variables[1].ArrayBounds, Is.Empty);
    });
  }

  [Test]
  public void Parse_GivenRedim_WhenParsed_ThenVariablesAreCaptured() {
    var stmt = ParseSingle<RedimStmt>("REDIM LZWDictionaryStore(4095)");
    Assert.That(stmt.Variables[0].ArrayBounds, Has.Count.EqualTo(1));
  }

  [Test]
  public void Parse_GivenErase_WhenParsed_ThenAllArraysAreListed() {
    var stmt = ParseSingle<EraseStmt>("ERASE a, b");
    Assert.That(stmt.Arrays.Select(a => a.Name), Is.EqualTo(new[] { "a", "b" }));
  }

  #endregion

  #region TYPE / UNION

  [Test]
  public void Parse_GivenTypeDeclaration_WhenParsed_ThenFieldsAreCaptured() {
    var stmt = ParseSingle<TypeDecl>("""
      TYPE SVGAScreen
          XRes AS WORD
          Name AS STRING * 4
          NamedTimers(8) AS NamedTimerType
      END TYPE
      """);
    Assert.Multiple(() => {
      Assert.That(stmt.Name, Is.EqualTo("SVGAScreen"));
      Assert.That(stmt.Fields, Has.Count.EqualTo(3));
      Assert.That(stmt.Fields[1].Type.Builtin, Is.EqualTo(BuiltinType.FixedString));
      Assert.That(stmt.Fields[2].ArrayBounds, Has.Count.EqualTo(1));
      Assert.That(stmt.Fields[2].Type.UserTypeName, Is.EqualTo("NamedTimerType"));
    });
  }

  [Test]
  public void Parse_GivenTypeFieldWithRangeBounds_WhenParsed_ThenLowerBoundIsKept() {
    var stmt = ParseSingle<TypeDecl>("""
      TYPE T
          slots(1 TO 8) AS WORD
      END TYPE
      """);
    Assert.That(((IntegerLiteralExpr)stmt.Fields[0].ArrayBounds![0].Lower!).Value, Is.EqualTo(1));
  }

  [Test]
  public void Parse_GivenUnionDeclaration_WhenParsed_ThenUnionDeclIsProduced() {
    var stmt = ParseSingle<UnionDecl>("""
      UNION Overlay
          w AS WORD
          l AS LONG
      END UNION
      """);
    Assert.That(stmt.Fields, Has.Count.EqualTo(2));
  }

  #endregion

  #region SUB / FUNCTION / DECLARE

  [Test]
  public void Parse_GivenEmptySub_WhenParsed_ThenBodyIsEmpty() {
    var stmt = ParseSingle<SubDecl>("""
      SUB Svga_InitDispatchTable
      END SUB
      """);
    Assert.Multiple(() => {
      Assert.That(stmt.Name, Is.EqualTo("Svga_InitDispatchTable"));
      Assert.That(stmt.Parameters, Is.Empty);
      Assert.That(stmt.Body, Is.Empty);
    });
  }

  [Test]
  public void Parse_GivenSubWithParameters_WhenParsed_ThenModifiersAreCaptured() {
    var stmt = ParseSingle<SubDecl>("""
      SUB Plot(BYVAL x AS WORD, SEG buffer AS ANY, paletteV() AS BYTE, c)
      END SUB
      """);
    Assert.Multiple(() => {
      Assert.That(stmt.Parameters, Has.Count.EqualTo(4));
      Assert.That(stmt.Parameters[0].ByVal, Is.True);
      Assert.That(stmt.Parameters[1].Seg, Is.True);
      Assert.That(stmt.Parameters[1].Type!.Builtin, Is.EqualTo(BuiltinType.Any));
      Assert.That(stmt.Parameters[2].IsArray, Is.True);
      Assert.That(stmt.Parameters[3].Type, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenStaticSub_WhenParsed_ThenStaticFlagIsSet() {
    var stmt = ParseSingle<SubDecl>("""
      SUB Tick STATIC
      END SUB
      """);
    Assert.That(stmt.IsStatic, Is.True);
  }

  [Test]
  public void Parse_GivenFunctionWithReturnType_WhenParsed_ThenReturnTypeIsKept() {
    var stmt = ParseSingle<FunctionDecl>("""
      FUNCTION Cursor_IsVisible AS BYTE
          Cursor_IsVisible = 1
      END FUNCTION
      """);
    Assert.Multiple(() => {
      Assert.That(stmt.ReturnType!.Builtin, Is.EqualTo(BuiltinType.Byte));
      Assert.That(stmt.Body, Has.Count.EqualTo(1));
      Assert.That(stmt.Body[0], Is.InstanceOf<AssignStmt>());
    });
  }

  [Test]
  public void Parse_GivenSuffixedFunctionName_WhenParsed_ThenSuffixIsTheReturnType() {
    var stmt = ParseSingle<FunctionDecl>("""
      FUNCTION GetName$(BYVAL handle AS BYTE)
      END FUNCTION
      """);
    Assert.Multiple(() => {
      Assert.That(stmt.Suffix, Is.EqualTo(TypeSuffix.String));
      Assert.That(stmt.ReturnType, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenDeclareSubWithoutParameters_WhenParsed_ThenParametersAreNull() {
    var stmt = ParseSingle<DeclareStmt>("DECLARE SUB Beep2");
    Assert.Multiple(() => {
      Assert.That(stmt.IsFunction, Is.False);
      Assert.That(stmt.Parameters, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenDeclareFunction_WhenParsed_ThenSignatureIsCaptured() {
    var stmt = ParseSingle<DeclareStmt>("DECLARE FUNCTION Svga_GetPixel(BYVAL x AS WORD, BYVAL y AS WORD) AS BYTE");
    Assert.Multiple(() => {
      Assert.That(stmt.IsFunction, Is.True);
      Assert.That(stmt.Parameters, Has.Count.EqualTo(2));
      Assert.That(stmt.ReturnType!.Builtin, Is.EqualTo(BuiltinType.Byte));
    });
  }

  [Test]
  public void Parse_GivenAndAlso_WhenPb36_ThenLowersToShortCircuitIfExpr() {
    // a ANDALSO b => IF(a, b <> 0, 0)
    var assign = (AssignStmt)Parse("x = a ANDALSO b", Dialect.Pb36).Statements[0];
    var ternary = (IfExpr)assign.Value;
    Assert.Multiple(() => {
      Assert.That(((NameExpr)ternary.Condition).Name, Is.EqualTo("a"));
      Assert.That(((BinaryExpr)ternary.WhenTrue).Op, Is.EqualTo(BinaryOp.NotEqual));
      Assert.That(((IntegerLiteralExpr)ternary.WhenFalse).Value, Is.EqualTo(0));
    });
  }

  [Test]
  public void Parse_GivenOrElse_WhenPb36_ThenLowersToShortCircuitIfExpr() {
    // a ORELSE b => IF(a, -1, b <> 0)
    var assign = (AssignStmt)Parse("x = a ORELSE b", Dialect.Pb36).Statements[0];
    var ternary = (IfExpr)assign.Value;
    Assert.Multiple(() => {
      Assert.That(((IntegerLiteralExpr)ternary.WhenTrue).Value, Is.EqualTo(-1));
      Assert.That(((BinaryExpr)ternary.WhenFalse).Op, Is.EqualTo(BinaryOp.NotEqual));
    });
  }

  [Test]
  public void Parse_GivenTernaryIf_WhenPb36_ThenIfExprWithThreeOperands() {
    var assign = (AssignStmt)Parse("x = IF(c > 0, 1, 2)", Dialect.Pb36).Statements[0];
    var ternary = (IfExpr)assign.Value;
    Assert.Multiple(() => {
      Assert.That(ternary.Condition, Is.InstanceOf<BinaryExpr>());
      Assert.That(((IntegerLiteralExpr)ternary.WhenTrue).Value, Is.EqualTo(1));
      Assert.That(((IntegerLiteralExpr)ternary.WhenFalse).Value, Is.EqualTo(2));
    });
  }

  [Test]
  public void Parse_GivenDimWithInferredInitializer_WhenPb36_ThenInitializerKeptAndTypeNull() {
    var stmt = (DimStmt)Parse("DIM x = 5", Dialect.Pb36).Statements[0];
    Assert.Multiple(() => {
      Assert.That(stmt.Variables[0].Type, Is.Null);
      Assert.That(((IntegerLiteralExpr)stmt.Variables[0].Initializer!).Value, Is.EqualTo(5));
    });
  }

  [Test]
  public void Parse_GivenDimWithObjectInitializer_WhenPb36_ThenNewExprWithFields() {
    var stmt = (DimStmt)Parse("DIM p = NEW Point { .X = 1, .Y = 2 }", Dialect.Pb36).Statements[0];
    var neu = (NewExpr)stmt.Variables[0].Initializer!;
    Assert.Multiple(() => {
      Assert.That(neu.TypeName, Is.EqualTo("Point"));
      Assert.That(neu.Fields.Select(f => f.Field), Is.EqualTo(new[] { "X", "Y" }));
      Assert.That(((IntegerLiteralExpr)neu.Fields[1].Value).Value, Is.EqualTo(2));
    });
  }

  [Test]
  public void Parse_GivenDimWithTypedInitializer_WhenPb36_ThenTypeAndInitializerKept() {
    var stmt = (DimStmt)Parse("DIM n AS LONG = 100000", Dialect.Pb36).Statements[0];
    Assert.Multiple(() => {
      Assert.That(stmt.Variables[0].Type!.Builtin, Is.EqualTo(BuiltinType.Long));
      Assert.That(((IntegerLiteralExpr)stmt.Variables[0].Initializer!).Value, Is.EqualTo(100000));
    });
  }

  [TestCase("p +* i", BinaryOp.PointerAdd)]
  [TestCase("p -* i", BinaryOp.PointerSub)]
  public void Parse_GivenScaledPointerArith_WhenPb36_ThenBinaryExprWithOp(string source, BinaryOp expected) {
    var assign = (AssignStmt)Parse("x = " + source, Dialect.Pb36).Statements[0];
    Assert.That(((BinaryExpr)assign.Value).Op, Is.EqualTo(expected));
  }

  [TestCase("a << b", BinaryOp.ShiftLeft)]
  [TestCase("a >> b", BinaryOp.ShiftRightArith)]
  [TestCase("a >>> b", BinaryOp.ShiftRightLogical)]
  [TestCase("a <<> b", BinaryOp.RotateLeft)]
  [TestCase("a <>> b", BinaryOp.RotateRight)]
  public void Parse_GivenShiftRotateOperator_WhenPb36_ThenBinaryExprWithOp(string source, BinaryOp expected) {
    var assign = (AssignStmt)Parse("x = " + source, Dialect.Pb36).Statements[0];
    Assert.That(((BinaryExpr)assign.Value).Op, Is.EqualTo(expected));
  }

  [TestCase("x = a <<< b", "'<<<' was removed in pb36: write '<<' (it is the same shift)")]
  [TestCase("x <<<= 2", "'<<<=' was removed in pb36: write '<<=' (it is the same shift)")]
  [TestCase("x = a | b", "'|' was removed in pb36: write OR")]
  [TestCase("x |= 4", "'|=' was removed in pb36: write target = target OR value")]
  public void Parse_GivenRetiredOperatorAlias_WhenPb36_ThenDiagnosticNamesTheReplacement(string source, string message) {
    var ex = Assert.Throws<ParserException>(() => Parse(source, Dialect.Pb36));
    Assert.That(ex!.Message, Does.EndWith(message));
  }

  [TestCase("n += 1", BinaryOp.Add)]
  [TestCase("n -= 2", BinaryOp.Subtract)]
  [TestCase("n *= 3", BinaryOp.Multiply)]
  [TestCase("n /= 4", BinaryOp.Divide)]
  [TestCase("n \\= 5", BinaryOp.IntegerDivide)]
  [TestCase("n ^= 6", BinaryOp.Power)]
  public void Parse_GivenCompoundAssignment_WhenPb36_ThenDesugarsToTargetOpValue(string source, BinaryOp expected) {
    var assign = (AssignStmt)Parse(source, Dialect.Pb36).Statements[0];
    var bin = (BinaryExpr)assign.Value;
    Assert.Multiple(() => {
      Assert.That(((NameExpr)assign.Target).Name, Is.EqualTo("n"));
      Assert.That(bin.Op, Is.EqualTo(expected));
      Assert.That(((NameExpr)bin.Left).Name, Is.EqualTo("n"));
    });
  }

  [Test]
  public void Parse_GivenStringConcatCompound_WhenPb36_ThenConcatDesugar() {
    var assign = (AssignStmt)Parse("s$ &= \"x\"", Dialect.Pb36).Statements[0];
    var bin = (BinaryExpr)assign.Value;
    Assert.Multiple(() => {
      Assert.That(bin.Op, Is.EqualTo(BinaryOp.Concat));
      Assert.That(((NameExpr)bin.Left).Suffix, Is.EqualTo(TypeSuffix.String));
      Assert.That(((StringLiteralExpr)bin.Right).Value, Is.EqualTo("x"));
    });
  }

  [Test]
  public void Parse_GivenLambda_WhenPb36_ThenLambdaExprWithParamsAndBody() {
    var assign = (AssignStmt)Parse("x = FUNCTION(BYVAL y AS LONG) AS LONG = y * y", Dialect.Pb36).Statements[0];
    var lambda = (LambdaExpr)assign.Value;
    Assert.Multiple(() => {
      Assert.That(lambda.Parameters, Has.Count.EqualTo(1));
      Assert.That(lambda.ReturnType!.Builtin, Is.EqualTo(BuiltinType.Long));
      Assert.That(lambda.Body, Is.InstanceOf<BinaryExpr>());
    });
  }

  [Test]
  public void Parse_GivenNestedProcedure_WhenPb36_ThenNestedDeclInOuterBody() {
    var unit = Parse("SUB Outer()\nDIM x AS LONG\nSUB Inner()\nx = 1\nEND SUB\nEND SUB", Dialect.Pb36);
    var outer = (SubDecl)unit.Statements[0];
    Assert.That(outer.Body.OfType<SubDecl>().Any(s => s.Name == "Inner"), Is.True);
  }

  [Test]
  public void Parse_GivenArrayInitializer_WhenPb36_ThenElementKindsCaptured() {
    var stmt = (DimStmt)Parse("DIM a%() = {1, 2 TO 4, ..b%}", Dialect.Pb36).Statements[0];
    var lit = (ArrayLiteralExpr)stmt.Variables[0].Initializer!;
    Assert.Multiple(() => {
      Assert.That(lit.Elements[0], Is.InstanceOf<ValueElement>());
      Assert.That(lit.Elements[1], Is.InstanceOf<RangeElement>());
      Assert.That(lit.Elements[2], Is.InstanceOf<SpreadElement>());
    });
  }

  [Test]
  public void Parse_GivenDotDotRangeElement_WhenPb36_ThenRejectedWithToHint() {
    // ranges are the wordy BASIC 'lo TO hi' everywhere; the terse 'lo..hi' form is gone
    var ex = Assert.Throws<ParserException>(() => Parse("DIM a%() = {1..4}", Dialect.Pb36));
    Assert.That(ex!.Message, Does.Contain("TO"), "the error points the user at the TO form");
  }

  [Test]
  public void Parse_GivenFromEndIndex_WhenPb36_ThenFromEndExprArgument() {
    var assign = (AssignStmt)Parse("x = a%(^2)", Dialect.Pb36).Statements[0];
    var call = (CallOrIndexExpr)assign.Value;
    var fromEnd = (FromEndExpr)call.Arguments[0];
    Assert.That(((IntegerLiteralExpr)fromEnd.Index).Value, Is.EqualTo(2));
  }

  [TestCase("DIM EMS a&(10)", ArrayClass.Ems)]
  [TestCase("DIM XMS a&(10)", ArrayClass.Xms)]
  public void Parse_GivenExternalMemoryArray_WhenPb36_ThenArrayClassSet(string source, ArrayClass expected) {
    var stmt = (DimStmt)Parse(source, Dialect.Pb36).Statements[0];
    Assert.That(stmt.Class, Is.EqualTo(expected));
  }

  [Test]
  public void Parse_GivenNamedArgument_WhenPb36_ThenNamedArgExpr() {
    var assign = (AssignStmt)Parse("x = Foo(y := 5)", Dialect.Pb36).Statements[0];
    var call = (CallOrIndexExpr)assign.Value;
    var named = (NamedArgExpr)call.Arguments[0];
    Assert.Multiple(() => {
      Assert.That(named.Name, Is.EqualTo("y"));
      Assert.That(((IntegerLiteralExpr)named.Value).Value, Is.EqualTo(5));
    });
  }

  [Test]
  public void Parse_GivenDefaultParameter_WhenPb36_ThenDefaultValueAndOptionalKept() {
    var unit = Parse("SUB Foo(BYVAL x AS INTEGER, BYVAL y AS INTEGER = 10)\nEND SUB", Dialect.Pb36);
    var sub = (SubDecl)unit.Statements[0];
    Assert.Multiple(() => {
      Assert.That(sub.Parameters[1].Optional, Is.True);
      Assert.That(((IntegerLiteralExpr)sub.Parameters[1].DefaultValue!).Value, Is.EqualTo(10));
      Assert.That(sub.Parameters[0].DefaultValue, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenWithBlock_WhenPb36_ThenDotMembersDesugarToSubjectAccess() {
    // WITH p : .X = 1 : .Y = 2 : END WITH  ->  spliced p.X = 1 : p.Y = 2 (no WITH node)
    var unit = Parse("WITH p\n.X = 1\n.Y = 2\nEND WITH", Dialect.Pb36);
    Assert.That(unit.Statements, Has.Count.EqualTo(2));
    var a0 = (AssignStmt)unit.Statements[0];
    var m0 = (MemberExpr)a0.Target;
    Assert.Multiple(() => {
      Assert.That(m0.Member, Is.EqualTo("X"));
      Assert.That(((NameExpr)m0.Target).Name, Is.EqualTo("p"));
      Assert.That(((MemberExpr)((AssignStmt)unit.Statements[1]).Target).Member, Is.EqualTo("Y"));
    });
  }

  [Test]
  public void Parse_GivenEnum_WhenPb36_ThenMembersCaptured() {
    var unit = Parse("ENUM Color\nRed\nGreen = 5\nBlue\nEND ENUM", Dialect.Pb36);
    var e = (EnumDecl)unit.Statements[0];
    Assert.Multiple(() => {
      Assert.That(e.Name, Is.EqualTo("Color"));
      Assert.That(e.Members.Select(m => m.Name), Is.EqualTo(new[] { "Red", "Green", "Blue" }));
      Assert.That(((IntegerLiteralExpr)e.Members[1].Value!).Value, Is.EqualTo(5));
      Assert.That(e.Members[2].Value, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenExpressionBodiedFunction_WhenPb36_ThenBodyIsSingleResultAssignment() {
    var unit = Parse("FUNCTION Sq&(BYVAL x AS LONG) = x * x", Dialect.Pb36);
    var fn = (FunctionDecl)unit.Statements[0];
    Assert.Multiple(() => {
      Assert.That(fn.Name, Is.EqualTo("Sq"));
      Assert.That(fn.Parameters, Has.Count.EqualTo(1));
      Assert.That(fn.Body, Has.Count.EqualTo(1));
      var assign = (AssignStmt)fn.Body[0];
      Assert.That(((NameExpr)assign.Target).Name, Is.EqualTo("FUNCTION"));
      Assert.That(assign.Value, Is.InstanceOf<BinaryExpr>());
    });
  }

  [Test]
  public void Parse_GivenExpressionBodiedFunctionWithAsType_WhenPb36_ThenReturnTypeAndBodyKept() {
    var unit = Parse("FUNCTION Twice(BYVAL n AS INTEGER) AS LONG = n + n", Dialect.Pb36);
    var fn = (FunctionDecl)unit.Statements[0];
    Assert.Multiple(() => {
      Assert.That(fn.ReturnType!.Builtin, Is.EqualTo(BuiltinType.Long));
      Assert.That(fn.Body, Has.Count.EqualTo(1));
      Assert.That(fn.Body[0], Is.InstanceOf<AssignStmt>());
    });
  }

  [Test]
  public void Parse_GivenExpressionBodiedMethod_WhenPb36_ThenBodyIsSingleResultAssignment() {
    var unit = Parse("TYPE P\nx AS INTEGER\nFUNCTION Twice() AS INTEGER = THIS.x * 2\nEND TYPE", Dialect.Pb36);
    var member = ((TypeDecl)unit.Statements[0]).Members.Single();
    Assert.Multiple(() => {
      Assert.That(member.Kind, Is.EqualTo(TypeMemberKind.Function));
      Assert.That(member.ReturnType!.Builtin, Is.EqualTo(BuiltinType.Integer));
      Assert.That(member.Body, Has.Count.EqualTo(1));
      Assert.That(((NameExpr)((AssignStmt)member.Body[0]).Target).Name, Is.EqualTo("FUNCTION"));
    });
  }

  [Test]
  public void Parse_GivenSpreadWithEmptyParentheses_WhenPb36_ThenWholeArraySpread() {
    var dim = (DimStmt)Parse("DIM m%() = {1, ..p%()}", Dialect.Pb36).Statements[0];
    var spread = (SpreadElement)((ArrayLiteralExpr)dim.Variables[0].Initializer!).Elements[1];
    Assert.That(spread.IsSlice, Is.False, "arr() names the whole array, as it does in a procedure call");
  }

  #endregion

  #region DEF FN / DEFtype / DEF SEG

  [Test]
  public void Parse_GivenSingleLineDefFn_WhenParsed_ThenExpressionBodyIsKept() {
    var stmt = ParseSingle<DefFnDecl>("DEF FNAdd(a, b) = a + b");
    Assert.Multiple(() => {
      Assert.That(stmt.Name, Is.EqualTo("FNAdd"));
      Assert.That(stmt.Parameters, Has.Count.EqualTo(2));
      Assert.That(stmt.Body, Is.InstanceOf<BinaryExpr>());
      Assert.That(stmt.BlockBody, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenBlockDefFn_WhenParsed_ThenBlockBodyIsKept() {
    var stmt = ParseSingle<DefFnDecl>("""
      DEF FNMax(a, b)
          IF a > b THEN FNMax = a ELSE FNMax = b
      END DEF
      """);
    Assert.Multiple(() => {
      Assert.That(stmt.Body, Is.Null);
      Assert.That(stmt.BlockBody, Has.Count.EqualTo(1));
    });
  }

  [Test]
  public void Parse_GivenDefIntRanges_WhenParsed_ThenRangesAreCaptured() {
    var stmt = ParseSingle<DefTypeStmt>("DEFINT a-k, x-z");
    Assert.Multiple(() => {
      Assert.That(stmt.Type, Is.EqualTo(BuiltinType.Integer));
      Assert.That(stmt.Ranges, Is.EqualTo(new[] { ('A', 'K'), ('X', 'Z') }));
    });
  }

  [Test]
  public void Parse_GivenDefSngSingleLetter_WhenParsed_ThenRangeCollapses()
    => Assert.That(ParseSingle<DefTypeStmt>("DEFSNG c").Ranges, Is.EqualTo(new[] { ('C', 'C') }));

  [Test]
  public void Parse_GivenBareDefSeg_WhenParsed_ThenSegmentIsNull()
    => Assert.That(ParseSingle<DefSegStmt>("DEF SEG").Segment, Is.Null);

  [Test]
  public void Parse_GivenDefSegWithAddress_WhenParsed_ThenSegmentIsKept()
    => Assert.That(((IntegerLiteralExpr)ParseSingle<DefSegStmt>("DEF SEG = &HA000").Segment!).Value, Is.EqualTo(unchecked((short)0xA000))); // radix literals read signed (PB 3.1+)

  #endregion

  #region calls

  [Test]
  public void Parse_GivenCallKeyword_WhenParsed_ThenFlagIsSet() {
    var stmt = ParseSingle<CallStmt>("CALL Vga_PutPixel(x, y, c)");
    Assert.Multiple(() => {
      Assert.That(stmt.Name, Is.EqualTo("Vga_PutPixel"));
      Assert.That(stmt.UsedCallKeyword, Is.True);
      Assert.That(stmt.Arguments, Has.Count.EqualTo(3));
    });
  }

  [Test]
  public void Parse_GivenCallWithoutArguments_WhenParsed_ThenArgumentsAreEmpty()
    => Assert.That(ParseSingle<CallStmt>("CALL Timer_Init").Arguments, Is.Empty);

  [Test]
  public void Parse_GivenBareCallWithArguments_WhenParsed_ThenItIsACallStmt() {
    var stmt = ParseSingle<CallStmt>("MyProc a, b + 1");
    Assert.Multiple(() => {
      Assert.That(stmt.UsedCallKeyword, Is.False);
      Assert.That(stmt.Arguments, Has.Count.EqualTo(2));
    });
  }

  [Test]
  public void Parse_GivenBareCallWithParens_WhenParsed_ThenArgumentsAreParsed()
    => Assert.That(ParseSingle<CallStmt>("MyProc(1, 2)").Arguments, Has.Count.EqualTo(2));

  [Test]
  public void Parse_GivenBareIdentifierAlone_WhenParsed_ThenItIsACallWithoutArguments()
    => Assert.That(ParseSingle<CallStmt>("Cursor_Init").Arguments, Is.Empty);

  [Test]
  public void Parse_GivenCallInterrupt_WhenParsed_ThenItBecomesACommand() {
    var stmt = ParseSingle<CommandStmt>("CALL INTERRUPT &H10");
    Assert.Multiple(() => {
      Assert.That(stmt.Keyword, Is.EqualTo("INTERRUPT"));
      Assert.That(((IntegerLiteralExpr)stmt.Arguments[0]!).Value, Is.EqualTo(0x10));
    });
  }

  #endregion

  #region INCR/DECR, SWAP, MID$, LSET/RSET

  [Test]
  public void Parse_GivenIncrWithoutAmount_WhenParsed_ThenAmountIsNull() {
    var stmt = ParseSingle<IncrDecrStmt>("INCR i");
    Assert.Multiple(() => {
      Assert.That(stmt.Increment, Is.True);
      Assert.That(stmt.Amount, Is.Null);
    });
  }

  [Test]
  public void Parse_GivenDecrWithAmount_WhenParsed_ThenAmountIsKept() {
    var stmt = ParseSingle<IncrDecrStmt>("DECR count, 2");
    Assert.Multiple(() => {
      Assert.That(stmt.Increment, Is.False);
      Assert.That(((IntegerLiteralExpr)stmt.Amount!).Value, Is.EqualTo(2));
    });
  }

  [Test]
  public void Parse_GivenSwap_WhenParsed_ThenBothSidesAreCaptured() {
    var stmt = ParseSingle<SwapStmt>("SWAP a, b(2)");
    Assert.Multiple(() => {
      Assert.That(stmt.Left, Is.InstanceOf<NameExpr>());
      Assert.That(stmt.Right, Is.InstanceOf<CallOrIndexExpr>());
    });
  }

  [Test]
  public void Parse_GivenMidAssignment_WhenParsed_ThenAllPartsAreCaptured() {
    var stmt = ParseSingle<MidAssignStmt>("MID$(s$, idx, 1) = CHR$(65)");
    Assert.Multiple(() => {
      Assert.That(((NameExpr)stmt.Target).Name, Is.EqualTo("s"));
      Assert.That(((NameExpr)stmt.Start).Name, Is.EqualTo("idx"));
      Assert.That(((IntegerLiteralExpr)stmt.Length!).Value, Is.EqualTo(1));
      Assert.That(stmt.Value, Is.InstanceOf<CallOrIndexExpr>());
    });
  }

  [Test]
  public void Parse_GivenMidAssignmentWithoutLength_WhenParsed_ThenLengthIsNull()
    => Assert.That(ParseSingle<MidAssignStmt>("MID$(s$, 2) = t$").Length, Is.Null);

  [Test]
  public void Parse_GivenMidAsFunctionOnRightSide_WhenParsed_ThenItStaysAnExpression()
    => Assert.That(ParseSingle<AssignStmt>("c = MID$(s$, 1, 1)").Value, Is.InstanceOf<CallOrIndexExpr>());

  [Test]
  public void Parse_GivenLset_WhenParsed_ThenLeftFlagIsSet() {
    var stmt = ParseSingle<LsetRsetStmt>("LSET buffer$ = data$");
    Assert.That(stmt.IsLeft, Is.True);
  }

  [Test]
  public void Parse_GivenRset_WhenParsed_ThenLeftFlagIsCleared()
    => Assert.That(ParseSingle<LsetRsetStmt>("RSET f$ = v$").IsLeft, Is.False);

  #endregion

  #region labels, asm, meta

  [Test]
  public void Parse_GivenIdentifierLabel_WhenParsed_ThenLabelStmtIsProduced()
    => Assert.That(ParseSingle<LabelStmt>("NextSaveX:").Name, Is.EqualTo("NextSaveX"));

  [Test]
  public void Parse_GivenNumericLineNumber_WhenParsed_ThenLabelUsesTheNumber() {
    var unit = Parse("100 CLS");
    Assert.Multiple(() => {
      Assert.That(((LabelStmt)unit.Statements[0]).Name, Is.EqualTo("100"));
      Assert.That(unit.Statements[1], Is.InstanceOf<CommandStmt>());
    });
  }

  [Test]
  public void Parse_GivenLabelThenStatementOnSameLine_WhenParsed_ThenBothAreProduced() {
    var unit = Parse("Done: RETURN");
    Assert.Multiple(() => {
      Assert.That(unit.Statements[0], Is.InstanceOf<LabelStmt>());
      Assert.That(unit.Statements[1], Is.InstanceOf<ReturnStmt>());
    });
  }

  [Test]
  public void Parse_GivenInlineAsm_WhenParsed_ThenTextIsKept()
    => Assert.That(ParseSingle<InlineAsmStmt>("!MOV ES, emsPageFrame").Text, Is.EqualTo("MOV ES, emsPageFrame"));

  [Test]
  public void Parse_GivenMetaCommand_WhenParsed_ThenArgumentsRunToEndOfLine() {
    var stmt = ParseSingle<MetaStmt>("$STACK 2048");
    Assert.Multiple(() => {
      Assert.That(stmt.Command, Is.EqualTo("STACK"));
      Assert.That(stmt.Arguments, Has.Count.EqualTo(1));
      Assert.That(stmt.Arguments[0].IntegerValue, Is.EqualTo(2048));
    });
  }

  #endregion
}
