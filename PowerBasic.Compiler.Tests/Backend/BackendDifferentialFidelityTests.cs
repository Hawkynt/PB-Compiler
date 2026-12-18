using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Backend;

/// <summary>
/// What the oracle-free corpus differential (<see cref="BackendCorpusDifferentialTests"/>) observes
/// about non-integral values. Its two builds may legitimately keep a value in an 80-bit register in
/// one and spill it in the other, so the executor has to carry the coprocessor's extended
/// temporaries bit for bit; a host <c>double</c> rounds away exactly the bits such a pair could
/// disagree on.
/// </summary>
[TestFixture]
public sealed class BackendDifferentialFidelityTests {

  private static string Observe(string source, bool optimize) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36);
    var model = Binder.Bind(unit, Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    var behaviour = BackendCorpusDifferentialTests.Observe(image, out var why);
    Assert.That(behaviour, Is.Not.Null, why);
    return behaviour!.Output;
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Extended_GivenAHalfBelowBinary64Resolution_ThenTheDifferentialSeesIt(bool optimize) {
    // 2^52 + 0.5 is exact in EXT and not in DOUBLE: a host-double executor prints 0.
    const string source = """
      a## = 1
      FOR i% = 1 TO 52
        a## = a## * 2
      NEXT i%
      b## = a## + .5
      PRINT b## - a##
      END
      """;
    Assert.That(Observe(source, optimize), Does.Contain(".5"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Single_GivenAThirdRoundedThroughTheStore_ThenTheDifferentialPrintsTheSingleValue(bool optimize) {
    // 1/3 stored to SINGLE and widened back differs from 1/3 by about 1e-8; the difference is
    // printed at DOUBLE width so both rounding steps are visible.
    const string source = """
      s! = 1
      s! = s! / 3
      d# = s!
      t# = 1
      t# = t# / 3
      PRINT d# - t#
      END
      """;
    Assert.That(Observe(source, optimize), Does.Contain("9.934107"));
  }
}
