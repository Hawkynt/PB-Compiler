using System.Diagnostics;
using System.Text;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// A procedure with many values live across calls (#997): one SUB with <c>6n</c> LONG and <c>n</c>
/// STRING locals and a SELECT CASE of <c>n</c> cases, each calling a FUNCTION six times and storing
/// into SHARED arrays - the shape of a translated constructor that sets up a table per variant. Every
/// spill round of the allocator walked the whole procedure (its value census and its liveness), and
/// the rounds grew with the procedure, so doubling it multiplied the build time by five.
/// </summary>
[TestFixture]
public sealed class SpillScalingTests {

  /// <summary>The program of the #997 generator with <paramref name="cases"/> cases.</summary>
  internal static string Program(int cases) {
    var text = new StringBuilder();
    text.Append("DECLARE FUNCTION F&(BYVAL a AS LONG)\n");
    text.Append("DECLARE SUB Big(BYVAL v AS STRING)\n");
    text.Append("DIM o(100) AS SHARED LONG, s(100) AS SHARED STRING\n");
    text.Append("FUNCTION F&(BYVAL a AS LONG)\n  F& = a + 1\nEND FUNCTION\n");
    // a far code segment of its own, so that forty cases and more still build
    text.Append("$SEGMENT\n");
    text.Append("SUB Big(BYVAL v AS STRING)\n  LOCAL ");
    text.Append(string.Join(", ", Enumerable.Range(0, cases * 6).Select(i => $"t{i} AS LONG")));
    text.Append(", ");
    text.Append(string.Join(", ", Enumerable.Range(0, cases).Select(i => $"q{i} AS STRING")));
    text.Append("\n  SELECT CASE v\n");
    for (var k = 0; k < cases; ++k) {
      text.Append($"  CASE \"V{k}\"\n");
      for (var j = 0; j < 6; ++j)
        text.Append($"    t{k * 6 + j} = F&({k * 7 + j}) + o({j})\n    o({j}) = t{k * 6 + j}\n");
      text.Append($"    q{k} = \"name\" + STR$(t{k * 6})\n    s({k % 100}) = q{k}\n");
    }
    text.Append("  END SELECT\n  PRINT t0; s(1)\nEND SUB\nCALL Big(\"V3\")\nEND\n");
    return text.ToString();
  }

  private static byte[] Compile(string source) => Compile(source, out _);

  /// <summary>Builds <paramref name="source"/> for PB 3.5 without the optimizer; <paramref name="walked"/> is the allocator's whole-function work.</summary>
  private static byte[] Compile(string source, out long walked) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "SPILL.BAS", Dialect.Pb35), "SPILL.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model);
    var before = AllocatorWork.InstructionsWalked;
    var image = generator.EmitExecutable();
    walked = AllocatorWork.InstructionsWalked - before;
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("BIG").IgnoreCase, "the SUB must be routed, or this measures nothing");
    return image;
  }

  [Test]
  public void Program_GivenTwoCases_ThenItBuilds()
    => Assert.That(Compile(Program(2)), Is.Not.Empty);

  /// <summary>
  /// The allocator's whole-function walks grow with the procedure, not with its square: doubling the
  /// cases at most two and a half times the instructions walked. At a6735072 each doubling took four
  /// (5, 10 and 20 cases walked 813 913, 3 277 668 and 13 717 003 instructions); since #997 10, 20 and
  /// 40 cases walk 354 050, 756 904 and 1 740 892. Eighty cases no longer fit one far code segment.
  /// </summary>
  [Test, Category("Slow")]
  public void Program_GivenTwiceTheCases_ThenTheAllocatorWalksAboutTwiceAsMuch() {
    long Walked(int cases) {
      Compile(Program(cases), out var walked);
      return walked;
    }
    var (ten, twenty, forty) = (Walked(10), Walked(20), Walked(40));
    var counts = $"instructions walked: 10 cases {ten}, 20 cases {twenty}, 40 cases {forty}";
    Assert.That((double)twenty / ten, Is.LessThanOrEqualTo(2.5), counts);
    Assert.That((double)forty / twenty, Is.LessThanOrEqualTo(2.5), counts);
  }

  /// <summary>A local measurement: forty cases took 275 s at a6735072 (52 s for twenty), 12 s since #997.</summary>
  [Test, Category("Performance")]
  public void Program_GivenFortyCases_ThenItBuildsInBoundedTime() {
    var source = Program(40);
    var watch = Stopwatch.StartNew();
    Compile(source);
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), "the spill rounds of a SUB with 240 LONG locals live across calls");
  }

}
