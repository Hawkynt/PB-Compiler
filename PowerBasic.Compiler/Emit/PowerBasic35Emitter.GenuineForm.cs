using System.Text.RegularExpressions;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Emit;

/// <summary>
/// The last step of a lift: what this compiler's pb35 also takes in a wider form, written the way PBC 3.50
/// takes it (#896). Each rule was read off the genuine compiler.
/// <list type="bullet">
///   <item><c>LOCAL x AS type</c>, <c>STATIC x AS type</c> and <c>SHARED x AS type</c> are errors 527: these
///   statements take names and suffixes only. <c>DIM x AS LOCAL type</c> is the form with a type.</item>
///   <item><c>DIM k%</c> is error 525 for anything but an array: a procedure says <c>LOCAL k%</c>, and the main
///   program just uses the name.</item>
///   <item><c>SHARED x</c> in a procedure does not reach a module variable declared <c>DIM x AS LONG</c>; the
///   declaration has to be <c>DIM x AS SHARED LONG</c>.</item>
///   <item>A label belongs to the program, not to its procedure: error 466 for the second one.</item>
///   <item>A function name in its own body is a call of the function (error 481 without the arguments), so a
///   result that is read back lives in a local.</item>
///   <item>ON ERROR in a procedure runs the handler in the frame of the procedure that failed;
///   <c>ON LOCAL ERROR</c> returns to the one that set it, which is what a pb36 handler does.</item>
///   <item>A keyword is no name for a variable, procedure, TYPE or field, whatever its suffix.</item>
/// </list>
/// </summary>
public sealed partial class PowerBasic35Emitter {

  [GeneratedRegex(@"^(\s*)(LOCAL|STATIC|SHARED)\s+(.*\sAS\s.*)$", RegexOptions.IgnoreCase)]
  private static partial Regex TypedStorage();

  [GeneratedRegex(@"^\s*(?:SUB|FUNCTION)\s+([A-Za-z][A-Za-z0-9_]*)", RegexOptions.IgnoreCase)]
  private static partial Regex ProcedureStart();

  [GeneratedRegex(@"^\s*([A-Za-z][A-Za-z0-9_]*):\s*$")]
  private static partial Regex LabelLine();

  /// <summary>A string literal, a comment to the end of the line, or a name with its suffix.</summary>
  [GeneratedRegex("\"[^\"]*\"|'.*$|(?<![A-Za-z0-9_&%])[A-Za-z][A-Za-z0-9_]*(?:\\?{1,3}|&{1,2}|%|!|#{1,2}|@{1,2}|\\$)?")]
  private static partial Regex Word();

  private string InGenuineForm(string source) {
    var lines = source.Split('\n').ToList();
    var keywords = this.KeywordNames();
    var inRecord = false;
    var shared = SharedNames(lines);
    var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var start = 0; start < lines.Count;) {
      var procedure = ProcedureStart().Match(lines[start]);
      var end = start + 1;
      while (end < lines.Count && !ProcedureStart().IsMatch(lines[end]))
        ++end;
      this.UniqueLabels(lines, start, end, procedure.Success ? procedure.Groups[1].Value : "Main", labels);
      if (this._model.Dialect == Dialect.Pb36 && procedure.Success)
        for (var i = start; i < end; ++i)
          lines[i] = ErrorHandler().Replace(lines[i], "ON LOCAL ERROR $1");
      if (!procedure.Success)
        for (var i = start; i < end; ++i)
          lines[i] = SharedDim(lines[i], shared);
      for (var i = start; i < end; ++i) {
        inRecord &= !RecordEnd().IsMatch(lines[i]);
        var storage = !procedure.Success ? null : lines[start].Contains(") STATIC", StringComparison.Ordinal) ? "STATIC" : "LOCAL";
        lines[i] = TypedDim(SuffixedDim(RenameKeywords(lines[i], keywords, inRecord), storage), procedure.Success);
        inRecord |= RecordStart().IsMatch(lines[i]);
      }
      start = end;
    }
    return string.Join('\n', lines.Where(line => line != _dropped));
  }

  /// <summary>Stands for a line that has nothing left to say.</summary>
  private const string _dropped = "\0";

  [GeneratedRegex(@"^(\s*)DIM\s+(.*)$", RegexOptions.IgnoreCase)]
  private static partial Regex PlainDim();

  [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(?:\?{1,3}|&{1,2}|%|!|#{1,2}|@{1,2}|\${1,2})$")]
  private static partial Regex SuffixedName();

  /// <summary>Takes the plain variables with a suffix out of a DIM and declares them with <paramref name="storage"/>, if any.</summary>
  private static string SuffixedDim(string line, string? storage) {
    if (PlainDim().Match(line) is not { Success: true } match)
      return line;
    var items = SplitTopLevel(match.Groups[2].Value).ToList();
    var suffixed = items.Where(item => SuffixedName().IsMatch(item)).ToList();
    if (suffixed.Count == 0)
      return line;
    var written = new List<string>();
    if (suffixed.Count < items.Count)
      written.Add($"{match.Groups[1].Value}DIM {string.Join(", ", items.Except(suffixed))}");
    if (storage != null)
      written.Add($"{match.Groups[1].Value}{storage} {string.Join(", ", suffixed)}");
    return written.Count == 0 ? _dropped : string.Join('\n', written);
  }

  [GeneratedRegex(@"\bON ERROR (GOTO|RESUME)\b")]
  private static partial Regex ErrorHandler();

  [GeneratedRegex(@"(?:^\s*|\b(?:THEN|ELSE)\s+|:\s+)$")]
  private static partial Regex StatementStart();

  /// <summary>
  /// Gives the function whose body was written from <paramref name="start"/> a local for its result when the
  /// body also reads that result, and hands the local over at each way out.
  /// </summary>
  private void ReadResultFromLocal(int start, string name, ProcedureSymbol proc) {
    var body = this._sb.ToString(start, this._sb.Length - start);
    bool IsResult(string word) => word.TrimEnd('%', '&', '!', '#', '$', '@', '?').Equals(name.TrimEnd('$'), StringComparison.OrdinalIgnoreCase);
    static bool IsStore(string line, Match word)
      => StatementStart().IsMatch(line[..word.Index]) && line[(word.Index + word.Length)..].TrimStart().StartsWith('=');
    static bool IsCall(string line, Match word) => line[(word.Index + word.Length)..].StartsWith('(');

    var lines = body.Split('\n');
    if (proc.ReturnType is not { } type || !lines.Any(line => Word().Matches(line).Any(word => IsResult(word.Value) && !IsCall(line, word) && !IsStore(line, word))))
      return;
    var local = name.TrimEnd('$') + "_result";
    for (var i = 0; i < lines.Length; ++i) {
      var line = lines[i];
      line = Word().Replace(line, word => IsResult(word.Value) && !IsCall(line, word)
          || word.Value.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) && IsStore(line, word) ? local : word.Value);
      lines[i] = line.Replace("EXIT FUNCTION", $"{name} = {local}: EXIT FUNCTION");
    }
    this._sb.Length = start;
    this.Line($"DIM {local} AS LOCAL {StorageText(type)}");
    this._sb.Append(string.Join('\n', lines));
    this.Line($"{name} = {local}");
  }

  [GeneratedRegex(@"^\s*SHARED\s+(.*)$", RegexOptions.IgnoreCase)]
  private static partial Regex SharedStatement();

  [GeneratedRegex(@"^(\s*(?:DIM(?:\s+(?:DYNAMIC|HUGE|VIRTUAL))?|REDIM)\s)((?!SHARED\s).*\sAS\s.*)$", RegexOptions.IgnoreCase)]
  private static partial Regex ModuleDim();

  private static string NameOf(string declaration) => declaration.Split('(', ' ')[0];

  private static HashSet<string> SharedNames(List<string> lines)
    => lines.Select(line => SharedStatement().Match(line)).Where(match => match.Success)
      .SelectMany(match => SplitTopLevel(match.Groups[1].Value)).Select(NameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);

  /// <summary>Marks the variables a procedure names in SHARED at their module-level declaration, each in a DIM of its own.</summary>
  private static string SharedDim(string line, HashSet<string> shared) {
    if (shared.Count == 0 || ModuleDim().Match(line) is not { Success: true } match)
      return line;
    var dim = match.Groups[1].Value;
    var items = SplitTopLevel(match.Groups[2].Value).ToList();
    var reached = items.Where(item => shared.Contains(NameOf(item)) && item.Contains(" AS ") && !item.Contains(" AT ") && !item.Contains(" AS SHARED ")).ToList();
    if (reached.Count == 0)
      return line;
    var others = items.Except(reached).ToList();
    var marked = dim + string.Join(", ", reached.Select(item => item.Replace(" AS ", " AS SHARED ")));
    return others.Count == 0 ? marked : $"{marked}\n{dim}{string.Join(", ", others)}";
  }

  private static string TypedDim(string line, bool inProcedure) {
    if (TypedStorage().Match(line) is not { Success: true } match)
      return line;
    var (indent, storage) = (match.Groups[1].Value, match.Groups[2].Value.ToUpperInvariant());
    var (typed, plain) = (new List<string>(), new List<string>());
    foreach (var item in SplitTopLevel(match.Groups[3].Value))
      if (item.IndexOf(" AS ", StringComparison.OrdinalIgnoreCase) is var at and >= 0)
        typed.Add(inProcedure || storage == "SHARED" ? $"{item[..at]} AS {storage} {item[(at + 4)..]}" : item);
      else
        plain.Add(item);
    var dim = $"{indent}DIM {string.Join(", ", typed)}";
    return plain.Count == 0 ? dim : $"{dim}\n{indent}{storage} {string.Join(", ", plain)}";
  }

  /// <summary>The items of a list, split at the commas outside parentheses.</summary>
  private static IEnumerable<string> SplitTopLevel(string list) {
    var (depth, start) = (0, 0);
    for (var i = 0; i < list.Length; ++i)
      if (list[i] == '(')
        ++depth;
      else if (list[i] == ')')
        --depth;
      else if (list[i] == ',' && depth == 0) {
        yield return list[start..i].Trim();
        start = i + 1;
      }
    yield return list[start..].Trim();
  }

  /// <summary>Renames the labels of one procedure that an earlier part of the program already has.</summary>
  private void UniqueLabels(List<string> lines, int start, int end, string procedure, HashSet<string> taken) {
    var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = start; i < end; ++i)
      if (LabelLine().Match(lines[i]) is { Success: true } label && !taken.Add(label.Groups[1].Value)) {
        var name = $"{label.Groups[1].Value}_{procedure}";
        while (!taken.Add(name))
          name += "_";
        renames[label.Groups[1].Value] = name;
      }
    if (renames.Count > 0)
      for (var i = start; i < end; ++i)
        if (LabelLine().IsMatch(lines[i]) || _labelUse.IsMatch(lines[i]))
          lines[i] = Word().Replace(lines[i], word => renames.GetValueOrDefault(word.Value, word.Value));
  }

  private static readonly Regex _labelUse = new(@"\b(GOTO|GOSUB|RESUME|RESTORE|RETURN|CODEPTR|CODEPTR32|CODESEG)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

  /// <summary>
  /// The program's own names that are keywords of PBC 3.50, by what they name. The kinds are apart because
  /// a field called <c>Len</c> must not take the function <c>LEN</c> with it.
  /// </summary>
  private sealed record OwnKeywords(HashSet<string> Fields, HashSet<string> Types, HashSet<string> Others);

  private OwnKeywords KeywordNames() {
    static HashSet<string> Keywords(IEnumerable<string> names)
      => names.Select(name => name.TrimEnd('%', '&', '!', '#', '$', '@', '?', '(', ')')).Where(_pbc35Keywords.Contains)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    var variables = this._model.ModuleVariables.Concat(this._model.ProcedureList.SelectMany(proc => proc.Variables));
    return new(Keywords(this._model.Udts.Values.SelectMany(type => type.Fields).Select(field => field.Name)),
      Keywords(this._model.Udts.Keys),
      Keywords(variables.Select(variable => variable.Value.Name)
        .Concat(this._model.ProcedureList.Where(proc => !proc.IsExternal).Select(proc => proc.Name))));
  }

  [GeneratedRegex(@"\b(AS|TYPE|UNION|LOCAL|STATIC|SHARED)\s+$", RegexOptions.IgnoreCase)]
  private static partial Regex BeforeType();

  private static string RenameKeywords(string line, OwnKeywords keywords, bool inRecord) {
    if (keywords is { Fields.Count: 0, Types.Count: 0, Others.Count: 0 } || line.TrimStart() is ['$' or '!', ..])
      return line;
    return Word().Replace(line, word => {
      var plain = word.Value.TrimEnd('%', '&', '!', '#', '$', '@', '?');
      var before = line[..word.Index];
      var own = before.EndsWith('.') || inRecord && before.Trim().Length == 0 ? keywords.Fields
        : BeforeType().IsMatch(before) ? keywords.Types : keywords.Others;
      return own.Contains(plain) ? plain + "_" + word.Value[plain.Length..] : word.Value;
    });
  }

  [GeneratedRegex(@"^\s*(TYPE|UNION)\s", RegexOptions.IgnoreCase)]
  private static partial Regex RecordStart();

  [GeneratedRegex(@"^\s*END\s+(TYPE|UNION)\b", RegexOptions.IgnoreCase)]
  private static partial Regex RecordEnd();
}
