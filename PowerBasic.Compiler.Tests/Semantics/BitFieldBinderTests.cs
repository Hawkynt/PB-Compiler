using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Tests.Semantics;

/// <summary>
/// pb36 bit-field members: <c>Flags AS BIT * n</c> (n = 1..64) packs densely into hidden
/// <c>$bits</c> containers - BYTE or WORD for fields of up to 16 bits, DWORD for 17..32, QWORD for
/// 33..64; reads desugar to <c>(container >> offset) AND mask</c> and
/// writes to a read-modify-write that preserves the neighbouring fields. A compile-time constant
/// outside 0..2^n-1 is a bind error. No new codegen - pure binder desugar.
/// </summary>
[TestFixture]
public sealed class BitFieldBinderTests {

  private static SemanticModel Bind(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Success, Is.True, string.Join("; ", model.Errors));
    return model;
  }

  [Test]
  public void Bind_GivenBitFieldType_WhenBound_ThenFieldsPackDenselyIntoSmallestStorage() {
    var model = Bind("TYPE R\n  Mode AS BIT * 3\n  Enabled AS BIT\n  Level AS BIT * 4\nEND TYPE\nDIM r AS R\n");
    var udt = (UdtType)model.ModuleVariables.Values.Single(v => v.Name.Equals("r", System.StringComparison.OrdinalIgnoreCase)).Type;
    Assert.Multiple(() => {
      // the public bit-field names are not real storage fields
      Assert.That(udt.FindField("Mode"), Is.Null, "a bit-field is not a storage field");
      Assert.That(udt.Fields.Count, Is.EqualTo(1), "all three bit-fields (8 bits) pack into one container");
      Assert.That(udt.Fields.Single().Type, Is.EqualTo(PbType.Byte), "8 used bits pack densely into a BYTE, not a WORD");
    });
  }

  [Test]
  public void Bind_GivenBitFieldRead_WhenBound_ThenDesugarsToShiftAndMask() {
    var model = Bind("TYPE R\n  Mode AS BIT * 3\n  Level AS BIT * 4\nEND TYPE\nDIM r AS R\nDIM x&\nx& = r.Level\n");
    var read = model.Desugared.Keys.OfType<MemberExpr>().Single(m => m.Member.Equals("Level", System.StringComparison.OrdinalIgnoreCase));
    var lowered = (BinaryExpr)model.Desugared[read];
    Assert.Multiple(() => {
      Assert.That(lowered.Op, Is.EqualTo(BinaryOp.And), "the read masks to the field width");
      Assert.That(((IntegerLiteralExpr)lowered.Right).Value, Is.EqualTo(0xF), "4-bit field masks with &HF");
      Assert.That(lowered.Left, Is.InstanceOf<BinaryExpr>(), "offset 3 shifts the storage container right first");
    });
  }

  [Test]
  public void Bind_GivenBitFieldWrite_WhenBound_ThenReadModifyWritePreservesNeighbours() {
    var model = Bind("TYPE R\n  Mode AS BIT * 3\n  Level AS BIT * 4\nEND TYPE\nDIM r AS R\nr.Mode = 5\n");
    var write = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Target is MemberExpr { Member: "Mode" });
    var store = (AssignStmt)model.DesugaredStatements[write];
    Assert.Multiple(() => {
      Assert.That(store.Target, Is.InstanceOf<MemberExpr>(), "the write targets the hidden storage container");
      var or = (BinaryExpr)store.Value;
      Assert.That(or.Op, Is.EqualTo(BinaryOp.Or), "cleared bits OR'd with the new value");
      var cleared = (BinaryExpr)or.Left;
      Assert.That(cleared.Op, Is.EqualTo(BinaryOp.And), "the existing word is cleared at the field position");
      Assert.That(((IntegerLiteralExpr)cleared.Right).Value, Is.EqualTo(~0x7L & 0xFF), "3-bit field at offset 0 clears with ~&H7 masked to its BYTE container");
    });
  }

  [Test]
  public void Bind_GivenConstantBitFieldWrite_WhenBound_ThenMaskedShiftedValueFoldsToOneLiteral() {
    var model = Bind("TYPE R\n  Mode AS BIT * 3\n  Level AS BIT * 4\nEND TYPE\nDIM r AS R\nr.Level = 12\n");
    var write = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Target is MemberExpr { Member: "Level" });
    var store = (AssignStmt)model.DesugaredStatements[write];
    var or = (BinaryExpr)store.Value;
    Assert.Multiple(() => {
      Assert.That(or.Op, Is.EqualTo(BinaryOp.Or));
      Assert.That(or.Right, Is.InstanceOf<IntegerLiteralExpr>(), "the constant value's mask+shift folds at desugar time");
      Assert.That(((IntegerLiteralExpr)or.Right).Value, Is.EqualTo((12L & 0xF) << 3), "(12 AND &HF) << 3 = 96 as one literal");
    });
  }

  [Test]
  public void Bind_GivenConstantZeroBitFieldWrite_WhenBound_ThenOrIsDropped() {
    var model = Bind("TYPE R\n  Mode AS BIT * 3\n  Level AS BIT * 4\nEND TYPE\nDIM r AS R\nr.Level = 0\n");
    var write = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Target is MemberExpr { Member: "Level" });
    var store = (AssignStmt)model.DesugaredStatements[write];
    var cleared = (BinaryExpr)store.Value;
    Assert.Multiple(() => {
      Assert.That(cleared.Op, Is.EqualTo(BinaryOp.And), "writing 0 only needs the clear step - no OR");
      Assert.That(((IntegerLiteralExpr)cleared.Right).Value, Is.EqualTo(~(0xFL << 3) & 0xFF));
    });
  }

  [Test]
  public void Bind_GivenFullContainerBitFieldWrite_WhenBound_ThenReadModifyWriteIsSkipped() {
    var model = Bind("TYPE R\n  All AS BIT * 8\nEND TYPE\nDIM r AS R\nDIM v%\nr.All = v%\n");
    var write = model.DesugaredStatements.Keys.OfType<AssignStmt>().Single(a => a.Target is MemberExpr { Member: "All" });
    var store = (AssignStmt)model.DesugaredStatements[write];
    Assert.That(store.Value, Is.Not.InstanceOf<BinaryExpr>(), "a field covering its whole container stores plainly - the BYTE member truncates");
  }

  [Test]
  public void Bind_GivenTopOfContainerBitFieldRead_WhenBound_ThenRedundantMaskIsDropped() {
    // Mode 3 + Enabled 1 + Level 4 = 8 bits: Level occupies the BYTE container's top nibble
    var model = Bind("TYPE R\n  Mode AS BIT * 3\n  Enabled AS BIT\n  Level AS BIT * 4\nEND TYPE\nDIM r AS R\nDIM x&\nx& = r.Level\n");
    var read = model.Desugared.Keys.OfType<MemberExpr>().Single(m => m.Member.Equals("Level", System.StringComparison.OrdinalIgnoreCase));
    var lowered = (BinaryExpr)model.Desugared[read];
    Assert.Multiple(() => {
      Assert.That(lowered.Op, Is.EqualTo(BinaryOp.ShiftRightLogical), "the logical shift already cleared everything - no mask needed");
      Assert.That(((IntegerLiteralExpr)lowered.Right).Value, Is.EqualTo(4));
    });
  }

  [TestCase(0)]
  [TestCase(65)]
  [TestCase(4294967297)]   // 2^32 + 1: must not narrow to width 1
  public void Bind_GivenBitFieldWidthOutOfRange_WhenParsed_ThenRejected(long width) {
    Assert.Throws<ParserException>(() =>
      Parser.Parse(Lexer.Tokenize($"TYPE R\n  X AS BIT * {width}\nEND TYPE\n", "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36));
  }

  [TestCase(17)]
  [TestCase(33)]
  [TestCase(64)]
  public void Bind_GivenBitFieldWiderThanSixteen_WhenParsed_ThenAccepted(int width)
    => Bind($"TYPE R\n  X AS BIT * {width}\nEND TYPE\nDIM r AS R\n");

  private static IReadOnlyList<PbType> StorageOf(SemanticModel model, string type)
    => [.. model.Udts[type].Fields.Select(f => f.Type)];

  /// <summary>Runs of fields of at most 16 bits pack exactly as before wide fields existed.</summary>
  [TestCase("A AS BIT * 3\n B AS BIT\n C AS BIT * 4", 1, "Byte")]
  [TestCase("A AS BIT * 9\n B AS BIT * 9", 4, "Word,Word")]
  [TestCase("A AS BIT * 10\n B AS BIT * 7", 3, "Word,Byte")]
  [TestCase("A AS BIT * 16\n B AS BIT", 3, "Word,Byte")]
  [TestCase("A AS BIT * 4\n X AS INTEGER\n B AS BIT * 4", 4, "Byte,Integer,Byte")]
  public void Bind_GivenNarrowBitFields_WhenPacked_ThenLayoutIsUnchanged(string fields, int size, string storage) {
    var model = Bind($"TYPE R\n {fields}\nEND TYPE\nDIM r AS R\n");
    Assert.Multiple(() => {
      Assert.That(string.Join(",", StorageOf(model, "R").Select(t => ((ScalarType)t).Kind)), Is.EqualTo(storage));
      Assert.That(model.Udts["R"].Size, Is.EqualTo(size));
    });
  }

  /// <summary>
  /// A wide field opens a container of its own width class (DWORD for 17..32, QWORD for 33..64) and
  /// later fields share its leftover bits while they fit; a field that does not fit opens the next
  /// container, sized by its own width.
  /// </summary>
  [Test]
  public void Bind_GivenMixedWidths_WhenPacked_ThenWideFieldsGetWideContainersAndShareTheirLeftovers() {
    var model = Bind("""
      TYPE W
        a AS BIT * 3
        big AS BIT * 33
        b AS BIT * 5
        mid AS BIT * 20
        c AS BIT * 12
        d AS BIT * 20
        e AS BIT * 12
        full AS BIT * 64
        n AS BIT * 4
      END TYPE
      DIM w AS W
      """);
    Assert.Multiple(() => {
      // a | big+b+mid (58 of 64) | c (12: does not fit the 6 bits left) | d+e (32) | full | n
      Assert.That(string.Join(",", StorageOf(model, "W").Select(t => ((ScalarType)t).Kind)),
        Is.EqualTo("Byte,QWord,Word,Dword,QWord,Byte"));
      Assert.That(model.Udts["W"].Size, Is.EqualTo(1 + 8 + 2 + 4 + 8 + 1));
    });
  }

  /// <summary>
  /// A read gives an unsigned type that holds 0..2^n-1: DWORD for 17..32, QWORD for 33..64 - its
  /// container's type, as every bit-field container is unsigned.
  /// </summary>
  [TestCase("X AS BIT * 3\n Y AS BIT * 20", "Y", "Dword")]
  [TestCase("X AS BIT * 32", "X", "Dword")]
  [TestCase("X AS BIT * 3\n Y AS BIT * 33", "Y", "QWord")]
  [TestCase("X AS BIT * 33\n Y AS BIT * 3", "Y", "QWord")]
  [TestCase("X AS BIT * 63", "X", "QWord")]
  [TestCase("X AS BIT * 64", "X", "QWord")]
  public void Bind_GivenWideBitFieldRead_WhenBound_ThenTypeHoldsTheFullRange(string fields, string field, string kind) {
    var model = Bind($"TYPE R\n {fields}\nEND TYPE\nDIM r AS R\nPRINT r.{field}\n");
    var read = model.Desugared.Keys.OfType<MemberExpr>().Single(m => m.Member == field);
    Assert.That(((ScalarType)model.TypeOf(model.Desugared[read])).Kind.ToString(), Is.EqualTo(kind));
  }

  private static IReadOnlyList<string> Errors(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "t.bas", Dialect.Pb36), "t.bas", Dialect.Pb36);
    return [.. Binder.Bind(unit, Dialect.Pb36).Errors.Select(e => e.ToString())];
  }

  [TestCase("r.Mode = 7")]
  [TestCase("r.Mode = 0")]
  [TestCase("r.Big = 4294967301")]          // 2^32 + 5
  [TestCase("r.Big = 8589934591")]          // 2^33 - 1
  [TestCase("r.Mode = 7.4")]                // a float constant stores rounded: 7
  [TestCase("r.Mode = -0.4")]               // ... and this one 0
  [TestCase("r.Full = 9223372036854775807")] // 2^63 - 1
  [TestCase("r.Full = 9223372036854775808")] // 2^63: past QUAD, inside the QWORD a BIT * 64 reads as
  [TestCase("r.Full = 18446744073709551615")] // 2^64 - 1, the most a BIT * 64 holds
  public void Bind_GivenConstantInsideTheFieldRange_WhenBound_ThenAccepted(string assignment)
    => Assert.That(Errors($"TYPE R\n  Mode AS BIT * 3\n  Big AS BIT * 33\n  Full AS BIT * 64\nEND TYPE\nDIM r AS R\n{assignment}\n"), Is.Empty);

  [TestCase("r.Mode = 8", "value 8 is out of range for bit-field R.Mode (BIT * 3 holds 0..7)")]
  [TestCase("r.Mode = -1", "value -1 is out of range for bit-field R.Mode (BIT * 3 holds 0..7)")]
  [TestCase("r.Mode = 7.5", "value 7.5 is out of range for bit-field R.Mode (BIT * 3 holds 0..7)")]
  [TestCase("r.Big = 8589934592", "value 8589934592 is out of range for bit-field R.Big (BIT * 33 holds 0..8589934591)")]
  [TestCase("r.Whole = 256", "value 256 is out of range for bit-field R.Whole (BIT * 8 holds 0..255)")]
  [TestCase("r.Full = 18446744073709551616", "value 18446744073709551616 is out of range for bit-field R.Full (BIT * 64 holds 0..18446744073709551615)")]
  [TestCase("r.Full = -1", "value -1 is out of range for bit-field R.Full (BIT * 64 holds 0..18446744073709551615)")]
  public void Bind_GivenConstantOutsideTheFieldRange_WhenBound_ThenReportedWithFieldAndRange(string assignment, string message) {
    var errors = Errors($"TYPE R\n  Mode AS BIT * 3\n  Big AS BIT * 33\n  Whole AS BIT * 8\n  Full AS BIT * 64\nEND TYPE\nDIM r AS R\n{assignment}\n");
    Assert.That(errors, Has.Exactly(1).Contains(message));
  }

  [Test]
  public void Bind_GivenOutOfRangeConstantInObjectInitializer_WhenBound_ThenReported() {
    var errors = Errors("TYPE R\n  Mode AS BIT * 3\nEND TYPE\nDIM r AS R = NEW R { .Mode = 9 }\n");
    Assert.That(errors, Has.Exactly(1).Contains("value 9 is out of range for bit-field R.Mode (BIT * 3 holds 0..7)"));
  }

  /// <summary>A computed value, a compound assignment included, is masked at run time rather than checked.</summary>
  [TestCase("r.Mode = k")]
  [TestCase("r.Mode += 8")]
  [TestCase("r.Mode = k + 100")]
  public void Bind_GivenComputedValue_WhenBound_ThenNotRangeChecked(string assignment)
    => Assert.That(Errors($"TYPE R\n  Mode AS BIT * 3\nEND TYPE\nDIM r AS R\nDIM k AS INTEGER\n{assignment}\n"), Is.Empty);

  [Test]
  public void Bind_GivenBitFieldBelowPb36_WhenParsed_ThenRejected() {
    Assert.Throws<ParserException>(() =>
      Parser.Parse(Lexer.Tokenize("TYPE R\n  X AS BIT * 3\nEND TYPE\n", "t.bas", Dialect.Pb35), "t.bas", Dialect.Pb35));
  }
}
