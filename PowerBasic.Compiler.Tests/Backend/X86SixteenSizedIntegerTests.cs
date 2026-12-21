using System.Numerics;
using System.Text;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.CodeGen;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// The sized integers on the x86-16 back end, run on <see cref="Cpu8086"/> with the optimizer off and
/// on: the byte multiply (which used to stop the assembler), QUAD arithmetic that wraps modulo 2^64
/// under pb36, LONG and QUAD shifts by a count the program computes, and the rule under all of them
/// that a program built for the 8086 executes no instruction the 8086 does not have. Operands come
/// from DATA, so nothing is settled at compile time; expected values come from <see cref="BigInteger"/>.
/// </summary>
[TestFixture]
public sealed class X86SixteenSizedIntegerTests {

  private static Cpu8086 Run(string source, bool optimize, Dialect dialect = Dialect.Pb36) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect), dialect);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image, maxSteps: 200_000_000, exactFloatingPoint: true);
  }

  private static string Output(Cpu8086 cpu) => DosBoxRunner.Normalize(cpu.Output.ReplaceLineEndings("\n")).Trim();

  /// <summary>Runs a program and requires that every instruction it executed is an 8086 one.</summary>
  private static string RunOn8086(string source, bool optimize, Dialect dialect = Dialect.Pb36) {
    var cpu = Run(source, optimize, dialect);
    Assert.That(cpu.Post8086Instructions, Is.Zero,
      $"the 8086 image executed an instruction the 8086 does not have, first at {cpu.FirstPost8086Instruction}");
    return Output(cpu);
  }

  private static BigInteger Wrap(BigInteger value, int bits, bool signed) {
    var modulus = BigInteger.One << bits;
    var unsigned = ((value % modulus) + modulus) % modulus;
    return signed && unsigned >= modulus >> 1 ? unsigned - modulus : unsigned;
  }

  /// <summary>
  /// A BYTE and an INT8 widened straight into a QUAD, which pb36's exact arithmetic asks for whenever
  /// a byte meets a wider operand (<c>d * 256 + w</c> in O0091 computes at 64 bits). No selector arm
  /// took a byte, so the whole program declined.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenAByteWidenedIntoAQuad_ThenItIsZeroOrSignExtended(bool optimize) {
    const string source = """
      DIM b AS BYTE, s AS INT8, w AS WORD, d AS LONG, q AS QUAD, r AS QUAD
      READ b, s, w
      d = b
      q = b
      r = s
      PRINT q; r; d * 256 + w; s * 4294967296 + b
      DATA 255, -128, 65535
      """;
    BigInteger b = 255, s = -128, w = 65535;
    var expected = $" {b} {s}  {b * 256 + w} {s * 4294967296 + b}";

    Assert.That(RunOn8086(source, optimize), Is.EqualTo(expected.Trim()));
  }

  /// <summary>
  /// A byte times a byte, wrapped to the byte. The selector sent it to the two-operand IMUL, which has
  /// no byte form (and no form at all before the 386), and the assembler threw "CL must be a 16- or
  /// 32-bit register" out of the compiler. It is the accumulator form now: AL times r/m8 into AX.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void GivenAByteMultiply_ThenTheProductWrapsToTheByte(bool optimize) {
    const string source = """
      DIM a AS INT8, b AS INT8, r AS INT8, u AS UINT8, v AS UINT8, w AS UINT8, i AS INTEGER
      FOR i = 1 TO 4
        READ a, b
        r = a * b
        PRINT r;
        a *= b
        PRINT a;
      NEXT
      READ u, v
      w = u * v
      PRINT w
      DATA 7, -9, 100, 3, -128, -1, 11, 12
      DATA 200, 2
      """;
    var output = RunOn8086(source, optimize);

    Assert.That(output.Split(' ', StringSplitOptions.RemoveEmptyEntries),
      Is.EqualTo(new[] { "-63", "-63", "44", "44", "-128", "-128", "-124", "-124", "144" }));
  }

  /// <summary>
  /// A QUAD's add, subtract and multiply wrap modulo 2^64 under pb36, as they do on every other target.
  /// They ran on the x87, whose FISTP stores the integer indefinite (-2^63) for any result outside the
  /// QUAD range - so the minimum minus one stayed the minimum, and the maximum squared was not one.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb36_GivenAQuadOverflow_ThenTheResultWrapsModulo2To64(bool optimize) {
    var max = (BigInteger)long.MaxValue;
    var min = (BigInteger)long.MinValue;
    BigInteger a = 6510615555426900570, b = 1374463283923456787;
    (string Tag, string Expression, BigInteger Value)[] items = [
      ("subwrap", "mn - one", Wrap(min - 1, 64, true)),
      ("addwrap", "mx + one", Wrap(max + 1, 64, true)),
      ("mulwrap", "mx * mx", Wrap(max * max, 64, true)),
      ("mul", "a * b", Wrap(a * b, 64, true)),
      ("neg", "zero - mn", Wrap(-min, 64, true)),
      ("sum", "a + a + b", Wrap(a + a + b, 64, true)),
    ];
    var source = new StringBuilder();
    source.Append("DIM a AS INT64, b AS INT64, mx AS INT64, mn AS INT64, one AS INT64, zero AS INT64, r AS INT64, e AS INT64\n");
    source.Append("READ a, b, mx, one, zero\n");
    source.Append("mn = -mx - one\n");
    foreach (var (tag, expression, value) in items) {
      source.Append($"r = {expression}\n");
      source.Append(value == min ? "e = -9223372036854775807 - 1\n" : $"e = {value}\n");
      source.Append($"IF r = e THEN PRINT \"{tag}:ok\" ELSE PRINT \"{tag}:BAD\"\n");
    }
    source.Append($"DATA {a}, {b}, {max}, 1, 0\n");

    var output = RunOn8086(source.ToString(), optimize);

    Assert.That(output, Is.EqualTo(string.Join("\n", items.Select(item => item.Tag + ":ok"))));
  }

  /// <summary>
  /// The earlier dialects keep the x87 form byte for byte: under pb35 a QUAD that leaves its range is
  /// the integer indefinite, the minimum, as it always was on this target.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void Pb35_GivenAQuadOverflow_ThenTheX87FormIsKept(bool optimize) {
    const string source = """
      DIM mx AS QUAD, one AS QUAD, r AS QUAD
      READ mx, one
      r = mx + one
      IF r < 0 THEN PRINT "indefinite" ELSE PRINT "other"
      DATA 9223372036854775807, 1
      """;

    Assert.That(Output(Run(source, optimize, Dialect.Pb35)), Is.EqualTo("indefinite"));
  }

  /// <summary>
  /// pb36's shift operators on a LONG and a QUAD by a count read at run time: '&gt;&gt;' (arithmetic
  /// for a signed value), '&gt;&gt;&gt;' and '&lt;&lt;'. A LONG's arithmetic one and every QUAD one
  /// declined on this target; they shift a bit per pass now, the count saturated at the width, so a
  /// count of the width or more gives zero or the sign everywhere. (Two programs rather than one: all
  /// ten counts unoptimized come close to the 64 KB a COM image has for code, data and stack.)
  /// </summary>
  [TestCase(false, 0)]
  [TestCase(false, 1)]
  [TestCase(true, 0)]
  [TestCase(true, 1)]
  public void Pb36_GivenAShiftByARunTimeCount_ThenEveryCountMatchesBigInteger(bool optimize, int half) {
    const long q = -4340410370284600381;
    const int l = -1010580541;
    int[] counts = half == 0 ? [0, 1, 15, 17, 31] : [32, 33, 63, 64, 200];
    var source = new StringBuilder();
    source.Append("DIM q AS INT64, s AS INT64, e AS INT64, l AS INT32, r AS INT32, f AS INT32, n AS INTEGER\n");
    source.Append("READ q, l\n");
    var tags = new List<string>();
    foreach (var n in counts) {
      source.Append("READ n\n");
      var unsigned = new BigInteger(unchecked((ulong)q));
      (string Tag, string Expression, BigInteger Value)[] items = [
        ($"sar{n}", "q >> n", n < 64 ? new BigInteger(q) >> n : -1),
        ($"shr{n}", "q >>> n", n < 64 ? Wrap(unsigned >> n, 64, true) : 0),
        ($"shl{n}", "q << n", n < 64 ? Wrap(new BigInteger(q) << n, 64, true) : 0),
      ];
      foreach (var (tag, expression, value) in items) {
        source.Append($"s = {expression}\n");
        source.Append(value == long.MinValue ? "e = -9223372036854775807 - 1\n" : $"e = {value}\n");
        source.Append($"IF s = e THEN PRINT \"{tag}:ok\" ELSE PRINT \"{tag}:BAD\"\n");
        tags.Add(tag);
      }
      source.Append($"r = l >> n\nf = {(n < 32 ? l >> n : -1)}\n");
      source.Append($"IF r = f THEN PRINT \"lsar{n}:ok\" ELSE PRINT \"lsar{n}:BAD\"\n");
      tags.Add($"lsar{n}");
    }
    source.Append($"DATA {q}, {l}, {string.Join(", ", counts)}\n");

    var output = RunOn8086(source.ToString(), optimize);

    Assert.That(output, Is.EqualTo(string.Join("\n", tags.Select(tag => tag + ":ok"))));
  }

  /// <summary>
  /// Shapes that used to put an 80186 or 80386 instruction into an 8086 image: a wide helper's width
  /// argument pushed as an immediate (PUSH imm), an array of six-byte records indexed at run time (the
  /// two-operand IMUL, 0F AF), a QUAD shifted by a constant that is not a whole number of words and an
  /// INTEGER widened to a QUAD (shifts by an immediate other than one), and a QWORD read as a float
  /// (the sign smear of its top word), and a literal past the QUAD range stored into a QWORD (the wide
  /// conversion helper takes the literal's address as a pushed offset). Each still computes its
  /// answer, and none executes such an instruction.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void GivenShapesThatUsedPost8086Instructions_ThenTheImageRunsOnAn8086(bool optimize) {
    const string source = """
      TYPE Trio
        x AS INTEGER
        y AS INTEGER
        z AS INTEGER
      END TYPE
      DIM t(1 TO 5) AS Trio, i AS INTEGER, k AS INTEGER
      DIM w AS INT128, v AS INT128, q AS INT64, n AS INTEGER, u AS QWORD, d AS DOUBLE
      READ k, n
      FOR i = 1 TO 5
        t(i).y = i * k
      NEXT
      i = k - 4
      PRINT t(i).y; t(5).y
      READ w, v
      w = w * v + v
      PRINT STR$(w)
      q = n
      q = q << 20
      IF q = -3145728 THEN PRINT "shl:ok" ELSE PRINT "shl:BAD"
      q = q >>> 37
      IF q = 134217727 THEN PRINT "shr:ok" ELSE PRINT "shr:BAD"
      u = 18446744073709551615
      d = u
      PRINT d
      DATA 7, -3
      DATA 123456789012345, -98765
      """;
    var wide = Wrap(BigInteger.Parse("123456789012345") * -98765 - 98765, 128, true);

    var output = RunOn8086(source, optimize);

    Assert.That(output, Is.EqualTo(string.Join("\n",
      "21  35", wide.ToString(), "shl:ok", "shr:ok", " 1.84467440737096E+19")));
  }

  // ---- selection on the bare 8086: no 80186 or 80386 encodings in the machine code ----------------

  /// <summary>Whether a selected instruction is one the 8086 does not have.</summary>
  private static bool IsPost8086(MInstr instruction) => instruction.Opcode switch {
    MOpcode.Imul => instruction.Operands.Count > 1,
    MOpcode.Push => instruction.Operands[0] is MOperand.Immediate or MOperand.DataOffset or MOperand.BlockOffset,
    MOpcode.Shl or MOpcode.Shr or MOpcode.Sar or MOpcode.Rcl or MOpcode.Rcr
      => instruction.Operands[1] is MOperand.Immediate { Value: not 1 },
    MOpcode.Movzx or MOpcode.Movsx or MOpcode.Setcc or MOpcode.SetccMask or MOpcode.Cmovcc
      or MOpcode.Bswap or MOpcode.Shld or MOpcode.Shrd or MOpcode.Cdq => true,
    _ => false,
  };

  private static X86MachineFunction SelectFor8086(IrFunction function) {
    var selected = InstructionSelector.TrySelect(function, out var reason, SelectionTarget.Baseline);
    Assert.That(selected, Is.Not.Null, reason);
    var post8086 = selected!.AllInstructions.Where(IsPost8086).ToList();
    Assert.That(post8086, Is.Empty, "post-8086 instructions: " + string.Join("; ", post8086.Select(i => i.Opcode + " " + string.Join(", ", i.Operands))));
    return selected;
  }

  /// <summary>
  /// An element whose stride is not a power of two - a ten-byte EXT - indexed at run time is scaled by
  /// the accumulator multiply; the two-operand IMUL it used to get is 0F AF, an 80386 encoding.
  /// </summary>
  [Test]
  public void TrySelect_GivenARunTimeIndexIntoTenByteElements_ThenTheAccumulatorMultiplyScalesIt() {
    var index = new IrArgument(IrType.I16, 0);
    var function = new IrFunction("Element", IrType.I16, [index]);
    var entry = function.CreateBlock("entry");
    var cells = entry.Append(new IrAlloca(IrType.F80) { Count = 4 });
    var element = entry.Append(new IrGep(cells, index, IrType.F80));
    entry.Append(new IrRet(entry.Append(new IrLoad(IrType.I16, element))));

    var selected = SelectFor8086(function);

    Assert.That(selected.AllInstructions.Count(i => i.Opcode == MOpcode.Imul && i.Operands.Count == 1), Is.EqualTo(1));
  }

  /// <summary>
  /// A QUAD shifted by a constant that is not a whole number of words shifts each word by the rest;
  /// that shift went out as an immediate (C1, 80186) and goes through the 8086's own forms now.
  /// </summary>
  [TestCase(IrBinaryOp.Shl, 20)]
  [TestCase(IrBinaryOp.LShr, 37)]
  public void TrySelect_GivenAQuadShiftedByAConstant_ThenEveryWordShiftIsAn8086One(IrBinaryOp op, int count) {
    var function = new IrFunction("Shift", IrType.Void);
    var entry = function.CreateBlock("entry");
    var cell = entry.Append(new IrAlloca(IrType.I64));
    var value = entry.Append(new IrLoad(IrType.I64, cell));
    var shifted = entry.Append(new IrBinary(op, value, new IrConstantInt(IrType.I64, count)));
    entry.Append(new IrStore(shifted, cell));
    entry.Append(new IrRet(null));

    SelectFor8086(function);
  }

  /// <summary>
  /// An INTEGER widened to a QUAD and a QWORD read as a float both smear a sign across a word; that
  /// was SAR r,15 (C1, 80186) and is ADD r,r / SBB r,r on the 8086.
  /// </summary>
  [Test]
  public void TrySelect_GivenASignSmearedIntoAQuadOrAQwordCorrection_ThenItIsAddAndSbb() {
    var word = new IrArgument(IrType.I16, 0);
    var function = new IrFunction("Widen", IrType.Void, [word]);
    var entry = function.CreateBlock("entry");
    var quad = entry.Append(new IrAlloca(IrType.I64));
    entry.Append(new IrStore(entry.Append(new IrCast(IrCastOp.SExt, word, IrType.I64)), quad));
    var qword = entry.Append(new IrAlloca(IrType.U64));
    var real = entry.Append(new IrAlloca(IrType.F64));
    var unsigned = entry.Append(new IrLoad(IrType.U64, qword));
    entry.Append(new IrStore(entry.Append(new IrCast(IrCastOp.UIToFP, unsigned, IrType.F64)), real));
    entry.Append(new IrRet(null));

    var selected = SelectFor8086(function);

    Assert.That(selected.AllInstructions.Count(i => i.Opcode == MOpcode.Sbb
      && i.Operands is [MOperand.Register a, MOperand.Register b] && a.Reg.Equals(b.Reg)), Is.GreaterThanOrEqualTo(2));
  }

  /// <summary>
  /// A loop whose body ends in a conditional branch: back to the header, or into an IF arm that reads
  /// the header's value before it too returns to the header. The header phi's copy for the back edge
  /// used to sit before the branch, so the arm read the NEXT value instead of the current one (PRINT
  /// USING's comma loop wrote a stray byte after every comma). The copy belongs on the edge.
  /// </summary>
  [Test]
  public void TrySelect_GivenAnIfArmClosingALoopBody_ThenTheBackEdgeCopyDoesNotClobberWhatTheArmReads() {
    var n = new IrArgument(IrType.I16, 0);
    var function = new IrFunction("Commas", IrType.I16, [n]);
    var entry = function.CreateBlock("entry");
    var head = function.CreateBlock("head");
    var body = function.CreateBlock("body");
    var arm = function.CreateBlock("then");
    var exit = function.CreateBlock("exit");
    new IrBuilder(entry).Br(head);
    var loop = new IrBuilder(head);
    var length = loop.Phi(IrType.I16);
    var left = loop.Phi(IrType.I16);
    loop.CondBr(loop.Cmp(IrCmpPred.Sgt, left, IrBuilder.ConstInt(IrType.I16, 0)), body, exit);
    var step = new IrBuilder(body);
    var nextLeft = step.Add(left, IrBuilder.ConstInt(IrType.I16, -1));
    var nextLength = step.Add(length, IrBuilder.ConstInt(IrType.I16, 1));
    step.CondBr(step.Cmp(IrCmpPred.Sgt, nextLeft, IrBuilder.ConstInt(IrType.I16, 2)), arm, head);
    var comma = new IrBuilder(arm);
    var withComma = comma.Add(length, IrBuilder.ConstInt(IrType.I16, 2));
    comma.Br(head);
    length.AddIncoming(IrBuilder.ConstInt(IrType.I16, 0), entry);
    length.AddIncoming(nextLength, body);
    length.AddIncoming(withComma, arm);
    left.AddIncoming(n, entry);
    left.AddIncoming(nextLeft, body);
    left.AddIncoming(nextLeft, arm);
    new IrBuilder(exit).Ret(length);

    var selected = SelectFor8086(function);

    var read = selected.Blocks.Single(b => b.Label == "then").Instructions
      .First(i => i.Opcode == MOpcode.Mov && i.Operands is [_, MOperand.Register]);
    var current = ((MOperand.Register)read.Operands[1]).Reg;
    var branching = selected.Blocks.Where(b => b.Instructions.Any(i => i.Opcode is MOpcode.Jcc or MOpcode.Jmp
      && i.Operands is [MOperand.LabelRef { Name: "then" }])).ToList();
    Assert.That(branching, Is.Not.Empty);
    foreach (var block in branching)
      Assert.That(block.Instructions.Any(i => i.Effect.WrittenRegs.Any(index =>
        i.Operands[index] is MOperand.Register r && r.Reg.Equals(current))), Is.False,
        $"{block.Label} overwrites the header value the IF arm reads");
  }
}
