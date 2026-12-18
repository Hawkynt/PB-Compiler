using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// The optimizer's one inviolable rule, stated as a test: the same source compiled with and
/// without the optimizer must print the same thing. Every program here is a shape that made that
/// rule hard - the ones where an analysis has to know a dialect's arithmetic to stay honest.
///
/// This complements the differential harness rather than duplicating it. That one compares us
/// against the genuine vintage compilers and needs their binaries; this one compares us against
/// ourselves and needs only DOSBox, so it covers the combinations the oracle batteries do not -
/// notably a NON-pb35 dialect with the optimizer ON, which no other harness compiles.
/// </summary>
[TestFixture, Category("Slow")]
public sealed class SelfDifferentialTests {

  /// <summary>One program, and the dialect whose arithmetic makes it interesting.</summary>
  public static IEnumerable<TestCaseData> Programs() {
    // O0286: the one-byte value includes NUL and the entire unsigned high-byte range.
    // The string is observed only through a scalar consumer; nested fixed-size producers
    // also have a length that does not require the heap.
    foreach (var dialect in Enum.GetValues<Dialect>())
      yield return new TestCaseData(dialect, """
        10 FOR n% = 0 TO 255
        20 PRINT LEN(CHR$(n%)); ASC(CHR$(n%))
        30 PRINT LEN(CHR$(n%) + SPACE$(2)); LEN(STRING$(3, n%))
        35 PRINT (CHR$(n%) = CHR$(255 - n%)); (CHR$(n%) < CHR$(255 - n%))
        40 NEXT n%
        50 END
        """) { TestName = $"SelfDiff_O0286_ScalarStringObservations_{dialect}" };
    // General constant multiplication, with runtime values and both operand orders.
    foreach (var dialect in Enum.GetValues<Dialect>()) {
      var source = """
        10 FOR I% = -4 TO 4
        20 A% = I% * 341
        30 B% = -341 * I%
        40 PRINT A%; B%
        50 NEXT I%
        60 END
        """;
      // SPEED is a PowerBASIC metastatement; the portable program still covers optimizer on/off
      // for dialects that do not accept it.
      if (dialect == Dialect.Pb36)
        source = "$OPTIMIZE SPEED\n" + source;
      yield return new TestCaseData(dialect, source) { TestName = $"SelfDiff_GeneralMultiply_{dialect}" };
    }

    // All supported dialects, including those for which no vintage executable is staged.
    foreach (var dialect in Enum.GetValues<Dialect>())
      yield return new TestCaseData(dialect, """
        10 DIM A%(63)
        20 FOR I% = 0 TO 63
        30 A%(I%) = I% + 1
        40 NEXT I%
        50 FOR I% = 0 TO 7
        60 A%(4 * I% + 4) = A%(6 * I% + 2) + 1
        70 NEXT I%
        80 FOR I% = 1 TO 5
        90 FOR J% = 5 TO 1 STEP -1
        100 A%(I% + J% + 32) = A%(I% + J% + 31) + 1
        110 NEXT J%
        120 NEXT I%
        130 FOR I% = 0 TO 63
        140 PRINT A%(I%)
        150 NEXT I%
        160 END
        """) { TestName = $"SelfDiff_{dialect}_AffineLoopDependences" };

    // The first two nests may interchange; the third carries a reversing dependence.
    foreach (var dialect in Enum.GetValues<Dialect>())
      yield return new TestCaseData(dialect, """
        10 DIM A%(7,7)
        20 FOR I%=1 TO 7
        30 FOR J%=1 TO 7
        40 A%(I%,J%)=I%*10+J%
        50 NEXT J%
        60 NEXT I%
        70 FOR I%=1 TO 7
        80 FOR J%=1 TO 7
        90 A%(I%,J%)=A%(I%,J%)+1
        100 NEXT J%
        110 NEXT I%
        120 FOR I%=1 TO 6
        130 FOR J%=2 TO 7
        140 A%(I%+1,J%-1)=A%(I%,J%)+1
        150 NEXT J%
        160 NEXT I%
        170 FOR I%=1 TO 7
        180 FOR J%=1 TO 7
        190 PRINT A%(I%,J%)
        200 NEXT J%
        210 NEXT I%
        220 END
        """) { TestName = $"SelfDiff_LoopInterchange_{dialect}" };

    // A dialect of the Microsoft family wraps integer arithmetic IN PLACE, where PB 2.0+ promotes
    // it to floating point. So "(i% + i%) \ 6000" is 40000\6000 = 6 under PB's rules but
    // (-25536)\6000 = -4 here - and an interval that composed the mathematical value would fold
    // the comparison the wrong way. The range analysis has to notice that the add left INTEGER.
    yield return new TestCaseData(Dialect.Qb45, """
      FOR i% = 20000 TO 20000
        IF (i% + i%) \ 6000 > 0 THEN
          PRINT "positive"
        ELSE
          PRINT "negative"
        END IF
        PRINT (i% + i%) \ 6000
      NEXT i%
      END
      """) { TestName = "SelfDiff_WrapInPlaceDialect_RangeMustNotComposeThroughAWrap" };

    // The same shape one dialect up the family, through a multiply rather than an add
    yield return new TestCaseData(Dialect.Qb45, """
      FOR i% = 300 TO 300
        j% = i% * i%
        PRINT j%; (i% * i%) \ 1000
      NEXT i%
      END
      """) { TestName = "SelfDiff_WrapInPlaceDialect_MultiplyRange" };

    // The same constant written twice is the SAME subtree to a value-numbering CSE - and "-100"
    // is a subtree (a negate over a literal), not a leaf. The emitter folds the defining
    // occurrence to a literal and emits nothing for it, so a slot reserved for it would be read
    // by the second occurrence having never been written. Only a dialect that keeps integer
    // arithmetic integral reaches the affected path.
    yield return new TestCaseData(Dialect.Qb45, """
      FOR i% = 1 TO 3
        p% = i% * 3
        r% = (i% OR (-100 + 255))
        PRINT (15 + p%) - (-100)
      NEXT i%
      END
      """) { TestName = "SelfDiff_ConstantSubtreeTwice_MustNotTakeACseSlot" };

    // Constant folding computes in full precision. That is right for PB, which promotes integral
    // arithmetic to floating point, and wrong for a dialect that keeps it integral: 32767 + 18 is
    // 32785 folded and -32751 at run time, and the folded value must not be propagated.
    yield return new TestCaseData(Dialect.Qb45, """
      DIM t AS LONG
      t = 32767 + 18
      PRINT t
      t = ((1 * 8) * 8) * (32767 + (2 XOR 16))
      PRINT t
      END
      """) { TestName = "SelfDiff_ConstantFold_MustWrapLikeTheDialect" };

    // PB's own promotion: an out-of-range float-to-LONG store writes the x87's indefinite
    // sentinel instead of wrapping, and constant folding has to agree with the emitter about that
    yield return new TestCaseData(Dialect.Pb36, """
      DIM a AS LONG, r AS LONG
      a = 2147483647
      r = a + a : PRINT r
      a = 65536
      r = a * a : PRINT r
      a = 46341
      r = a * a : PRINT r
      END
      """) { TestName = "SelfDiff_PromotedStoreSaturates_FoldMustAgreeWithTheEmitter" };

    // ... and the same values reached at run time rather than folded
    yield return new TestCaseData(Dialect.Pb36, """
      DECLARE SUB Opaque(v&)
      DIM a AS LONG, b AS LONG, r AS LONG
      a = 2147483000 : b = 1000
      Opaque a : Opaque b
      r = a + b : PRINT r
      a = -2147483000
      Opaque a
      r = a - b : PRINT r
      END
      SUB Opaque(v&)
      END SUB
      """) { TestName = "SelfDiff_PromotedStoreSaturates_AtRuntime" };
    // The integer product is even independently of the quotient; a bounded triple is
    // divisible by three. Keep negative inputs and the wrap-in-place dialect in the battery.
    foreach (var dialect in new[] { Dialect.Qb45, Dialect.Pb36 })
      yield return new TestCaseData(dialect, """
        FOR i% = -9 TO 9
          PRINT ((i% \ 2) * 2 = 1)
          PRINT (((i% AND 63) * 3) = 2)
          PRINT (((i% AND 63) * 3) AND 255)
        NEXT i%
        END
        """) { TestName = $"SelfDiff_{dialect}_ReducedValueFacts" };
    // O0162: use a procedure-capable common subset; flags are BYREF for the Microsoft dialects.
    foreach (var dialect in new[] { Dialect.Pb35, Dialect.Pb36, Dialect.Qb45, Dialect.Pds70, Dialect.Pds71 })
      yield return new TestCaseData(dialect, """
        DECLARE SUB Reset(v%)
        DECLARE SUB MaybeReset(v%, flag%)
        DECLARE SUB ReadThenReset(a%, b%)
        DIM x%, y%, flag%
        x% = 42
        CALL Reset(x%)
        PRINT x%
        x% = 17
        flag% = 0
        CALL MaybeReset(x%, flag%)
        PRINT x%
        flag% = 1
        CALL MaybeReset(x%, flag%)
        PRINT x%
        y% = 29
        CALL ReadThenReset(y%, y%)
        PRINT y%
        END
        SUB Reset(v%)
          v% = 0
        END SUB
        SUB MaybeReset(v%, flag%)
          IF flag% <> 0 THEN v% = 3
        END SUB
        SUB ReadThenReset(a%, b%)
          a% = b% + 1
        END SUB
        """) { TestName = $"SelfDiff_{dialect}_InterproceduralDeadStore" };
    // The highest mask bit is bit 31. The 8086 test CPU cannot execute the operand-size prefix,
    // so run the actual size-selected 386 path in DOSBox against the unoptimized executable.
    yield return new TestCaseData(Dialect.Pb36, """
      $CPU 80386
      $OPTIMIZE SIZE
      DIM x AS LONG
      FOR i% = 1 TO 12
        READ x
        SELECT CASE x
          CASE -8, -4, 0, 4, 8, 12, 16, 23
            PRINT "member"
          CASE ELSE
            PRINT "no"
        END SELECT
      NEXT i%
      DATA -9,-8,-7,0,22,23,24,55,65528,65536,65559,-65544
      END
      """) { TestName = "SelfDiff_BitTestDispatch_386MaskAndFullWidthGuard" };
  }

  [TestCaseSource(nameof(Programs))]
  public void Execute_GivenProgram_WhenOptimizedAndFaithful_ThenSameOutput(Dialect dialect, string source) {
    var faithful = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(source, dialect, optimize: false)));
    var optimized = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(source, dialect, optimize: true)));
    Assert.That(optimized, Is.EqualTo(faithful), "the optimizer changed what the program prints");
  }

  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Qb45)]
  public void Execute_GivenNarrowedArithmetic_WhenSpeedOptimized_ThenSameOutput(Dialect dialect) {
    const string source = """
      FOR i& = 32760 TO 32775
        a% = (i& + 7&) AND 32767&
        b% = (i& * 3&) AND 32767&
        c% = (i& - 32770&) AND 32767&
        PRINT a%; b%; c%
      NEXT i&
      END
      """;
    var faithful = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(source, dialect, optimize: false)));
    var optimized = DosBoxRunner.Normalize(DosBoxRunner.Run(Compile(source, dialect, optimize: true, speed: true)));
    Assert.That(optimized, Is.EqualTo(faithful));
  }

  private static byte[] Compile(string source, Dialect dialect, bool optimize, bool speed = false) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "TEST.BAS", dialect), "TEST.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = speed };
    var exe = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    return exe;
  }
}
