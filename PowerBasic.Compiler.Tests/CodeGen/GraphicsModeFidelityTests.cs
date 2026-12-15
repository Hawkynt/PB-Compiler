using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.CodeGen;

[TestFixture, Category("Slow")]
[NonParallelizable]
public sealed class GraphicsModeFidelityTests {
  private static int[] Run(string source, bool isOptimized) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb36), "T.BAS", Dialect.Pb36),
      Dialect.Pb36);
    Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = isOptimized, Container = DosContainer.Exe };
    var image = generator.EmitExecutable();
    Assert.That(generator.Errors, Is.Empty, string.Join("; ", generator.Errors));
    Assert.That(generator.BackendDeclines, Is.Empty);
    var result = DosBoxRunner.RunWithFiles(image, ["RESULT.TXT"]);
    Assert.That(result.Files.ContainsKey("RESULT.TXT"), Is.True);
    return result.Files["RESULT.TXT"].Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
      .Select(int.Parse).ToArray();
  }

  [TestCase(7, false)]
  [TestCase(7, true)]
  [TestCase(8, false)]
  [TestCase(8, true)]
  [TestCase(9, false)]
  [TestCase(9, true)]
  [TestCase(12, false)]
  [TestCase(12, true)]
  public void GetPut_GivenAnUnalignedFourPlaneSprite_WhenTransferred_ThenPreservesLayoutAndVerbs(
      int mode, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      DIM s%(100)
      PSET (5,5),1
      PSET (6,5),2
      PSET (7,5),4
      PSET (8,5),8
      PSET (5,6),15
      GET (8,6)-(5,5),s%(0)
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,s%(0);s%(1);s%(2);s%(3);s%(4);s%(5);s%(6);s%(7);s%(8);s%(9)
      PUT (21,20),s%(0),PSET
      PRINT #1,POINT(21,20);POINT(22,20);POINT(23,20);POINT(24,20);POINT(21,21)
      PSET (31,20),3
      PUT (31,20),s%(0),XOR
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),XOR
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),AND
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),OR
      PRINT #1,POINT(31,20)
      PUT (31,20),s%(0),PRESET
      PRINT #1,POINT(31,20)
      CLOSE #1
      END
      """;
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] {
      4, 2, 128, 64, 32, 16, 128, 128, 128, 128, 1, 2, 4, 8, 15, 2, 3, 1, 1, 14,
    }));
  }

  [TestCase(2, 639, 199, 1, false)]
  [TestCase(8, 639, 199, 6, true)]
  [TestCase(9, 639, 349, 6, false)]
  [TestCase(9, 639, 349, 6, true)]
  [TestCase(11, 639, 479, 1, false)]
  public void Paint_GivenABorderAtThePhysicalEdge_WhenSeeded_ThenFillsBeyondMode13Dimensions(
      int mode, int right, int bottom, int color, bool isOptimized) {
    var source = $"""
      SCREEN {mode}
      LINE ({right - 6},{bottom - 6})-({right},{bottom}),1,B
      PAINT ({right - 3},{bottom - 3}),{color},1
      OPEN "RESULT.TXT" FOR OUTPUT AS #1
      PRINT #1,POINT({right - 5},{bottom - 5});POINT({right - 1},{bottom - 1});
      PRINT #1,POINT({right},{bottom});POINT({right - 7},{bottom - 7})
      CLOSE #1
      END
      """;
    // A one-bit mode uses the border color as the paint color.
    Assert.That(Run(source, isOptimized), Is.EqualTo(new[] { color, color, 1, 0 }));
  }
}
