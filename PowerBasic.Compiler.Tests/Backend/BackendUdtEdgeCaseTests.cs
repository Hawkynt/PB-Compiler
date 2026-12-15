using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>Whole-record storage forms and invalid absolute-array declarations from issue #598.</summary>
[TestFixture]
public sealed class BackendUdtEdgeCaseTests {

  private const string _RECORD = """
    TYPE EntryRec
      A AS BYTE
      B AS INTEGER
    END TYPE

    """;

  private static SemanticModel Bind(string source)
    => Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35),
      Dialect.Pb35);

  private static void AssertRecordProbe(string source, string[] expected, bool optimize) {
    var model = Bind(source);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));

    var module = IrLowering.TryLowerModule(model, out var reason);
    Assert.That(module, Is.Not.Null, reason);
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    if (optimize) {
      IrMiddleEndPipeline.Standard().RunOnModule(module!);
      Assert.That(IrVerifier.Verify(module!), Is.Empty);
    }

    var generator = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main").IgnoreCase);
    var output = Cpu8086.Run(image).Output.Replace("\r", "")
      .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim());
    Assert.That(output, Is.EqualTo(expected));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenANestedRecord_WhenCopiedAndCompared_ThenOnlyItsBytesChange(bool optimize)
    => AssertRecordProbe(_RECORD + """
      TYPE BoxRec
        Head AS INTEGER
        Part AS EntryRec
        Tail AS INTEGER
      END TYPE
      DIM a AS EntryRec
      DIM b AS BoxRec
      a.A = 123
      a.B = 4567
      b.Head = 111
      b.Tail = 222
      b.Part = a
      PRINT b.Head
      PRINT b.Part.A
      PRINT b.Part.B
      PRINT b.Tail
      same% = b.Part = a
      PRINT same%
      different% = b.Part <> a
      PRINT different%
      b.Part.B = 4823
      same% = a = b.Part
      PRINT same%
      different% = a <> b.Part
      PRINT different%
      PRINT a.B
      """, ["111", "123", "4567", "222", "-1", "0", "0", "-1", "4567"], optimize);

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenARecordArrayField_WhenItsElementsAreCopiedAndCompared_ThenTheIndexSelectsTheRecord(
      bool optimize)
    => AssertRecordProbe(_RECORD + """
      TYPE BoxRec
        Head AS INTEGER
        Slots(3) AS EntryRec
        Tail AS INTEGER
      END TYPE
      DIM b AS BoxRec
      DIM a AS EntryRec
      b.Head = 111
      b.Tail = 222
      b.Slots(0).B = 987
      a.A = 123
      a.B = 4567
      b.Slots(1) = a
      b.Slots(2) = b.Slots(1)
      a = b.Slots(2)
      same% = b.Slots(1) = b.Slots(2)
      PRINT same%
      different% = a <> b.Slots(2)
      PRINT different%
      b.Slots(2).B = 4823
      same% = b.Slots(2) = a
      PRINT same%
      different% = a <> b.Slots(2)
      PRINT different%
      PRINT a.A
      PRINT a.B
      PRINT b.Slots(0).B
      PRINT b.Slots(1).B
      PRINT b.Head
      PRINT b.Tail
      """, ["-1", "0", "0", "-1", "123", "4567", "987", "4567", "111", "222"], optimize);

  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenATypedRecordPointer_WhenDereferenced_ThenCopyAndCompareUseItsWholeTarget(bool optimize)
    => AssertRecordProbe(_RECORD + """
      DIM a AS EntryRec, b AS EntryRec
      DIM records(1 TO 3) AS EntryRec
      DIM p AS EntryRec PTR
      a.A = 123
      a.B = 4567
      records(3).B = 987
      p = VARPTR32(records(1))
      @p = a
      b = @p
      @p[1] = b
      same% = @p = @p[1]
      PRINT same%
      different% = b <> @p[1]
      PRINT different%
      records(2).B = 4823
      same% = @p = @p[1]
      PRINT same%
      different% = b <> @p[1]
      PRINT different%
      PRINT records(1).A
      PRINT records(1).B
      PRINT records(2).A
      PRINT records(2).B
      PRINT records(3).B
      """, ["-1", "0", "0", "-1", "123", "4567", "123", "4823", "987"], optimize);

  [TestCase("DIM ABSOLUTE a%(0 TO 7)")]
  [TestCase("SUB Probe\n  DIM ABSOLUTE a%(0 TO 7)\nEND SUB")]
  public void Bind_GivenAnAbsoluteArrayWithoutAt_WhenDeclared_ThenTheMissingSegmentIsDiagnosed(string source) {
    var model = Bind(source);
    Assert.That(model.Errors.Select(diagnostic => diagnostic.Message),
      Has.Some.Matches<string>(message => message.Contains("ABSOLUTE") && message.Contains("AT")));
  }

  [TestCase("DIM ABSOLUTE a%(0 TO 7) AT 0")]
  [TestCase("DIM DYNAMIC a%(0 TO 7) AT &HB800")]
  public void Bind_GivenAnExplicitAtSegment_WhenDeclared_ThenTheArrayIsAccepted(string source) {
    var model = Bind(source);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
  }
}
