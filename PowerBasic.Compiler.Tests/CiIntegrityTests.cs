using System.Text.RegularExpressions;

namespace PowerBasic.Compiler.Tests;

/// <summary>
/// Coverage is easy to lose by accident and hard to notice afterwards.
///
/// A branch that cannot get green has three cheap ways out: widen the category filter so the failing
/// tests stop being selected, mark them <c>[Ignore]</c>, or delete the workflow that runs them. All
/// three leave a green tick. One branch in this repository's backlog removes sixty-four files,
/// including two workflows and about forty test files, and its pull request reads as a normal
/// feature. These assertions make each of those routes fail loudly instead.
/// </summary>
[TestFixture]
public sealed class CiIntegrityTests {

  private static readonly string _root = Path.GetFullPath(Path.Combine(
    TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

  private static string Workflow(string name) =>
    File.ReadAllText(Path.Combine(_root, ".github", "workflows", name));

  /// <summary>
  /// The gate runs everything except the wall-clock tier. Any other filter means some part of the
  /// suite stopped being run, which is indistinguishable from it passing. The step is sharded: the
  /// surface and heavy shards select their listed fixtures, and backend and rest split everything
  /// else by the Backend namespace, so together they still select precisely
  /// <c>TestCategory!=Performance</c>, each test on exactly one shard.
  /// </summary>
  [Test]
  public void Ci_GivenTheCoreTestStep_ThenItStillRunsEverythingButPerformance() {
    var ci = Workflow("ci.yml");
    var core = Regex.Match(ci, @"name:\s*Core tests\b(.*?)(?=\n      - name:)", RegexOptions.Singleline);
    var step = core.Groups[1].Value;

    Assert.Multiple(() => {
      Assert.That(core.Success, Is.True, "the Core tests step is gone");
      Assert.That(ci, Does.Contain("shard: [surface, heavy, backend, rest]"), "all four core shards must run");
      Assert.That(step, Does.Contain(@"named=( ""${surface[@]}"" ""${heavy[@]}"" )"),
        "the unnamed shards must exclude both named fixture lists");
      Assert.That(step, Does.Contain(@"others=""TestCategory!=Performance$(printf '&%s' ""${named[@]/\~/!~}"")"""),
        "the unnamed shards must exclude exactly the named fixtures, nothing more");
      Assert.That(step, Does.Contain(@"surface) filter=""TestCategory!=Performance&($(IFS='|'; echo ""${surface[*]}""))"""),
        "the surface shard must select exactly its listed fixtures");
      Assert.That(step, Does.Contain(@"heavy)   filter=""TestCategory!=Performance&($(IFS='|'; echo ""${heavy[*]}""))"""),
        "the heavy shard must select exactly its listed fixtures");
      Assert.That(step, Does.Contain(@"backend) filter=""$others&FullyQualifiedName~.Tests.Backend."""),
        "the backend shard must take the Backend namespace of the unnamed tests");
      Assert.That(step, Does.Contain(@"rest)    filter=""$others&FullyQualifiedName!~.Tests.Backend."""),
        "the rest shard must take everything else, so backend and rest are complementary");
      Assert.That(step, Does.Contain(@"--filter ""$filter"""), "the step must run the shard filter it built");
      Assert.That(Regex.Matches(step, "--filter").Count, Is.EqualTo(1), "a second filter would narrow the suite");
      Assert.That(ci, Does.Contain("dotnet test"), "ci.yml no longer runs the tests at all");
    });
  }

  /// <summary>
  /// A skipped test reports as passing to everything that reads the run. There are none today, and a
  /// new one should be a deliberate decision rather than something that arrives inside a feature.
  /// </summary>
  [Test]
  public void Suite_GivenEveryFixture_ThenNothingIsSilencedWithIgnoreOrExplicit() {
    var silenced = Directory
      .EnumerateFiles(Path.Combine(_root, "PowerBasic.Compiler.Tests"), "*.cs", SearchOption.AllDirectories)
      .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                  && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
      .SelectMany(path => Regex.Matches(File.ReadAllText(path), @"\[(Ignore|Explicit)\(")
        .Select(_ => Path.GetFileName(path)))
      .Distinct()
      .ToList();

    Assert.That(silenced, Is.Empty,
      "use Assert.Ignore with a reason for a genuinely unavailable dependency; do not silence a fixture");
  }

  /// <summary>The workflows the branch ruleset requires have to exist to be able to report.</summary>
  [Test]
  public void Workflows_GivenTheRequiredChecks_ThenTheirWorkflowsArePresent() {
    var workflows = Path.Combine(_root, ".github", "workflows");
    Assert.Multiple(() => {
      Assert.That(File.Exists(Path.Combine(workflows, "ci.yml")), Is.True, "ci.yml provides ubuntu-latest and windows-latest");
      Assert.That(File.Exists(Path.Combine(workflows, "smoke.yml")), Is.True, "smoke.yml is the fast tier");
      Assert.That(Workflow("ci.yml"), Does.Contain("syntax oracle"), "the PB35 / PDS syntax oracle is a required check");
    });
  }
}
