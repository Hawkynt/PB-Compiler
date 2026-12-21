using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A BYTE widened to an INTEGER or a LONG.
///
/// <para>
/// The selector had cases for a bool source, for a word reaching a dword and for either reaching a
/// qword, and none for a BYTE - so every <c>u8 -&gt; i16</c> declined the whole function to the
/// direct emitter. Over the SVGA corpus that one shape was 339 declines, and with its i32 and u16
/// siblings 448: the largest single reason the routing could not take a program.
/// </para>
/// <para>
/// Widening to a LONG took a second fix, and the first diagnosis of it was wrong. Adding the 32-bit
/// pair made five DRAW_* corpus suites fail with <c>Operand size mismatch: DX vs [BP-90]</c>, which
/// looked like a defect in forming that pair. It was not. The staging of a 32-bit CALL ARGUMENT
/// peels a widening cast to its source on the grounds that the source is the narrow value - and its
/// guard read <c>!IsWide(...)</c>, "narrower than 32 bits", which also accepts a BYTE. So the ABI
/// was handed a byte-sized operand to stage into a word register. Unreachable while <c>ZExt u8</c>
/// declined at selection; reachable the moment a BYTE could widen. The peel now requires a WORD
/// source, and a byte falls through to the pair whose low half is the properly extended word.
/// </para>
/// <para>
/// The VALUES are what this asserts, not the encoding. A byte is unsigned in PowerBASIC, so 200
/// widens to 200 and not to -56 - which is exactly what a sign-extension or a half-written move into
/// a register whose high byte still holds something would produce. 200 is chosen because it has the
/// top bit set; 7 would pass against a broken extension.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendByteWideningTests {

  private static (string Output, IEnumerable<string> Routed) Run(string source, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return (Cpu8086.Run(image).Output.Trim().Replace("\r\n", "|"), generator.BackendRoutedNames.ToList());
  }

  private const string _widen = """
    FUNCTION Widen%(BYVAL b AS BYTE) NOINLINE
      Widen% = b
    END FUNCTION

    FUNCTION WidenLong&(BYVAL b AS BYTE) NOINLINE
      WidenLong& = b
    END FUNCTION

    DIM hi AS BYTE
    hi = 200
    PRINT Widen%(hi)
    PRINT WidenLong&(hi)
    PRINT Widen%(255)
    PRINT WidenLong&(255)
    """;

  [TestCase(false, "8086")]
  [TestCase(true, "8086")]
  [TestCase(false, "80386")]
  [TestCase(true, "80386")]
  public void Run_GivenAByteWidened_ThenTheValueIsUnsigned(bool optimize, string cpu) {
    var (output, _) = Run($"$CPU {cpu}\n" + _widen, optimize);

    Assert.That(output, Is.EqualTo("200 | 200 | 255 | 255"),
      "a BYTE is unsigned: 200 widens to 200, not -56, and the high half must be zero");
  }

  /// <summary>
  /// The SIGNED byte, which is the other half of the same question and answers it the other way: a
  /// BYTE is unsigned and an SBYTE is not, so -5 must widen to -5 and 127 stay 127. <c>CBW</c> is the
  /// whole instruction, with <c>CWD</c> carrying the sign on into the high word for the LONG.
  /// </summary>
  private const string _signed = """
    FUNCTION Widen%(BYVAL b AS INT8) NOINLINE
      Widen% = b
    END FUNCTION

    FUNCTION WidenLong&(BYVAL b AS INT8) NOINLINE
      WidenLong& = b
    END FUNCTION

    DIM lo AS INT8
    lo = -5
    PRINT Widen%(lo)
    PRINT WidenLong&(lo)
    lo = -128
    PRINT Widen%(lo)
    PRINT WidenLong&(lo)
    """;

  [TestCase(false, "8086")]
  [TestCase(true, "8086")]
  [TestCase(false, "80386")]
  [TestCase(true, "80386")]
  public void Run_GivenASignedByteWidened_ThenTheSignIsCarried(bool optimize, string cpu) {
    var (output, routed) = Run($"$CPU {cpu}\n" + _signed, optimize);

    Assert.Multiple(() => {
      Assert.That(routed, Does.Contain("Widen"), "i8 -> i16 must route, or the values below say nothing about the selection");
      Assert.That(routed, Does.Contain("WidenLong"), "i8 -> i32 must route");
      Assert.That(output, Is.EqualTo("-5 |-5 |-128 |-128"),
        "an SBYTE is signed: -5 widens to -5, and the high half of the LONG is all ones");
    });
  }

  /// <summary>
  /// The premise: these functions must actually ROUTE. Before the selector learned the byte source
  /// they declined, and the values above would then have come from a fallback - correct, and proving
  /// nothing about this back end.
  /// </summary>
  [Test]
  public void Route_GivenAByteWidened_ThenTheBackEndTakesTheFunctions() {
    var (_, routed) = Run(_widen, optimize: false);

    Assert.Multiple(() => {
      Assert.That(routed, Does.Contain("Widen"), "u8 -> i16 must route");
      Assert.That(routed, Does.Contain("WidenLong"), "u8 -> i32 must route");
    });
  }

  /// <summary>
  /// Two BYTEs widened one after the other (#943). Each widening is staged through AX, and the
  /// copy-chain peephole carried the first one's <c>MOV v,AX</c> past the second one's
  /// <c>MOV AL / XOR AH</c> to its reader: it compared the registers written in between by name, and AL
  /// and AH are not AX by name. The sum read the second byte twice, 182 for 142 + 91. The POKEs keep
  /// the optimizer from knowing the values; the INT8 pair is the sign-extending class of the same shape.
  /// </summary>
  private static string TwoBytes(int left, int right, bool withInt8 = true) => $$"""
    SUB F()
      LOCAL a AS BYTE, b AS BYTE, r AS LONG{{(withInt8 ? ", s AS INT8, t AS INT8" : "")}}
      DEF SEG = VARSEG(a)
      POKE VARPTR(a), {{left}}
      POKE VARPTR(b), {{right}}
      {{(withInt8 ? $"POKE VARPTR(s), {left}\n      POKE VARPTR(t), {right}" : "")}}
      DEF SEG
      r = CLNG(a) + CLNG(b)
      PRINT r
      PRINT CLNG(a) + CLNG(b)
      {{(withInt8 ? "r = CLNG(s) - CLNG(t)\n      PRINT r" : "")}}
    END SUB
    CALL F
    """;

  [TestCase(false, 142, 91, "233 | 233 |-205")]
  [TestCase(true, 142, 91, "233 | 233 |-205")]
  [TestCase(false, 0, 0, "0 | 0 | 0")]
  [TestCase(true, 0, 0, "0 | 0 | 0")]
  [TestCase(false, 255, 255, "510 | 510 | 0")]
  [TestCase(true, 255, 255, "510 | 510 | 0")]
  [TestCase(true, 0, 255, "255 | 255 | 1")]
  public void Run_GivenTwoBytesWidenedInTurn_ThenEachKeepsItsOwnValue(bool optimize, int left, int right, string expected) {
    var (output, _) = Run(TwoBytes(left, right), optimize);

    Assert.That(output, Is.EqualTo(expected));
  }

  /// <summary>pb35 with the optimizer on runs the same peephole; pb35 has no INT8, so only the BYTEs.</summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenTwoBytesWidenedInTurnInPb35_ThenEachKeepsItsOwnValue(bool optimize) {
    var source = TwoBytes(142, 91, withInt8: false);
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    Assert.That(Cpu8086.Run(image).Output.Trim().Replace("\r\n", "|"), Is.EqualTo("233 | 233"));
  }

  [Test]
  public void DosBox_GivenTwoBytesWidenedInTurn_ThenEachKeepsItsOwnValue() {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(TwoBytes(142, 91), "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    var generator = new CodeGenerator(model) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));

    Assert.That(DosBoxRunner.Normalize(DosBoxRunner.Run(image)).Trim().Replace("\n", "|"), Is.EqualTo("233| 233|-205"));
  }
}
