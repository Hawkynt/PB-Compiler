using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Emit.Omf;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// Automatic per-convention name decoration (docs/LINKER.md, issue #591): a procedure declared with a
/// foreign calling convention and no <c>ALIAS</c> links under the public its C compiler would have
/// written - CDECL <c>_name</c>, STDCALL <c>_name@N</c>, PASCAL <c>NAME</c>, the three FASTCALL
/// identities <c>@name</c> and WATCALL <c>name_</c>. An explicit <c>ALIAS</c> still names the symbol
/// verbatim, and BASIC keeps the plain name every PB unit has always exported.
/// </summary>
[TestFixture]
public sealed class ExternalNameDecorationTests {

  private static SemanticModel Bind(string source, Dialect dialect = Dialect.Pb36) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  private static PbuFile Unit(string source) {
    var generator = new CodeGenerator(Bind(source));
    var unit = generator.EmitUnit("DECOR");
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return unit;
  }

  // Given an external declared under <convention> with no ALIAS,
  // When a unit calls it,
  // Then the unit imports the convention's decorated public.
  [TestCase("", "Ext")]
  [TestCase("CDECL", "_Ext")]
  [TestCase("STDCALL", "_Ext@4")]                 // two BYVAL INTEGER stack words
  [TestCase("PASCAL", "EXT")]
  [TestCase("FASTCALL", "@Ext")]
  [TestCase("MSFASTCALL", "@Ext")]
  [TestCase("BCFASTCALL", "@Ext")]
  [TestCase("WATCALL", "Ext_")]
  public void Import_GivenConventionWithoutAlias_ThenTheDecoratedPublicIsImported(string convention, string expected) {
    var unit = Unit($"""
      $COMPILE UNIT
      DECLARE FUNCTION Ext {convention} (BYVAL a AS INTEGER, BYVAL b AS INTEGER) AS INTEGER
      FUNCTION UseIt(BYVAL n AS INTEGER) AS INTEGER
        UseIt = Ext(n, 7)
      END FUNCTION
      """);
    Assert.That(unit.Imports.Select(import => import.Name), Does.Contain(expected));
  }

  [Test]
  public void Import_GivenStdcallByRefParameters_ThenEachCountsOneWordInTheSuffix() {
    var unit = Unit("""
      $COMPILE UNIT
      DECLARE SUB Keep STDCALL (a AS LONG, b AS DOUBLE, BYVAL c AS DOUBLE)
      SUB UseIt
        DIM x AS LONG, y AS DOUBLE
        CALL Keep(x, y, 1.5)
      END SUB
      """);
    Assert.That(unit.Imports.Select(import => import.Name), Does.Contain("_Keep@12"));   // 2 + 2 + 8
  }

  [Test]
  public void Import_GivenAlias_ThenTheAliasIsUsedVerbatim() {
    var unit = Unit("""
      $COMPILE UNIT
      DECLARE FUNCTION Ext STDCALL ALIAS "exact_name" (BYVAL a AS INTEGER) AS INTEGER
      FUNCTION UseIt(BYVAL n AS INTEGER) AS INTEGER
        UseIt = Ext(n)
      END FUNCTION
      """);
    Assert.That(unit.Imports.Select(import => import.Name),
      Does.Contain("exact_name").And.No.Contain("_Ext@2"));
  }

  // Given a procedure DEFINED under a convention,
  // When the unit is emitted,
  // Then its public carries the same decoration, so a C caller - and a BASIC importer that
  // declares it with the same convention - finds it without either side writing an ALIAS.
  [TestCase("CDECL", "_Twice")]
  [TestCase("STDCALL", "_Twice@2")]
  [TestCase("PASCAL", "TWICE")]
  [TestCase("WATCALL", "Twice_")]
  public void Export_GivenDefinedConvention_ThenThePublicIsDecorated(string convention, string expected) {
    var unit = Unit($"""
      $COMPILE UNIT
      FUNCTION Twice {convention} (BYVAL n AS INTEGER) AS INTEGER
        Twice = n + n
      END FUNCTION
      """);
    Assert.That(unit.Exports.Select(export => export.Name), Does.Contain(expected));
  }

  // ---- linking a genuine-shaped foreign object without ALIAS -----------------

  private static byte[] Record(byte type, params byte[][] parts) {
    var body = parts.SelectMany(p => p).ToArray();
    return [type, (byte)(body.Length + 1), (byte)((body.Length + 1) >> 8), .. body, 0];
  }
  private static byte[] Str(string s) { var b = Encoding.ASCII.GetBytes(s); return [(byte)b.Length, .. b]; }
  private static byte[] U16(int v) => [(byte)v, (byte)(v >> 8)];

  // STDCALL addone(LONG) AS LONG: x + 1 in DX:AX, RET 4 - published as Microsoft's "_addone@4"
  private static readonly byte[] _addOneStd =
    [0x55, 0x8B, 0xEC, 0x8B, 0x46, 0x04, 0x8B, 0x56, 0x06, 0x05, 0x01, 0x00, 0x83, 0xD2, 0x00, 0x5D, 0xC2, 0x04, 0x00];

  private static PbuFile AddOneStdUnit() {
    byte[] obj = [
      .. Record(0x80, Str("ADDONES")),
      .. Record(0x96, Str("_TEXT"), Str("CODE")),
      .. Record(0x98, [0x28], U16(_addOneStd.Length), [1], [2], [0]),
      .. Record(0x90, [0], [1], Str("_addone@4"), U16(0), [0]),
      .. Record(0xA0, [1], U16(0), _addOneStd),
      .. Record(0x8A, [0]),
    ];
    return OmfToPbu.Convert(OmfReader.ReadObject(obj));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenStdcallObjectAndNoAlias_ThenTheDecoratedPublicLinksAndRuns(bool optimize) {
    const string source = """
      DECLARE FUNCTION addone STDCALL (BYVAL x AS LONG) AS LONG
      PRINT addone(41)
      PRINT addone(99)
      PRINT 7
      END
      """;
    var generator = new CodeGenerator(Bind(source, Dialect.Pb35)) { Optimize = optimize };
    var exe = generator.EmitExecutable([AddOneStdUnit()], []);
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(exe).Output.Trim().Replace("\r\n", "|"), Is.EqualTo("42 | 100 | 7"));
  }
}
