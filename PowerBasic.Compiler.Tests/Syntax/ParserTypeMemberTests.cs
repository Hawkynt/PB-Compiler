using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;
using static PowerBasic.Compiler.Tests.Syntax.ParserTestHelper;

namespace PowerBasic.Compiler.Tests.Syntax;

/// <summary>
/// Front-end of PB 3.6 TYPE members: a TYPE block parses SUB / FUNCTION /
/// PROPERTY GET / PROPERTY SET members alongside its fields, gated to pb36.
/// </summary>
[TestFixture]
public sealed class ParserTypeMemberTests {

  private static TypeDecl ParseType(string source) {
    var unit = Parse(source, Dialect.Pb36);
    var decl = unit.Statements.OfType<TypeDecl>().Single();
    return decl;
  }

  private const string _stack =
    "TYPE Stack\n" +
    "  Count AS INTEGER\n" +
    "  Items(1 TO 100) AS LONG\n" +
    "  SUB Push(BYVAL v AS LONG)\n" +
    "    INCR THIS.Count\n" +
    "    THIS.Items(THIS.Count) = v\n" +
    "  END SUB\n" +
    "  FUNCTION Pop() AS LONG\n" +
    "    Pop = THIS.Items(THIS.Count)\n" +
    "    DECR THIS.Count\n" +
    "  END FUNCTION\n" +
    "  PROPERTY GET Size AS INTEGER\n" +
    "    Size = THIS.Count\n" +
    "  END PROPERTY\n" +
    "  PROPERTY SET Size AS INTEGER\n" +
    "    THIS.Count = VALUE\n" +
    "  END PROPERTY\n" +
    "END TYPE";

  [Test]
  public void Parse_GivenTypeWithMembers_WhenPb36_ThenFieldsAndMembersBothCaptured() {
    var decl = ParseType(_stack);
    Assert.Multiple(() => {
      Assert.That(decl.Fields.Select(f => f.Name), Is.EqualTo(new[] { "Count", "Items" }));
      Assert.That(decl.Members, Has.Count.EqualTo(4));
    });
  }

  [Test]
  public void Parse_GivenSubMember_WhenPb36_ThenKindAndParametersCaptured() {
    var push = ParseType(_stack).Members.Single(m => m.Name == "Push");
    Assert.Multiple(() => {
      Assert.That(push.Kind, Is.EqualTo(TypeMemberKind.Sub));
      Assert.That(push.Parameters, Has.Count.EqualTo(1));
      Assert.That(push.Parameters[0].ByVal, Is.True);
      Assert.That(push.ReturnType, Is.Null);
      Assert.That(push.Body, Has.Count.EqualTo(2));
    });
  }

  [Test]
  public void Parse_GivenFunctionMember_WhenPb36_ThenReturnTypeCaptured() {
    var pop = ParseType(_stack).Members.Single(m => m.Name == "Pop");
    Assert.Multiple(() => {
      Assert.That(pop.Kind, Is.EqualTo(TypeMemberKind.Function));
      Assert.That(pop.ReturnType, Is.Not.Null);
      Assert.That(pop.Parameters, Is.Empty);
    });
  }

  [Test]
  public void Parse_GivenPropertyGetAndSet_WhenPb36_ThenBothKindsCaptured() {
    var members = ParseType(_stack).Members.Where(m => m.Name == "Size").ToList();
    Assert.Multiple(() => {
      Assert.That(members.Select(m => m.Kind),
        Is.EquivalentTo(new[] { TypeMemberKind.PropertyGet, TypeMemberKind.PropertySet }));
      Assert.That(members.Single(m => m.Kind == TypeMemberKind.PropertyGet).ReturnType, Is.Not.Null);
      Assert.That(members.Single(m => m.Kind == TypeMemberKind.PropertySet).Parameters, Is.Empty, "the incoming value is VALUE, never a parameter");
      Assert.That(members.Single(m => m.Kind == TypeMemberKind.PropertySet).ReturnType, Is.Not.Null, "SET Size AS INTEGER carries the value type");
    });
  }

  [Test]
  public void Parse_GivenDottedStatementCall_WhenPb36_ThenMemberCallStmt() {
    foreach (var (src, argc) in new[] { ("o.Push 5", 1), ("o.Push(6)", 1), ("o.Clear", 0) }) {
      var stmt = Parse("DIM o AS T\n" + src, Dialect.Pb36).Statements.OfType<MemberCallStmt>().Single();
      Assert.Multiple(() => {
        Assert.That(stmt.Member, Is.EqualTo(src.Contains("Clear") ? "Clear" : "Push"), src);
        Assert.That(((NameExpr)stmt.Receiver).Name, Is.EqualTo("o"), src);
        Assert.That(stmt.Arguments, Has.Count.EqualTo(argc), src);
      });
    }
  }

  [Test]
  public void Parse_GivenAnonymousProperty_WhenPb36_ThenExpandsToAutoGetAndSet() {
    // PROPERTY Count AS LONG (no GET/SET, no body) -> one auto getter + one auto setter
    var members = ParseType("TYPE Box\n  PROPERTY Count AS LONG\nEND TYPE").Members;
    Assert.Multiple(() => {
      Assert.That(members.Select(m => m.Kind),
        Is.EquivalentTo(new[] { TypeMemberKind.PropertyGet, TypeMemberKind.PropertySet }));
      Assert.That(members.All(m => m is { Name: "Count", IsAuto: true }), Is.True);
      Assert.That(members.All(m => m.ReturnType is { Builtin: BuiltinType.Long }), Is.True);
    });
  }

  [Test]
  public void Parse_GivenReadonlyType_WhenPb36_ThenFlagSet() {
    var decl = ParseType("TYPE Vec READONLY\n  x AS LONG\nEND TYPE");
    Assert.That(decl.IsReadonly, Is.True);
  }

  [Test]
  public void Parse_GivenConstructorSub_WhenPb36_ThenSubMemberNamedLikeType() {
    var decl = ParseType("TYPE Point\n  x AS LONG\n  SUB Point(BYVAL px AS LONG)\n    THIS.x = px\n  END SUB\nEND TYPE");
    var ctor = decl.Members.Single();
    Assert.Multiple(() => {
      Assert.That(ctor.Kind, Is.EqualTo(TypeMemberKind.Sub));
      Assert.That(ctor.Name, Is.EqualTo("Point"));
    });
  }

  [Test]
  public void Parse_GivenTypeMember_WhenPb35_ThenRejectedWithRequirementMessage() {
    var ex = Assert.Throws<ParserException>(() => Parse(_stack, Dialect.Pb35));
    Assert.That(ex!.Message, Does.Contain("TYPE methods"));
  }

  [Test]
  public void Parse_GivenPlainTypeWithoutMembers_WhenPb35_ThenStillParses() {
    var decl = (TypeDecl)Parse("TYPE Point\n  X AS INTEGER\n  Y AS INTEGER\nEND TYPE", Dialect.Pb35)
      .Statements.Single(s => s is TypeDecl);
    Assert.Multiple(() => {
      Assert.That(decl.Fields, Has.Count.EqualTo(2));
      Assert.That(decl.Members, Is.Empty);
    });
  }

  private static string ParseError(string typeBody)
    => Assert.Throws<ParserException>(() => Parse("TYPE T\n" + typeBody + "END TYPE\n", Dialect.Pb36))!.Message;

  [TestCase("  PROPERTY GET X() AS LONG\n", "a parameterless PROPERTY GET takes no parentheses: write PROPERTY GET X AS <type>")]
  [TestCase("  PROPERTY SET X() AS LONG\n", "a parameterless PROPERTY SET takes no parentheses: write PROPERTY SET X AS <type>")]
  [TestCase("  PROPERTY SET X(BYVAL v AS LONG)\n    v = v\n  END PROPERTY\n", "the explicit setter parameter was removed in pb36: write PROPERTY SET X AS <type> and read the incoming value as VALUE")]
  [TestCase("  PROPERTY GET X AS LONG => 5\n", "'=>' was removed from PROPERTY one-liners in pb36: write PROPERTY GET X AS <type> = <expression>")]
  [TestCase("  PROPERTY SET X AS LONG => FIELD = VALUE\n", "'=>' was removed from PROPERTY one-liners in pb36: write PROPERTY SET X AS <type> = <expression>")]
  [TestCase("  PROPERTY SET X AS LONG = FIELD = 2 * VALUE\n", "'FIELD =' was removed from PROPERTY SET one-liners in pb36")]
  public void Parse_GivenRemovedPropertyForm_WhenPb36_ThenErrorNamesCanonicalForm(string member, string expected) {
    Assert.That(ParseError(member), Does.Contain(expected));
  }

  [Test]
  public void Parse_GivenBodilessAccessorFollowedByField_WhenPb36_ThenAutoImplementedAndFieldKept() {
    // auto vs block is decided by END PROPERTY, not by what kind of line follows the header
    var decl = ParseType("TYPE P\n  PROPERTY GET X AS LONG\n  y AS LONG\nEND TYPE");
    Assert.Multiple(() => {
      Assert.That(decl.Fields.Select(f => f.Name), Is.EqualTo(new[] { "y" }));
      Assert.That(decl.Members.Single().IsAuto, Is.True);
    });
  }

  [Test]
  public void Parse_GivenBlockAccessorBodyStartingWithFunctionResult_WhenPb36_ThenBlock() {
    var decl = ParseType("TYPE P\n  w AS LONG\n  PROPERTY GET X AS LONG\n    FUNCTION = THIS.w\n  END PROPERTY\n  z AS LONG\nEND TYPE");
    Assert.Multiple(() => {
      Assert.That(decl.Fields.Select(f => f.Name), Is.EqualTo(new[] { "w", "z" }));
      Assert.That(decl.Members.Single().IsAuto, Is.False);
      Assert.That(decl.Members.Single().Body, Has.Count.EqualTo(1));
    });
  }

  [Test]
  public void Parse_GivenOneLinerSet_WhenPb36_ThenBodyStoresTheExpression() {
    var member = ParseType("TYPE P\n  PROPERTY SET X AS LONG = 2 * VALUE\nEND TYPE").Members.Single();
    var store = (AssignStmt)member.Body.Single();
    Assert.That(store.Target, Is.InstanceOf<NameExpr>().With.Property("Name").EqualTo("FIELD"),
      "the one-liner's expression is what the backing field receives");
  }
}
