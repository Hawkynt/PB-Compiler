using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>O0100: selection must price the competing legal dispatch shapes before emitting any.</summary>
[TestFixture]
public sealed class PerfectHashDispatchCostTests {

  private static X86MachineFunction Select(int[] keys, int cpuLevel, bool wide = false, bool speed = true,
      bool optimize = true) {
    var selector = new IrArgument(wide ? IrType.I32 : IrType.I16, 0, "selector");
    var fn = new IrFunction("Dispatch", IrType.Void, [selector]);
    var entry = fn.CreateBlock("entry");
    var fallback = fn.CreateBlock("default");
    new IrBuilder(fallback).Ret();
    var sw = new IrSwitch(selector, fallback);
    foreach (var key in keys) {
      var target = fn.CreateBlock($"case{key}");
      new IrBuilder(target).Ret();
      sw.AddCase(key, target);
    }
    entry.Append(sw);
    Assert.That(IrVerifier.Verify(fn), Is.Empty);
    var machine = InstructionSelector.TrySelect(fn, out var reason,
      new SelectionTarget(Optimize: optimize, OptimizeSpeed: speed, OptimizeSize: !speed,
        CpuLevel: cpuLevel, Cost: TargetCost.For(cpuLevel, speed, !speed)));
    Assert.That(machine, Is.Not.Null, reason);
    return machine!;
  }

  private static MOperand.BlockAddressTable? Table(X86MachineFunction machine)
    => machine.AllInstructions.SelectMany(instruction => instruction.Operands)
      .OfType<MOperand.BlockAddressTable>().SingleOrDefault();

  [TestCase(86)]
  [TestCase(286)]
  [TestCase(386)]
  [TestCase(486)]
  [TestCase(586)]
  [TestCase(686)]
  public void Select_GivenCompactAndOversizedSparseHashes_ThenOnlyCompactHashWins(int cpuLevel) {
    var compact = Select([16, 33, 50, 67, 84, 101, 118, 135], cpuLevel);
    var oversized = Select([0, 128, 257, 514, 771, 1028, 1285, 1542], cpuLevel);
    Assert.Multiple(() => {
      Assert.That(Table(compact)?.KeyMask, Is.EqualTo(7));
      Assert.That(Table(oversized), Is.Null, "a 256-slot hash loses to the tree");
      Assert.That(oversized.AllInstructions.Count(i => i.Opcode == MOpcode.Cmp), Is.EqualTo(8));
    });
  }

  [Test]
  public void Select_GivenDenseTableAndHash_ThenPricesBothFootprints() {
    var dense = Select([0, 1, 2, 3, 4, 5, 6, 31], 86);
    var compact = Select([.. Enumerable.Range(0, 63), 255], 86);
    Assert.Multiple(() => {
      Assert.That(Table(dense), Is.Not.Null);
      Assert.That(Table(dense)!.Keys, Is.Null, "small dense table avoids the key verification");
      Assert.That(Table(compact)?.KeyMask, Is.EqualTo(63), "a much smaller hash can beat a dense table");
    });
  }

  [Test]
  public void Select_GivenWideKeys_ThenOnlySignExtendedWordKeysCanHash() {
    var keys = new[] { -16, 33, 50, 67, 84, 101, 118, 135 };
    var wide = Select(keys, 86, wide: true);
    var nonWord = Select([.. keys.Take(7), 65543], 86, wide: true);
    Assert.Multiple(() => {
      Assert.That(Table(wide)?.KeyMask, Is.EqualTo(7));
      Assert.That(wide.AllInstructions.Any(i => i.Opcode == MOpcode.Cwd), Is.True);
      Assert.That(Table(nonWord), Is.Null);
    });
  }

  [TestCase(false, true)]
  [TestCase(true, false)]
  public void Select_GivenNonSpeedObjectiveOrOptimizerOff_ThenNoHash(bool speed, bool optimize)
    => Assert.That(Table(Select([16, 33, 50, 67, 84, 101, 118, 135], 86,
      speed: speed, optimize: optimize)), Is.Null);

  [Test]
  public void Select_GivenEmptySlots_ThenTheyPointToTheDefault() {
    var table = Table(Select([17, 34, 51, 68, 85, 102, 119, 137], 86));
    Assert.That(table, Is.Not.Null);
    Assert.Multiple(() => {
      Assert.That(table!.KeyMask, Is.EqualTo(15));
      Assert.That(table.Blocks[0], Is.EqualTo("default"));
      Assert.That(table.Keys![0], Is.Zero, "even an empty slot whose key verifies must go to default");
      Assert.That(table.Blocks[1], Is.EqualTo("case17"));
      Assert.That(table.Blocks[8], Is.EqualTo("default"));
    });
  }

  [TestCase("LONG", -16, -16, "a")]
  [TestCase("LONG", -16, 65520, "z")]
  [TestCase("LONG", -16, -65552, "z")]
  [TestCase("DWORD", 16, 16, "a")]
  [TestCase("DWORD", 16, 65552, "z")]
  public void Execute_GivenWideSubject_ThenHighWordAliasesNeverMatch(
      string type, int firstKey, long subject, string expected) {
    var source = $"""
      DIM x AS {type}
      READ x
      SELECT CASE x
        CASE {firstKey}: PRINT "a"
        CASE 33: PRINT "b"
        CASE 50: PRINT "c"
        CASE 67: PRINT "d"
        CASE 84: PRINT "e"
        CASE 101: PRINT "f"
        CASE 118: PRINT "g"
        CASE 135: PRINT "h"
        CASE ELSE: PRINT "z"
      END SELECT
      DATA {subject}
      END
      """;
    var faithful = Run(source, Dialect.Pb36, optimize: false);
    var optimized = Run(source, Dialect.Pb36, optimize: true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized.Trim(), Is.EqualTo(expected));
    });
  }

  private static string Run(string source, Dialect dialect, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", dialect), "T.BAS", dialect);
    var model = Binder.Bind(unit, dialect);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize, OptimizeSpeed = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    return Cpu8086.Run(image).Output;
  }

  [TestCase(Dialect.Tb10)]
  [TestCase(Dialect.Tb11)]
  [TestCase(Dialect.Pb20)]
  [TestCase(Dialect.Pb21)]
  [TestCase(Dialect.Pb30)]
  [TestCase(Dialect.Pb31)]
  [TestCase(Dialect.Pb32)]
  [TestCase(Dialect.Pb35)]
  [TestCase(Dialect.Pb36)]
  [TestCase(Dialect.Qb10)]
  [TestCase(Dialect.Qb20)]
  [TestCase(Dialect.Qb30)]
  [TestCase(Dialect.Qb40)]
  [TestCase(Dialect.Qb45)]
  [TestCase(Dialect.Qbasic)]
  [TestCase(Dialect.Pds70)]
  [TestCase(Dialect.Pds71)]
  public void Execute_GivenMembersAndHashAliases_ThenBothModesAgree(Dialect dialect) {
    const string source = """
      DIM x AS INTEGER
      FOR i% = 1 TO 12
        READ x
        SELECT CASE x
          CASE 16: PRINT "a"
          CASE 33: PRINT "b"
          CASE 50: PRINT "c"
          CASE 67: PRINT "d"
          CASE 84: PRINT "e"
          CASE 101: PRINT "f"
          CASE 118: PRINT "g"
          CASE 135: PRINT "h"
          CASE ELSE: PRINT "z"
        END SELECT
      NEXT i%
      DATA 16,33,50,67,84,101,118,135,24,7,0,-1
      END
      """;
    var faithful = Run(source, dialect, optimize: false);
    var optimized = Run(source, dialect, optimize: true);
    Assert.Multiple(() => {
      Assert.That(optimized, Is.EqualTo(faithful));
      Assert.That(optimized.Trim().Replace("\r\n", "|").Replace("\n", "|"),
        Is.EqualTo("a|b|c|d|e|f|g|h|z|z|z|z"));
    });
  }
}
