using System.Text.RegularExpressions;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>
/// The optimization table in the top-level README is a view of the pages under
/// <c>docs/optimizations/</c>, not a second place to record status.
///
/// It had drifted badly: 125 of its rows disagreed with the page they linked to, almost all of them
/// showing an optimization as planned that had already shipped, and one page had no row at all.
/// The status icons and the tally are therefore generated from the pages by
/// <c>scripts/gen-optimization-status.py</c>, which <c>generate.yml</c> runs on main after every
/// merge-train landing. A pull request changes its page only: when every optimization pull request
/// also bumped the same tally line, any two of them conflicted and the train landed one per run.
/// What stays checked here is what the generator cannot repair - a page with no row, a row with no
/// page, a marker nothing defines, a README that lost its tally.
/// </summary>
[TestFixture]
public sealed class OptimizationStatusTableTests {

  private static readonly string _root = Path.GetFullPath(Path.Combine(
    TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

  private static readonly Regex _pageStatus =
    new(@"^\|\s*\*\*Status\*\*\s*\|\s*(\S+)", RegexOptions.Multiline);

  private static readonly Regex _tableRow =
    new(@"^\|\s*(\S+)\s*\|\s*\[([A-Z]\d{4})\]\(docs/optimizations/", RegexOptions.Multiline);

  private static Dictionary<string, string> PageStatuses() {
    var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var path in Directory.EnumerateFiles(Path.Combine(_root, "docs", "optimizations"), "*.md")) {
      var id = Path.GetFileName(path).Split('-')[0];
      if (!Regex.IsMatch(id, @"^[A-Z]\d{4}$"))
        continue;                                   // the index page itself
      var match = _pageStatus.Match(File.ReadAllText(path));
      Assert.That(match.Success, Is.True, $"{id} has no Status row");
      statuses[id] = match.Groups[1].Value;
    }
    return statuses;
  }

  /// <summary>
  /// The index defines three markers. Pages have repeatedly arrived carrying a fourth - 🟨 and 🟢 have
  /// both appeared meaning "partial" and "implemented" - and a marker nothing defines is a marker the
  /// tally silently drops, so the counts stop adding up to the number of pages.
  /// </summary>
  [Test]
  public void Pages_GivenAStatusMarker_ThenItIsOneTheIndexDefines() {
    var undefined = PageStatuses()
      .Where(entry => entry.Value is not ("✅" or "\U0001F7E1" or "⬜"))
      .Select(entry => $"  {entry.Key}: {entry.Value}")
      .ToList();
    Assert.That(undefined, Is.Empty,
      "docs/optimizations/README.md defines exactly ✅ implemented, 🟡 partial and ⬜ planned");
  }

  [Test]
  public void Readme_GivenEveryOptimizationPage_ThenTheTableHasARowForIt() {
    var pages = PageStatuses();
    var readme = File.ReadAllText(Path.Combine(_root, "README.md"));
    var rows = _tableRow.Matches(readme)
      .Select(m => m.Groups[2].Value)
      .ToHashSet(StringComparer.Ordinal);

    Assert.Multiple(() => {
      Assert.That(pages.Keys.Except(rows, StringComparer.Ordinal), Is.Empty,
        "every optimization page needs a row in the README table");
      Assert.That(rows.Except(pages.Keys, StringComparer.Ordinal), Is.Empty,
        "every README row needs the page it links to");
    });
  }

  [Test]
  public void Readme_GivenTheStatusTally_ThenTheGeneratorFindsIt() {
    var readme = File.ReadAllText(Path.Combine(_root, "README.md"));
    var tally = Regex.Matches(readme,
      @"^\|\s*\*\*all\*\*\s*\|\s*\*\*(\d+)\*\*\s*\|\s*\*\*(\d+)\*\*\s*\|\s*\*\*(\d+)\*\*\s*\|\s*\*\*(\d+)\*\*",
      RegexOptions.Multiline);
    Assert.That(tally, Has.Count.EqualTo(1),
      "the README needs exactly one **all** tally row for scripts/gen-optimization-status.py to rewrite");
  }
}
