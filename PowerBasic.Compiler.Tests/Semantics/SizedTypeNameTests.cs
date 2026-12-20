using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// pb36 sized type names: explicit-width spellings of the existing types (INTn / UINTn, plus QWORD).
/// INTEGER stays 16-bit and LONG 32-bit (classic PowerBASIC widths, so the differential harness is
/// untouched), hence INT16 = INTEGER and INT32 = LONG. The names are pb36-only
/// (<see cref="LanguageFeature.SizedTypeNames"/>). The friendly duplicates pb36 once accepted
/// (SHORT, SBYTE, DQUAD/QQUAD/OQUAD, DQWORD/QQWORD, OWORD) are removed and name their replacement.
/// </summary>
[TestFixture]
public sealed class SizedTypeNameTests {

  private static IReadOnlyList<string> Errors(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    return Binder.Bind(unit, Dialect.Pb36).Errors.Select(e => e.Message).ToList();
  }

  private static PbType BindVarType(string keyword) {
    var src = $"DIM x AS {keyword}\n";
    var unit = Parser.Parse(Lexer.Tokenize(src, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Success, Is.True, string.Join("; ", model.Errors));
    return model.ModuleVariables.Values.Single(v => v.Name.Equals("x", System.StringComparison.OrdinalIgnoreCase)).Type;
  }

  [TestCase("INT16", "INTEGER")]
  [TestCase("INT32", "LONG")]
  [TestCase("INT64", "QUAD")]
  [TestCase("UINT8", "BYTE")]
  [TestCase("UINT16", "WORD")]
  [TestCase("UINT32", "DWORD")]
  public void Bind_GivenScalarAlias_ThenResolvesToTheClassicType(string alias, string classic) {
    // the alias and its classic spelling must resolve to the same scalar type (same width, same sign)
    Assert.That(BindVarType(alias), Is.EqualTo(BindVarType(classic)));
  }

  [TestCase("INT128", 16, true)]
  [TestCase("INT256", 32, true)]
  [TestCase("INT512", 64, true)]
  [TestCase("UINT128", 16, false)]
  [TestCase("UINT256", 32, false)]
  [TestCase("UINT512", 64, false)]
  public void Bind_GivenWideName_ThenResolvesToWideIntTypeWithSizeAndSign(string alias, int bytes, bool signed) {
    var type = BindVarType(alias);
    Assert.That(type, Is.InstanceOf<WideIntType>());
    var wide = (WideIntType)type;
    Assert.Multiple(() => {
      Assert.That(wide.ByteSize, Is.EqualTo(bytes));
      Assert.That(wide.Signed, Is.EqualTo(signed));
    });
  }

  [TestCase("INT8", 1, true)]
  [TestCase("UINT64", 8, false)]
  [TestCase("QWORD", 8, false)]
  public void Bind_GivenNewScalarType_ThenResolvesToScalarWithSizeAndSign(string alias, int bytes, bool signed) {
    // INT8 (signed 8-bit) and QWORD/UINT64 (unsigned 64-bit) are genuinely new scalars
    var type = BindVarType(alias);
    Assert.That(type, Is.InstanceOf<ScalarType>());
    var s = (ScalarType)type;
    Assert.Multiple(() => {
      Assert.That(s.ByteSize, Is.EqualTo(bytes));
      Assert.That(s.Signed, Is.EqualTo(signed));
      Assert.That(s.IsFloat, Is.False);
    });
  }

  [Test]
  public void Bind_GivenSizedNameBelowPb36_ThenRejected() {
    Assert.Throws<ParserException>(() =>
      Parser.Parse(Lexer.Tokenize("DIM x AS INT16\n", "t.bas", Dialect.Pb35), "t.bas", Dialect.Pb35));
  }

  [TestCase("SHORT", "INT16 (or INTEGER)")]
  [TestCase("SBYTE", "INT8")]
  [TestCase("DQUAD", "INT128")]
  [TestCase("QQUAD", "INT256")]
  [TestCase("OQUAD", "INT512")]
  [TestCase("DQWORD", "UINT128")]
  [TestCase("QQWORD", "UINT256")]
  [TestCase("OWORD", "UINT512")]
  public void Bind_GivenRemovedFriendlyName_ThenErrorNamesTheReplacement(string removed, string replacement) {
    Assert.That(Errors($"DIM x AS {removed}\n"),
      Is.EqualTo(new[] { $"{removed} was removed in pb36: write {replacement}" }));
  }

  [Test]
  public void Bind_GivenUserTypeNamedLikeRemovedName_ThenUserTypeWins() {
    Assert.That(Errors("TYPE SHORT\n  v AS INTEGER\nEND TYPE\nDIM x AS SHORT\nx.v = 1\n"), Is.Empty);
  }

  [Test]
  public void Bind_GivenIntegerAndLong_ThenStayClassicWidths() {
    // the user's decision: INTEGER stays 16-bit and LONG 32-bit (so the 241-battery harness is safe)
    Assert.That(BindVarType("INT16"), Is.EqualTo(BindVarType("INTEGER")));
    Assert.That(BindVarType("INT32"), Is.EqualTo(BindVarType("LONG")));
    Assert.That(BindVarType("INTEGER"), Is.Not.EqualTo(BindVarType("INT32")), "INTEGER is not 32-bit");
  }
}
