using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// Issue #954: every dynamic array has a DOS block of its own, so the arrays of a program together may
/// take all the memory DOS has, and an element passed BYREF is changed by the callee. The expected
/// output of each program is genuine PBC 3.50's under DOSBox-X.
/// </summary>
[TestFixture]
public sealed class DynamicArrayBlockTests {

  private static readonly (string Name, string Source, string Expected)[] _CASES = [
    ("four arrays past 64 KiB together", """
      DIM DYNAMIC a1(0 TO 7000) AS LONG
      DIM DYNAMIC a2(0 TO 7000) AS LONG
      DIM DYNAMIC a3(0 TO 7000) AS LONG
      DIM DYNAMIC a4(0 TO 7000) AS LONG
      a1(7000) = 1: a2(7000) = 2: a3(7000) = 3: a4(7000) = 4
      PRINT a1(7000); a2(7000); a3(7000); a4(7000); a1(0); a4(6999)
      """, " 1  2  3  4  0  0 \n"),
    ("PRESERVE doubles one array to a full segment", """
      DIM DYNAMIC g(0 TO 15) AS DWORD
      DIM c AS LONG
      c = 16: g(3) = 77
      DO WHILE c < 16383
        c = c * 2
        IF c > 16383 THEN c = 16383
        REDIM PRESERVE g(0 TO c - 1)
      LOOP
      PRINT UBOUND(g); g(3); g(16382)
      """, " 16382  77  0 \n"),
    ("a callee grows its caller's array", """
      DECLARE SUB Grow(a() AS LONG, n AS INTEGER)
      DIM DYNAMIC a(0 TO 3) AS LONG
      a(3) = 5
      Grow a(), 12000
      PRINT UBOUND(a); a(3); a(12000)
      END
      SUB Grow(a() AS LONG, n AS INTEGER)
        REDIM PRESERVE a(0 TO n)
        a(n) = 9
      END SUB
      """, " 12000  5  9 \n"),
    ("elements passed BYREF", """
      DECLARE SUB Bump(x AS LONG)
      DECLARE SUB Txt(t AS STRING)
      DECLARE SUB Via(a() AS LONG)
      DIM DYNAMIC a(0 TO 3) AS LONG
      DIM STATIC b(0 TO 3) AS LONG
      DIM DYNAMIC s(0 TO 3) AS STRING
      a(2) = 5: b(2) = 5: s(1) = "old"
      CALL Bump(a(2))
      CALL Bump(b(2))
      CALL Txt(s(1))
      PRINT "dynamic"; a(2)
      PRINT "static"; b(2)
      PRINT "string "; s(1)
      CALL Via(a())
      CALL Via(b())
      PRINT "param"; a(2); b(2)
      END
      SUB Bump(x AS LONG)
        x = x + 1
      END SUB
      SUB Txt(t AS STRING)
        t = t + "new"
      END SUB
      SUB Via(a() AS LONG)
        CALL Bump(a(2))
      END SUB
      """, "dynamic 6 \nstatic 6 \nstring oldnew\nparam 7  7 \n"),
    ("records and their fields passed BYREF", """
      TYPE Pt
        x AS INTEGER
        y AS LONG
      END TYPE
      DECLARE SUB Mv(p AS Pt)
      DECLARE SUB Bump(x AS LONG)
      DECLARE SUB Twice(v AS DOUBLE)
      DIM DYNAMIC r(1 TO 3) AS Pt
      DIM DYNAMIC d(1 TO 3) AS DOUBLE
      r(2).x = 1: r(2).y = 70000
      CALL Mv(r(2))
      CALL Bump(r(2).y)
      d(3) = 1.5: CALL Twice(d(3))
      PRINT r(2).x; r(2).y; d(3)
      END
      SUB Mv(p AS Pt)
        p.x = p.x + 1: p.y = p.y * 2
      END SUB
      SUB Bump(x AS LONG)
        x = x + 1
      END SUB
      SUB Twice(v AS DOUBLE)
        v = v * 2
      END SUB
      """, " 2  140001  3 \n"),
  ];

  private static IEnumerable<TestCaseData> Cases()
    => from c in _CASES
       from dialect in new[] { Dialect.Pb35, Dialect.Pb36 }
       from optimize in new[] { false, true }
       select new TestCaseData(c.Source, c.Expected, dialect, optimize)
         .SetName($"Run_GivenDynamicArrays_ThenTheOutputIsPbc350s({c.Name}, {dialect}, {optimize})");

  [TestCaseSource(nameof(Cases))]
  public void Run_GivenDynamicArrays_ThenTheOutputIsPbc350s(string source, string expected, Dialect dialect, bool optimize)
    => Assert.That(Run(source, dialect, optimize), Is.EqualTo(expected));

  /// <summary>The callee replaces the very array its argument is an element of: the copy has no element left to go back to.</summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Run_GivenACalleeThatRedimsTheArrayOfItsArgument_ThenTheNewArrayKeepsItsValues(bool optimize) {
    const string source = """
      DECLARE SUB Gone(x AS LONG)
      DIM DYNAMIC q(1 TO 3) AS SHARED LONG
      q(2) = 4
      CALL Gone(q(2))
      PRINT UBOUND(q); q(2)
      END
      SUB Gone(x AS LONG)
        REDIM q(1 TO 9) AS LONG
        q(2) = 77
      END SUB
      """;
    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo(" 9  77 \n"));
  }

  /// <summary>
  /// Nothing reserves the array heap here, so one of the blocks of the sweep lies at the very segment
  /// that heap would have had. It is an array's block like any other and goes back to DOS.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Redim_GivenABlockWhereTheUnusedArrayHeapWouldBe_ThenItIsFreedToo(bool optimize) {
    const string source = """
      DIM n AS LONG, before AS LONG, lost AS INTEGER
      before = FRE(-1)
      FOR n = 65000 TO 65500 STEP 16
        REDIM a(1 TO n) AS BYTE
        REDIM b(1 TO 100) AS BYTE
        b(100) = 1
        ERASE b
        ERASE a
        IF FRE(-1) <> before THEN INCR lost
      NEXT n
      PRINT lost
      """;
    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo(" 0 \n"));
  }

  /// <summary>
  /// A REDIM without room has given the old array up and leaves one without elements; REDIM PRESERVE
  /// leaves the old one. Neither may describe a block that is not there: the next REDIM would release
  /// the strings of segment 0, and the caller would give a block back twice.
  /// </summary>
  [Test]
  public void Redim_GivenItFails_ThenTheNextOneStartsFromAConsistentArray(
      [Values] bool optimize, [Values] bool parameter) {
    const string array = "s";
    var (redim, preserve) = parameter
      ? ($"Fresh {array}$(), 40000", $"Keep {array}$(), 40000") : ($"REDIM {array}$(1 TO 40000)", $"REDIM PRESERVE {array}$(1 TO 40000)");
    var source = $"""
      DECLARE SUB Fresh(a$(), n AS LONG)
      DECLARE SUB Keep(a$(), n AS LONG)
      DIM before AS LONG, i AS INTEGER, bad AS INTEGER
      ON ERROR GOTO Trap
      before = FRE(-1)
      REDIM {array}$(1 TO 3)
      {array}$(3) = "kept"
      {preserve}
      PRINT UBOUND({array}$); {array}$(3)
      {redim}
      REDIM other%(1 TO 50)
      REDIM {array}$(1 TO 5)
      {array}$(5) = "new"
      FOR i = 1 TO 50: IF other%(i) <> 0 THEN INCR bad
      NEXT i
      PRINT {array}$(5); bad
      ERASE {array}$, other%
      PRINT before - FRE(-1)
      END
      Trap:
        PRINT ERR;
        RESUME NEXT
      SUB Fresh(a$(), n AS LONG)
        REDIM a$(1 TO n)
      END SUB
      SUB Keep(a$(), n AS LONG)
        REDIM PRESERVE a$(1 TO n)
      END SUB
      """;
    Assert.That(Run(source, Dialect.Pb35, optimize), Is.EqualTo(" 9  3 kept\n 9 new 0 \n 0 \n"));
  }

  /// <summary>
  /// An inlined callee names its caller's block by the segment that was just taken from it, so that
  /// segment is itself a call the split replaces.
  /// </summary>
  [Test]
  public void TryRun_GivenABlockNamedByTheSegmentOfAnother_ThenNothingRefersToAReplacedCall() {
    var module = new IrModule("T");
    IrFunction Declare(string name, IrType returns, params IrType[] parameters)
      => module.AddFunction(new IrFunction(name, returns, parameters.Select((type, index) => new IrArgument(type, index))));
    var allocate = Declare("rt_arr_alloc", IrType.FarPtr, IrType.I32);
    var segmentOf = Declare(FarPointerSplitting.SegmentOf, IrType.I16, IrType.FarPtr);
    var blockAt = Declare(FarPointerSplitting.BlockAt, IrType.FarPtr, IrType.I16);
    var main = Declare("main", IrType.Void);
    var builder = new IrBuilder(main.CreateBlock("entry"));
    var first = builder.Call(IrType.FarPtr, allocate, IrBuilder.ConstI32(8));
    var again = builder.Call(IrType.FarPtr, blockAt, builder.Call(IrType.I16, segmentOf, first));
    builder.Store(new IrConstantInt(IrType.I16, 1), again);
    builder.Ret();

    Assert.Multiple(() => {
      Assert.That(FarPointerSplitting.TryRun(module, out var reason), Is.True, reason);
      Assert.That(IrVerifier.Verify(main), Is.Empty);
      Assert.That(main.AllInstructions.OfType<IrFarPtr>().Single().Operands[0],
        Is.InstanceOf<IrCall>().With.Property(nameof(IrInstruction.Parent)).Not.Null);
    });
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var cpu = Cpu8086.Run(IssueProgram.Build(source, dialect, optimize), new Dictionary<string, byte[]>(), out var fault, maxSteps: 50_000_000);
    Assert.That(fault, Is.Null, fault?.Message);
    return cpu.Output.Replace("\r", "");
  }
}
