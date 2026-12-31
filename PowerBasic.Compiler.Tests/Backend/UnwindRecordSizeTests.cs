using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// What an unwind record (#984) costs the procedure that links it (#1009): the same program, which has a
/// handler, built with its records and without them, counted in the listing's bytes, so the cost is exact
/// and does not depend on the machine. (A handler changes a procedure in other ways too, which is why the
/// program keeps it both times.) The record holds the cells it releases itself, so linking it is the releasing
/// function's address, the push and, on return, the pop - not a store of each cell's address: 21 bytes on
/// the x86-16 target. The rest is RESIDENCY: with a record, every string and array cell the procedure owns
/// holds its current value in memory wherever an error may strike, where without one it may live in a
/// register or be folded away. Between two such places it need not (#1020, UnwindCellResidency): a cell
/// known to hold a constant is not read back, and only the last write before an error can strike is made. Each
/// case's bound is what this design measures; with every write and read of a cell in memory it was
/// 38 / 102 / 125 / 244 for a string, an array, both, and three strings and two arrays, and with every cell
/// listed by its address 62 / 153 / 185 / 324. Each
/// procedure calls itself on a path that never runs, so it is not inlined with or without a handler.
/// </summary>
[TestFixture]
public sealed class UnwindRecordSizeTests {


  private static string Program(string locals, string body, int procedures = 1) {
    var text = new System.Text.StringBuilder();
    for (var index = 1; index <= procedures; ++index)
      text.AppendLine($"DECLARE SUB P{index}(BYVAL n AS LONG)");
    for (var index = 1; index <= procedures; ++index)
      text.AppendLine($"""
        SUB P{index}(BYVAL n AS LONG)
          LOCAL {locals}
        {body}
          IF n < 0 THEN CALL P{index}(n + 1)
        END SUB
        """);
    text.AppendLine("ON ERROR GOTO Trap");
    for (var index = 1; index <= procedures; ++index)
      text.AppendLine($"CALL P{index}(VAL(COMMAND$) + {index})");
    text.AppendLine("END");
    text.AppendLine("Trap:\nPRINT ERR\nRESUME Done\nDone:");   // RESUME NEXT would keep the optimizer out of the procedures (#965)
    return text.ToString();
  }

  private static int[] Sizes(string source, Dialect dialect, int procedures, bool records = true) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = true, MeasureProcedures = true, OmitUnwindRecords = !records };
    generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var info = generator.DescribeImage(includeLayout: true);
    var listed = info.Procedures.Where(procedure => !procedure.IsExternal).ToList();
    return Enumerable.Range(1, procedures).Select(index => {
      var procedure = listed.SingleOrDefault(entry => entry.Name.Equals($"P{index}", StringComparison.OrdinalIgnoreCase));
      Assert.That(procedure, Is.Not.Null, $"P{index} is listed: {string.Join(", ", listed.Select(entry => entry.Name))}");
      return procedure!.Size;
    }).ToArray();
  }

  private const string _STRING = "s AS STRING";
  private const string _STRING_BODY = """
      s = "AB" + STR$(n)
      PRINT s
    """;
  private const string _ARRAY = "a() AS LONG, k AS LONG";
  private const string _ARRAY_BODY = """
      REDIM a(0 TO 3) AS LONG
      FOR k = 0 TO 3
        a(k) = n + k
      NEXT k
      PRINT a(3)
    """;
  private const string _BOTH = "s AS STRING, a() AS LONG, k AS LONG";
  private const string _BOTH_BODY = """
      s = "AB"
      REDIM a(0 TO 3) AS LONG
      FOR k = 0 TO 3
        a(k) = ASC(s) + k
      NEXT k
      PRINT a(3); s
    """;
  private const string _MANY = "s AS STRING, t AS STRING, u AS STRING, a() AS LONG, b() AS INTEGER, k AS LONG";
  private const string _MANY_BODY = """
      s = "A" : t = "B" : u = s + t
      REDIM a(0 TO 3) AS LONG
      REDIM b(0 TO 3) AS INTEGER
      FOR k = 0 TO 3
        a(k) = ASC(u) + k
        b(k) = k
      NEXT k
      PRINT a(3); b(2); u
    """;

  private const string _READ_ONLY = "s AS STRING, k AS LONG";
  private const string _READ_ONLY_BODY = """
      k = LEN(s) + n
      PRINT k
    """;

  private static IEnumerable<TestCaseData> Owners() {
    foreach (var dialect in new[] { Dialect.Pb35, Dialect.Pb36 }) {
      yield return new TestCaseData(dialect, _READ_ONLY, _READ_ONLY_BODY, 46).SetArgDisplayNames(dialect.ToString(), "a string it only reads");
      yield return new TestCaseData(dialect, _STRING, _STRING_BODY, 23).SetArgDisplayNames(dialect.ToString(), "a string");
      yield return new TestCaseData(dialect, _ARRAY, _ARRAY_BODY, 57).SetArgDisplayNames(dialect.ToString(), "an array");
      yield return new TestCaseData(dialect, _BOTH, _BOTH_BODY, 68).SetArgDisplayNames(dialect.ToString(), "a string and an array");
      yield return new TestCaseData(dialect, _MANY, _MANY_BODY, 118).SetArgDisplayNames(dialect.ToString(), "three strings and two arrays");
    }
  }

  [TestCaseSource(nameof(Owners))]
  public void Record_GivenAProcedureThatOwnsStringsOrArrays_ThenItCostsTheLinkAndTheResidencyOnly(Dialect dialect, string locals, string body, int most) {
    var source = Program(locals, body);
    var without = Sizes(source, dialect, 1, records: false)[0];
    var with = Sizes(source, dialect, 1)[0];

    Assert.That(with - without, Is.InRange(21, most), $"{without} bytes without a record, {with} with one");
  }

  /// <summary>The procedure's own IR, as the x86-16 back end receives it.</summary>
  private static IrFunction Lowered(string source, string name) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36), Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var module = IrLowering.TryLowerModule(model, null, out var why, unwindRecords: true);
    Assert.That(module, Is.Not.Null, why);
    return module!.Functions.Single(function => function.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
  }

  [Test]
  public void Record_GivenCellsOfTheFrame_ThenTheyLiveInItAndNoAddressIsStored() {
    var p1 = Lowered(Program(_MANY, _MANY_BODY), "P1");
    var record = p1.AllInstructions.OfType<IrAlloca>().Single(alloca => alloca.IsUnwindRecord);

    Assert.Multiple(() => {
      Assert.That(p1.AllInstructions.OfType<IrStore>().Where(store => store.Value is IrAlloca or IrGep), Is.Empty,
        "no cell's address is written anywhere");
      Assert.That(p1.AllInstructions.OfType<IrAlloca>().Where(alloca => alloca.Name is { } name
        && (name is "s" or "t" or "u" || name.EndsWith(".data", StringComparison.Ordinal) || name.EndsWith(".live", StringComparison.Ordinal)
          || name.EndsWith(".handed", StringComparison.Ordinal))),
        Is.Empty, "the strings and the arrays' cells moved into the record");
      Assert.That(record.Count, Is.EqualTo(2 + 3 + 2 * 5),
        "two words, three strings, and per array its data, size (two words), live flag and handed-over block");
    });
  }

  [Test]
  public void Record_GivenAStringALambdaCaptures_ThenItIsListedByItsAddress() {
    const string source = """
      TYPE Op AS FUNCTION(BYVAL k AS LONG) AS LONG
      DECLARE SUB P1(BYVAL n AS LONG)
      SUB P1(BYVAL n AS LONG)
        LOCAL s AS STRING, f AS Op
        s = "AB" + STR$(n)
        f = FUNCTION(BYVAL k AS LONG) AS LONG = LEN(s) + k
        PRINT f(n)
      END SUB
      ON ERROR GOTO Trap
      CALL P1(VAL(COMMAND$) + 1)
      END
      Trap:
      RESUME NEXT
      """;
    var p1 = Lowered(source, "P1");

    Assert.That(p1.AllInstructions.OfType<IrStore>().Count(store => store.Pointer is IrGep { BasePtr: IrAlloca { IsUnwindRecord: true } }
      && store.Value.Type.IsPointer && store.Value is not IrConstant), Is.GreaterThanOrEqualTo(1), "the capture's address goes into the record");
  }

  [Test]
  public void Record_GivenTwoProcedures_ThenEachPaysTheSame() {
    var sizes = Sizes(Program(_BOTH, _BOTH_BODY, procedures: 2), Dialect.Pb36, 2);

    Assert.That(sizes[1], Is.EqualTo(sizes[0]));
  }

  [Test]
  public void Record_GivenAProcedureThatOwnsNothing_ThenThereIsNone() {
    const string locals = "k AS LONG, x AS LONG";
    const string body = """
        FOR k = 0 TO 3
          x = x + n
        NEXT k
        PRINT x
      """;
    var source = Program(locals, body);
    Assert.That(Sizes(source, Dialect.Pb36, 1)[0], Is.EqualTo(Sizes(source, Dialect.Pb36, 1, records: false)[0]));
  }
  /// <summary>
  /// The selector names a constant word of an unwind record as a frame slot, and nothing else: an ordinary
  /// block of words keeps its address-based access, so this rule changes no code outside the records.
  /// </summary>
  [TestCase(true, 2)]
  [TestCase(true, 6)]
  [TestCase(false, 2)]
  [TestCase(false, 6)]
  public void Select_GivenConstantWordOfABlock_ThenOnlyARecordIsAddressedAsAFrameSlot(bool record, int offset) {
    var fn = new IrFunction("f", IrType.Void);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var block = b.Block!.Append(new IrAlloca(IrType.I16) { Count = 4, IsUnwindRecord = record });
    b.Store(new IrConstantInt(IrType.I16, 7), b.Gep(block, new IrConstantInt(IrType.I32, offset)));
    var value = b.Load(IrType.I16, b.Gep(block, new IrConstantInt(IrType.I32, offset)));
    b.Store(value, b.Gep(block, new IrConstantInt(IrType.I32, 0)));
    b.Ret();
    var machine = InstructionSelector.TrySelect(fn, out var decline, new SelectionTarget(Optimize: true));
    Assert.That(machine, Is.Not.Null, decline);
    var operands = machine!.AllInstructions.SelectMany(instruction => instruction.Operands).ToList();
    var framed = operands.OfType<MOperand.StackSlot>().Count(slot => slot.Disp == offset);
    var addressed = operands.OfType<MOperand.Memory>().Count();
    if (record) {
      Assert.That(framed, Is.EqualTo(2), "the store and the load name the word: " + string.Join("; ", machine.AllInstructions));
      Assert.That(addressed, Is.Zero, "no access goes through the record's address");
    } else {
      Assert.That(framed, Is.Zero, "an ordinary block is not addressed word by word: " + string.Join("; ", machine.AllInstructions));
      Assert.That(addressed, Is.GreaterThanOrEqualTo(3), "every access goes through the block's address");
    }
  }
}
