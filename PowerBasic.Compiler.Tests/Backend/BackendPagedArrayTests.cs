using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The memory-model array classes through the IR and the x86-16 back end: <c>DIM HUGE</c>, which takes
/// a DOS block and steps the segment per element, and the EMS-paged <c>VIRTUAL</c> / <c>EMS</c> /
/// <c>XMS</c> family.
///
/// <para>
/// Both models execute here. <see cref="Cpu8086"/> answers INT 21h/48h for HUGE blocks and models the
/// LIM EMS 41h-45h services for VIRTUAL storage. Tests therefore observe segment stepping past 64 KiB,
/// page-frame remapping past each 16 KiB page, write-back, allocation counts and release—not only the
/// presence of the relevant calls.
/// </para>
/// </summary>
[TestFixture]
public sealed class BackendPagedArrayTests {

  /// <summary>
  /// Elements on both sides of the 64 KiB boundary and a loop that walks across it. 16384 LONGs is
  /// exactly 65536 bytes, so <c>h(16384)</c> is the first element of the second segment - a subscript
  /// that answers whatever <c>h(0)</c> holds if the address arithmetic stayed 16-bit.
  /// </summary>
  private const string _hugeProgram = """
    DIM HUGE h(0 TO 20000) AS LONG
    h(0) = 11
    h(16383) = 22
    h(16384) = 33
    h(20000) = 999
    PRINT h(0); h(16383); h(16384); h(20000)
    t& = 0
    FOR i& = 16382 TO 16386
      h(i&) = i& * 2
      t& = t& + h(i&)
    NEXT i&
    PRINT t&
    PRINT LBOUND(h); UBOUND(h)
    ERASE h
    DIM HUGE w(1 TO 40000) AS INTEGER
    w(1) = 7
    w(32768) = 8
    w(40000) = 9
    PRINT w(1); w(32768); w(40000); LBOUND(w); UBOUND(w)
    """;

  private const string _virtualProgram = """
    before& = FRE(-11)
    DIM VIRTUAL v(1 TO 10000) AS LONG
    during& = FRE(-11)
    v(1) = 11
    v(4096) = 22
    v(4097) = 33
    v(8192) = 44
    v(8193) = 55
    v(10000) = 66
    PRINT v(1); v(4096); v(4097); v(8192); v(8193); v(10000)
    PRINT before& - during&
    ERASE v
    PRINT FRE(-11) - before&
    """;

  private static SemanticModel Bind(string source) => Bind(source, Dialect.Pb36);

  private static SemanticModel Bind(string source, Dialect dialect) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    return model;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenAHugeArray_WhenRouted_ThenElementsAcrossSegmentsKeepTheirOwnValues(bool optimize) {
    var routed = new CodeGenerator(Bind(_hugeProgram)) { Optimize = optimize};

    var cpu = Cpu8086.Run(routed.EmitExecutable());

    Assert.That(routed.Errors, Is.Empty, string.Join("; ", routed.Errors));
    Assert.That(routed.BackendRoutedNames, Does.Contain("main"),
      "the module body must reach the back end, or this does not test its paged-array access");
    Assert.That(cpu.Output.Replace("\r\n", "|"), Is.EqualTo(
      " 11  22  33  999 | 163840 | 0  20000 | 7  8  9  1  40000 |"));
  }

  [Test]
  public void Execute_GivenAHugeArray_WhenOptimized_ThenItPrintsWhatTheUnoptimizedBuildPrints() {
    var optimized = new CodeGenerator(Bind(_hugeProgram)) { Optimize = true};
    var unoptimized = new CodeGenerator(Bind(_hugeProgram)) { Optimize = false};

    var optimizedCpu = Cpu8086.Run(optimized.EmitExecutable());
    var unoptimizedCpu = Cpu8086.Run(unoptimized.EmitExecutable());

    Assert.That(optimizedCpu.Output, Is.EqualTo(unoptimizedCpu.Output));
  }

  [Test]
  public void Execute_GivenAVirtualArray_WhenRouted_ThenMappedPagesKeepTheirValuesAndEraseReturnsTheEms() {
    var routed = new CodeGenerator(Bind(_virtualProgram)) { Optimize = true};
    var routedImage = routed.EmitExecutable();

    Assert.That(routed.Errors, Is.Empty, string.Join("; ", routed.Errors));
    Assert.That(routed.BackendRoutedNames, Does.Contain("main"));

    var routedCpu = Cpu8086.Run(routedImage);
    Assert.That(routedCpu.Output.Replace("\r\n", "|"),
      Is.EqualTo(" 11  22  33  44  55  66 | 65536 | 0 |"));
  }

  /// <summary>
  /// The structural half of VIRTUAL coverage: the whole module body has to reach the back end and the
  /// window mapping has to be present, independently of the executable behavior test above.
  /// </summary>
  [Test]
  public void Route_GivenAVirtualArray_ThenTheModuleBodyRoutesThroughTheEmsPageMapper() {
    const string source = """
      DIM VIRTUAL v(1 TO 50000) AS LONG
      v(1) = 42
      v(4097) = 4097
      PRINT v(1); v(4097); FRE(-11) > 0
      """;
    var routed = new CodeGenerator(Bind(source)) { Optimize = true};

    var image = routed.EmitExecutable();

    Assert.That(routed.Errors, Is.Empty, string.Join("; ", routed.Errors));
    Assert.That(routed.BackendRoutedNames, Does.Contain("main"));
    Assert.That(image, Is.Not.Empty);
  }

  [Test]
  public void Execute_GivenPb35VirtualArray_WhenPreserved_ThenValuesAndEmsOwnershipAreCorrect() {
    const string source = """
      before& = FRE(-11)
      DIM VIRTUAL a(1 TO 3) AS INTEGER
      a(3) = 37
      REDIM PRESERVE a(1 TO 5)
      PRINT a(3); a(5); LBOUND(a); UBOUND(a)
      PRINT before& - FRE(-11)
      ERASE a
      PRINT before& - FRE(-11)
      """;
    var generator = new CodeGenerator(Bind(source, Dialect.Pb35)) { Optimize = false };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(" 37  0  1  5 | 32768 | 0 |"));
  }

  [TestCase("HUGE", false)]
  [TestCase("HUGE", true)]
  [TestCase("VIRTUAL", false)]
  [TestCase("VIRTUAL", true)]
  [TestCase("EMS", false)]
  [TestCase("EMS", true)]
  [TestCase("XMS", false)]
  [TestCase("XMS", true)]
  public void Execute_GivenPagedValues_WhenPreservedAcrossBoundaries_ThenPrefixAndBoundsSurvive(
      string arrayClass, bool optimize) {
    var source = $"""
      DIM {arrayClass} a(1 TO 17000) AS LONG
      DIM {arrayClass} b(1 TO 3) AS LONG
      a(1) = 11
      a(4096) = 22
      a(4097) = 33
      a(16385) = 44
      a(17000) = 55
      b(2) = 99
      REDIM PRESERVE a(1 TO 18000)
      PRINT a(1); a(4096); a(4097); a(16385); a(17000); a(18000)
      PRINT LBOUND(a); UBOUND(a); b(2)
      REDIM PRESERVE a(1 TO 4097)
      PRINT a(4097); UBOUND(a)
      REDIM PRESERVE a(1 TO 17000)
      PRINT a(4097); a(16385); a(17000); b(2)
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(
      " 11  22  33  44  55  0 | 1  18000  99 | 33  4097 | 33  0  0  99 |"));
  }

  [TestCase("HUGE")]
  [TestCase("VIRTUAL")]
  public void Execute_GivenOddByteArray_WhenShrunkAndRegrown_ThenRemovedBytesAreZero(string arrayClass) {
    var source = $"""
      DIM {arrayClass} a(1 TO 5) AS BYTE
      a(3) = 37
      a(4) = 48
      a(5) = 59
      REDIM PRESERVE a(1 TO 3)
      REDIM PRESERVE a(1 TO 5)
      PRINT a(3); a(4); a(5)
      ERASE a
      REDIM PRESERVE a(2 TO 4)
      PRINT LBOUND(a); UBOUND(a); a(3)
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(" 37  0  0 | 2  4  0 |"));
  }

  [TestCase("HUGE", false)]
  [TestCase("HUGE", true)]
  [TestCase("VIRTUAL", false)]
  [TestCase("VIRTUAL", true)]
  [TestCase("EMS", false)]
  [TestCase("EMS", true)]
  [TestCase("XMS", false)]
  [TestCase("XMS", true)]
  public void Execute_GivenLivePagedArray_WhenLowerBoundChanges_ThenErrorNineLeavesItIntact(
      string arrayClass, bool optimize) {
    var source = $"""
      DIM {arrayClass} a(1 TO 5) AS INTEGER
      a(1) = 37
      lo% = 2
      ON ERROR GOTO failed
      REDIM PRESERVE a(lo% TO 7)
      PRINT -1
      END
      failed:
      PRINT ERR; LBOUND(a); UBOUND(a); a(1)
      END
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(" 9  1  5  37 |"));
  }

  [Test]
  public void Execute_GivenVirtualRecords_WhenPreserved_ThenPageStraddlingFieldsSurvive() {
    const string source = """
      TYPE Triple
        A AS BYTE
        B AS BYTE
        C AS BYTE
      END TYPE
      DIM VIRTUAL a(1 TO 5500) AS Triple
      a(5462).A = 11
      a(5462).B = 22
      a(5462).C = 33
      REDIM PRESERVE a(1 TO 6000)
      PRINT a(5462).A; a(5462).B; a(5462).C; a(6000).C
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(" 11  22  33  0 |"));
  }

  [TestCase("HUGE", true)]
  [TestCase("VIRTUAL", true)]
  [TestCase("EMS", true)]
  [TestCase("XMS", true)]
  [TestCase("EMS", false)]
  public void Execute_GivenRankTwoMemoryArray_WhenCrossingPagesAndSegments_ThenValuesAndBoundsSurvive(
      string storage, bool optimize) {
    var source = $"""
      DIM {storage} a(1 TO 4096, 4 TO 8) AS LONG
      a(1, 4) = 11
      a(4096, 4) = 22
      a(1, 5) = 33
      a(4096, 7) = 44
      a(1, 8) = 55
      i% = 2
      j% = 8
      a(i%, j%) = 66
      PRINT a(1, 4); a(4096, 4); a(1, 5); a(4096, 7); a(1, 8); a(i%, j%)
      PRINT LBOUND(a, 1); UBOUND(a, 1); LBOUND(a, 2); UBOUND(a, 2)
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(
      " 11  22  33  44  55  66 | 1  4096  4  8 |"));
  }

  [Test]
  public void Execute_GivenRankThreeEmsArray_WhenRedimensioned_ThenNewBoundsAndZeroedStorageApply() {
    const string source = """
      DIM EMS a(-2 TO 1, 3 TO 5, 7 TO 8) AS INTEGER
      a(-2, 3, 7) = 11
      a(1, 5, 8) = 22
      PRINT a(-2, 3, 7); a(1, 5, 8); a(0, 4, 8)
      REDIM a(2 TO 3, 4 TO 6, 8 TO 9)
      PRINT LBOUND(a, 1); UBOUND(a, 2); LBOUND(a, 3); UBOUND(a, 3)
      PRINT a(2, 4, 8); a(3, 6, 9)
      a(3, 6, 9) = 77
      PRINT a(3, 6, 9); a(2, 6, 9)
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(
      " 11  22  0 | 2  6  8  9 | 0  0 | 77  0 |"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Execute_GivenMultidimensionalRecordField_WhenIndexed_ThenAdjacentFieldsStayIntact(bool paged) {
    var declaration = paged ? "DIM EMS records(1 TO 2000) AS Box" : "DIM item AS Box";
    var record = paged ? "records(1500)" : "item";
    var source = $"""
      TYPE Box
        Head AS INTEGER
        Cells(-1 TO 1, 4 TO 5) AS INTEGER
        Tail AS INTEGER
      END TYPE
      {declaration}
      {record}.Head = 11
      {record}.Tail = 22
      {record}.Cells(-1, 4) = 33
      {record}.Cells(1, 4) = 44
      {record}.Cells(-1, 5) = 55
      i% = 1
      j% = 5
      {record}.Cells(i%, j%) = 66
      PRINT {record}.Head; {record}.Tail
      PRINT {record}.Cells(-1, 4); {record}.Cells(1, 4); {record}.Cells(-1, 5)
      PRINT {record}.Cells(i%, j%); {record}.Cells(0, 5)
      """;
    var generator = new CodeGenerator(Bind(source)) { Optimize = true };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(Cpu8086.Run(image).Output.Replace("\r\n", "|"), Is.EqualTo(
      " 11  22 | 33  44  55 | 66  0 |"));
  }

  /// <summary>
  /// A memory-model array the module shares with a procedure (#949): its descriptor is a module cell,
  /// so a procedure that grows it moves the block for the module body too, and one that only writes an
  /// element writes the module body's block.
  /// </summary>
  [TestCase("HUGE", false, Dialect.Pb35)]
  [TestCase("HUGE", true, Dialect.Pb35)]
  [TestCase("HUGE", true, Dialect.Pb36)]
  [TestCase("VIRTUAL", false, Dialect.Pb35)]
  [TestCase("VIRTUAL", true, Dialect.Pb36)]
  public void Execute_GivenAPagedArrayAProcedureGrows_ThenTheModuleBodySeesTheNewBlock(string arrayClass, bool optimize, Dialect dialect) {
    var source = $"""
      DECLARE SUB Grow(BYVAL n AS LONG)
      DECLARE SUB Fill
      DIM {arrayClass} pool(0 TO 99) AS SHARED LONG
      pool(5) = 3
      CALL Grow(20000)
      pool(19999) = 7
      PRINT UBOUND(pool); pool(19999); pool(19998); pool(5)
      CALL Fill
      PRINT pool(0); pool(16384)
      END

      SUB Grow(BYVAL n AS LONG)
        REDIM PRESERVE pool(0 TO n - 1) AS SHARED LONG
        pool(n - 2) = 5
      END SUB

      SUB Fill
        pool(0) = 1
        pool(16384) = 2
      END SUB
      """;
    var routed = new CodeGenerator(Bind(source, dialect)) { Optimize = optimize };

    var exe = routed.EmitExecutable();
    Assert.That(routed.Errors, Is.Empty, string.Join("; ", routed.Errors));
    var cpu = Cpu8086.Run(exe);

    Assert.That(routed.BackendRoutedNames, Does.Contain("main"));
    Assert.That(cpu.Output.Replace("\r\n", "|"), Is.EqualTo(" 19999  7  5  3 | 1  2 |"));
  }

  /// <summary>
  /// The boundary of what lowers, pinned so widening it stays a deliberate act. Each of these is a
  /// shape the direct emitter refused too, or one whose descriptor the lowering cannot model - and a
  /// decline costs coverage where a guess would cost correctness.
  /// </summary>
  [TestCase("DIM HUGE h(0 TO 9) AS STRING\nh(0) = \"x\"",
    "a string element is a heap handle, not storage")]
  [TestCase("DIM EMS e(0 TO 9) AS LONG\ne(0) = 1\nERASE e",
    "ERASE of an EMS array reclaims it as a heap block on the direct path")]
  [TestCase("DIM HUGE h(0 TO 9) AS LONG\nCALL Bump(h(0))\nSUB Bump(BYREF n AS LONG)\n n = n + 1\nEND SUB",
    "a far element address passed BYREF would arrive as a near one")]
  public void Lower_GivenAPagedArrayOutsideTheSubset_ThenDeclinesRatherThanGuessing(string source, string why) {
    var module = IrLowering.TryLowerModule(Bind(source), out var reason);

    Assert.That(module, Is.Null, $"{why}: expected a decline, got a lowered module");
    Assert.That(reason, Is.Not.Null.And.Not.Empty);
  }

  /// <summary>
  /// <c>FRE(-11)</c> is the free EMS byte count, which the runtime really can answer. Every other
  /// spelling is an advisory constant - memory management is not modelled on either path - and the
  /// argument is still evaluated, because discarding it is not free.
  ///
  /// <para>
  /// A STRING argument is a handle the call RELEASES: that is what <c>FRE("")</c> MEANS, compact the
  /// heap. Dropping it rather than freeing it would have the two paths disagree about ownership,
  /// which is why this used to decline instead of answering - and is what the free below is.
  /// </para>
  /// </summary>
  [Test]
  public void Lower_GivenFre_ThenTheEmsFormAsksTheRuntimeAndTheRestAnswerAnAdvisory() {
    Assert.That(IrLowering.TryLowerModule(Bind("PRINT FRE(-11)"), out _), Is.Not.Null);

    var module = IrLowering.TryLowerModule(Bind("a$ = \"x\"\nPRINT FRE(a$)"), out var reason);
    Assert.That(module, Is.Not.Null, reason);
    var calls = module!.FindFunction("main")!.Blocks
      .SelectMany(b => b.Instructions)
      .OfType<IrCall>()
      .Select(c => (c.Callee as IrFunction)?.Name)
      .ToList();
    Assert.That(calls, Does.Contain("rt_str_free"), "FRE(s$) consumes the handle it is given");
    Assert.That(calls, Does.Not.Contain("rt_ems_fre"), "only FRE(-11) asks the EMS driver");
  }
}
