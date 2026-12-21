using System.Text;
using PowerBasic.Compiler.Cli;
using PowerBasic.Compiler.Tests.CodeGen;

namespace PowerBasic.Compiler.Tests.Showcase;

/// <summary>
/// The PB 3.6 showcase: one small program per feature group of the README's PB 3.6 section, in
/// tests/showcase/NAME.BAS with its output in NAME.expected.
///
/// Each program must print its expected output three ways - compiled as pb36 with the optimizer
/// (the dialect default), compiled with <c>--no-optimize</c>, and lifted with <c>--emit-basic</c>
/// and compiled back as pb35 - so the back-emitter's reconstruction is held to the same output as
/// the original. docs/PB36-SHOWCASE.md, which shows each program next to its lifted form, is
/// GENERATED from the same sources and fails here when the committed copy is stale.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class Pb36ShowcaseTests {

  private static readonly string _root = Path.GetFullPath(Path.Combine(
    TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

  private static string ShowcaseDirectory => Path.Combine(_root, "tests", "showcase");

  private static string DocumentPath => Path.Combine(_root, "docs", "PB36-SHOWCASE.md");

  /// <summary>The programs in the README's order of feature groups.</summary>
  internal static readonly string[] Programs =
    ["DECLS", "OPERS", "PROCS", "OBJECTS", "TYPES", "GENS", "EXCEPT", "FLOW"];

  private sealed record Program(string Name, string Title, string Feature, string Lifting, string Body, string Expected);

  /// <summary>
  /// Reads a program: a header of comment lines (<c>' PB 3.6 showcase: title</c>, then
  /// <c>' @feature</c> and <c>' @lifting</c> paragraphs, continued on <c>'   </c> lines), a blank
  /// line, and the program body.
  /// </summary>
  private static Program Load(string name) {
    var lines = File.ReadAllText(Path.Combine(ShowcaseDirectory, name + ".BAS")).ReplaceLineEndings("\n").Split('\n');
    var header = lines.TakeWhile(l => l.StartsWith('\'')).ToList();
    var body = string.Join("\n", lines.Skip(header.Count).SkipWhile(l => l.Length == 0)).TrimEnd('\n');
    const string titlePrefix = "' PB 3.6 showcase: ";
    Assert.That(header, Is.Not.Empty.And.Some.StartsWith(titlePrefix), $"{name}.BAS: header needs '{titlePrefix}title'");
    var sections = new Dictionary<string, StringBuilder>();
    StringBuilder? current = null;
    foreach (var line in header.Skip(1)) {
      if (line.StartsWith("' @")) {
        var key = line[3..].Split(' ')[0];
        current = sections[key] = new StringBuilder(line[(3 + key.Length)..].Trim());
      } else if (current is not null) {
        current.Append(' ').Append(line.TrimStart('\'').Trim());
      }
    }
    Assert.That(sections.Keys, Is.EquivalentTo(new[] { "feature", "lifting" }), $"{name}.BAS: header sections");
    var expected = DosBoxRunner.Normalize(File.ReadAllText(Path.Combine(ShowcaseDirectory, name + ".expected"))).TrimEnd('\n') + "\n";
    return new(name, header[0][titlePrefix.Length..].Trim(), sections["feature"].ToString(), sections["lifting"].ToString(), body, expected);
  }

  private static string SourcePath(string name) => Path.Combine(ShowcaseDirectory, name + ".BAS");

  /// <summary><c>pbc --dialect pb36 --emit-basic</c> with the dialect's default optimizer, as a user runs it.</summary>
  private static string Lift(string name) {
    var stdout = new StringWriter();
    var stderr = new StringWriter();
    var code = Driver.Run(["--dialect", "pb36", "--emit-basic", SourcePath(name)], stdout, stderr);
    Assert.That(code, Is.Zero, $"{name}: --emit-basic failed: {stderr}");
    return stdout.ToString().ReplaceLineEndings("\n").Trim('\n') + "\n";
  }

  private static byte[] Compile(string path, params string[] options) {
    var output = Path.Combine(Path.GetTempPath(), $"pbshow-{Guid.NewGuid():N}.exe");
    try {
      var stderr = new StringWriter();
      var code = Driver.Run([.. options, path, "-o", output], TextWriter.Null, stderr);
      Assert.That(code, Is.Zero, $"{Path.GetFileName(path)} {string.Join(' ', options)}: {stderr}");
      return File.ReadAllBytes(output);
    } finally {
      File.Delete(output);
    }
  }

  private static string WriteLifted(string name) {
    var path = Path.Combine(Path.GetTempPath(), $"pbshow-{Guid.NewGuid():N}-{name}.BAS");
    File.WriteAllText(path, Lift(name).Replace("\n", "\r\n"), Encoding.Latin1);
    return path;
  }

  [Test]
  public void Programs_GivenShowcaseDirectory_ThenEveryProgramIsListedWithItsOutput() {
    var onDisk = Directory.GetFiles(ShowcaseDirectory, "*.BAS").Select(Path.GetFileNameWithoutExtension).Order().ToList();
    Assert.Multiple(() => {
      Assert.That(onDisk, Is.EquivalentTo(Programs), "Programs lists every tests/showcase/*.BAS, in document order");
      foreach (var name in Programs)
        Assert.That(File.Exists(Path.Combine(ShowcaseDirectory, name + ".expected")), Is.True, $"{name}.expected");
    });
  }

  /// <summary>The lifted source of every program is accepted by the pb35 dialect (no DOSBox needed).</summary>
  [TestCaseSource(nameof(Programs))]
  public void Lift_GivenShowcaseProgram_ThenPb35CompilesTheLiftedSource(string name) {
    var lifted = WriteLifted(name);
    try {
      Assert.That(Compile(lifted, "--dialect", "pb35"), Is.Not.Empty);
    } finally {
      File.Delete(lifted);
    }
  }

  /// <summary>Optimized pb36, unoptimized pb36 and the lifted pb35 program all print the expected output.</summary>
  [TestCaseSource(nameof(Programs))]
  [Category("Slow")]
  public void Run_GivenShowcaseProgram_ThenNativeAndLiftedBuildsPrintTheExpectedOutput(string name) {
    Assume.That(DosBoxRunner.Executable, Is.Not.Null, "DOSBox not found - skipped");
    var program = Load(name);
    var lifted = WriteLifted(name);
    try {
      var builds = new (string Label, byte[] Image)[] {
        ("pb36 optimized", Compile(SourcePath(name), "--dialect", "pb36")),
        ("pb36 --no-optimize", Compile(SourcePath(name), "--dialect", "pb36", "--no-optimize")),
        ("lifted, compiled as pb35", Compile(lifted, "--dialect", "pb35")),
      };
      // run first: the runner's own Assume calls may not sit inside Assert.Multiple
      var outputs = builds.Select(b => (b.Label, Output: DosBoxRunner.Normalize(DosBoxRunner.Run(b.Image)).TrimEnd('\n') + "\n")).ToList();
      Assert.Multiple(() => {
        foreach (var (label, output) in outputs)
          Assert.That(output, Is.EqualTo(program.Expected), label);
      });
    } finally {
      File.Delete(lifted);
    }
  }

  [Test]
  public void Document_GivenShowcasePrograms_ThenPb36ShowcaseMdIsCurrent() {
    var expected = Render(Programs.Select(Load).ToList());
    var actual = File.Exists(DocumentPath) ? File.ReadAllText(DocumentPath).ReplaceLineEndings("\n") : "";
    if (actual == expected)
      return;
    File.WriteAllText(DocumentPath, expected);
    Assert.Fail("docs/PB36-SHOWCASE.md was stale and has been regenerated - review and commit it");
  }

  private static string Render(IReadOnlyList<Program> programs) {
    var text = new StringBuilder()
      .Append("# PB 3.6 showcase\n\n")
      .Append("<!-- GENERATED by Pb36ShowcaseTests from tests/showcase/. Edit the programs, not this file. -->\n\n")
      .Append("One small program per feature group of the [PB 3.6 section of the README](../README.md#-powerbasic-36--whats-new),\n")
      .Append("each shown next to the PB 3.5 program `pbc --dialect pb36 --emit-basic` lifts it to (with the\n")
      .Append("optimizer on, the pb36 default, so folded calls appear as constants). The lifted program is\n")
      .Append("ordinary PB 3.5: `Pb36ShowcaseTests` compiles each source optimized and with `--no-optimize`,\n")
      .Append("compiles its lifted form with `--dialect pb35`, runs all three under DOSBox and requires each to\n")
      .Append("print the output shown below the pair. Lifted names starting with `S_`, `S` or `pbtmp` are the\n")
      .Append("compiler's own (`$`-prefixed names in the binder). The language itself is described in\n")
      .Append("[PB36-LANGUAGE.md](PB36-LANGUAGE.md).\n\n")
      .Append("The lifted programs are checked with this compiler's pb35 dialect, not with genuine PBC 3.5.\n")
      .Append("Where a lift is not exact:\n\n")
      .Append("- `INT128` … `UINT512` lift to `QUAD`, which is exact only while every value fits in 64 bits.\n")
      .Append("- A closure's captured local becomes one `SHARED` cell per defining procedure, so a recursive or\n")
      .Append("  re-entrant call of that procedure shares it.\n")
      .Append("- `PROPAGATE(Fetch())` inside a `TRY` returns with `EXIT SUB` and skips that `TRY`'s `FINALLY` and `DEFER`s.\n")
      .Append("- In a generator's `CATCH`, `ERR` reads a copy saved in a `STATIC` of `MoveNext`, shared by every\n")
      .Append("  enumerator of that generator.\n")
      .Append("- `XMS` and `EMS` arrays become ordinary arrays in conventional memory, with PB 3.5's size limits.\n")
      .Append("- A `STRING` property with storage lifts to a variable-length `STRING` field in the `TYPE`, which\n")
      .Append("  this compiler's pb35 accepts and genuine PB 3.5 does not.\n\n");
    for (var i = 0; i < programs.Count; ++i)
      text.Append($"{i + 1}. [{programs[i].Title}](#{Anchor(i + 1, programs[i].Title)})\n");
    text.Append('\n');
    for (var i = 0; i < programs.Count; ++i) {
      var p = programs[i];
      text.Append($"## {i + 1}. {p.Title}\n\n")
        .Append($"{p.Feature}\n\n")
        .Append($"**Lifting.** {p.Lifting}\n\n")
        .Append("<table>\n")
        .Append($"<tr><th>PB 3.6: <a href=\"../tests/showcase/{p.Name}.BAS\">tests/showcase/{p.Name}.BAS</a></th><th>Lifted to PB 3.5</th></tr>\n")
        .Append("<tr>\n<td valign=\"top\">\n\n")
        .Append($"<pre>\n{Escape(p.Body)}\n</pre>\n\n")
        .Append("</td>\n<td valign=\"top\">\n\n")
        .Append($"<pre>\n{Escape(Lift(p.Name).TrimEnd('\n'))}\n</pre>\n\n")
        .Append("</td>\n</tr>\n</table>\n\n")
        .Append("Output (all three builds):\n\n")
        .Append($"```text\n{p.Expected}```\n\n");
    }
    return text.ToString().TrimEnd('\n') + "\n";
  }

  /// <summary>The three characters that are markup inside a &lt;pre&gt; block.</summary>
  private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

  /// <summary>GitHub's heading anchor: lower case, spaces to dashes, punctuation dropped.</summary>
  private static string Anchor(int number, string title)
    => new string($"{number}. {title}".ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray()).Replace(' ', '-');
}
