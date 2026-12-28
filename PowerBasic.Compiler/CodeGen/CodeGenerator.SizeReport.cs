using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

/// <summary>
/// What a program too large for its segment consists of (#913), and the stack it must leave (#947).
/// </summary>
public sealed partial class CodeGenerator {

  /// <summary>The stack probe reports an overflow this many bytes above the end of the program's data.</summary>
  private const int _STACK_PROBE_MARGIN = 256;

  /// <summary>
  /// The least stack a program is built with, below the probe's margin: what the runtime's own calls and
  /// a DOS interrupt push. Every program runs them, also one whose own frames are empty.
  /// </summary>
  private const int _MINIMUM_STACK = 512;

  /// <summary>Bytes the DATA pool and the other tables of the IR back end take in the data area.</summary>
  private int _backendDataPoolBytes;

  /// <summary>One kind of source text that fills the segment: its bytes, how to name it, and where its largest part stands.</summary>
  private readonly record struct SizeShare(int Bytes, string Description, SourcePosition Position);

  /// <summary>
  /// Whether the segment leaves <see cref="_MINIMUM_STACK"/> bytes of stack behind the program: one that
  /// only just fits would push its return addresses over its own data.
  /// </summary>
  private bool LeavesAStack(string container, int residentEnd) {
    var left = Math.Max(0xFFFE - residentEnd, 0);
    const int needed = _STACK_PROBE_MARGIN + _MINIMUM_STACK;
    if (left >= needed)
      return true;
    var (position, shares) = this.DescribeSize();
    this.Errors.Add(new(position, $"{container}: the program takes {residentEnd} of the 65536 bytes of its segment and leaves {left} for the stack; "
      + $"it needs at least {needed}" + shares));
    return false;
  }

  /// <summary>
  /// The source's shares of a finished image, largest first, and the position of the largest one's
  /// largest part: the module body, the procedures, the string literals, DATA and the variables. The
  /// runtime is not among them, for no source line changes it.
  /// </summary>
  private (SourcePosition Position, string Text) DescribeSize() {
    var shares = new List<SizeShare>();

    // A body reaches to the next procedure, the module body or the runtime, code or data, whichever
    // comes first. An end label of its own would be more exact, but a bound label is a barrier to the
    // assembler's passes, and a report must not change the image it reports on.
    var starts = this._procLabels.Values.Append(this._userMain).Concat(this._asm.RuntimeLabels())
      .Where(label => label is { IsBound: true, IsConstant: false })
      .Select(label => label!.Position)
      .Distinct()
      .Order()
      .ToList();
    int BytesFrom(Label? label) {
      if (label is not { IsBound: true })
        return 0;
      var next = starts.BinarySearch(label.Position) + 1;
      return next > 0 && next < starts.Count ? starts[next] - label.Position : 0;
    }

    var procedures = this._procLabels
      .Where(pair => pair.Key is { IsExternal: false, CodeSegment: 0 })
      .Select(pair => (Procedure: pair.Key, Bytes: BytesFrom(pair.Value)))
      .Where(entry => entry.Bytes > 0)
      .OrderByDescending(entry => entry.Bytes)
      .ToList();
    if (procedures is [var largest, ..])
      shares.Add(new(procedures.Sum(entry => entry.Bytes),
        procedures.Count == 1 ? $"procedure '{largest.Procedure.Name}'" : $"{procedures.Count} procedures (the largest, '{largest.Procedure.Name}', {largest.Bytes})",
        largest.Procedure.Position));

    if (BytesFrom(this._userMain) is > 0 and var body)
      shares.Add(new(body, "the module body", model.MainBody.FirstOrDefault()?.Position ?? default));

    if (this._stringLiterals.Keys.MaxBy(text => text.Length) is { Length: > 0 } longest) {
      var bytes = this._stringLiterals.Keys.Sum(text => text.Length);
      shares.Add(new(bytes, this._stringLiterals.Count == 1 ? "a string literal" : $"{this._stringLiterals.Count} string literals (the longest {longest.Length})",
        this.PositionOfLiteral(longest)));
    }

    if (this._backendDataPoolBytes > 0)
      shares.Add(new(this._backendDataPoolBytes, "DATA and tables",
        model.MainBody.OfType<DataStmt>().FirstOrDefault()?.Position ?? default));

    if (this._variableSlots.Keys.MaxBy(symbol => symbol.Type.Size) is { } variable)
      shares.Add(new(this._variableSlots.Keys.Sum(symbol => Math.Max(symbol.Type.Size, 1)),
        $"variables (the largest, {variable.Name}, {variable.Type.Size})", this.PositionOfDeclaration(variable.Name)));

    var named = shares.OrderByDescending(share => share.Bytes).Take(3).ToList();
    if (named.Count == 0)
      return (default, "");
    var text = "; largest: " + string.Join(", ", named.Select(share => $"{share.Description} {share.Bytes} bytes"));
    if (named[0].Description.Contains("procedure", StringComparison.Ordinal)
        && !this.HasCodeSegments && model.Dialect.IsPbAtLeast(Dialect.Pb30))
      text += "; $SEGMENT before a procedure starts a further code segment";
    return (named[0].Position, text);
  }

  private IEnumerable<object> SourceNodes()
    => AstWalker.DescendantNodes(model.MainBody)
      .Concat(model.ProcedureList.Where(procedure => procedure.Body is not null).SelectMany(procedure => AstWalker.DescendantNodes(procedure.Body!)));

  private SourcePosition PositionOfDeclaration(string name)
    => this.SourceNodes().OfType<DimStmt>().SelectMany(statement => statement.Variables)
      .Where(declaration => declaration.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
      .OrderByDescending(declaration => declaration.ArrayBounds is { Count: > 0 })     // DIM a(1 TO 9), not SHARED a()
      .ThenBy(declaration => declaration.Position.Line)
      .FirstOrDefault()?.Position ?? default;

  private SourcePosition PositionOfLiteral(string text) {
    var literals = this.SourceNodes().OfType<StringLiteralExpr>().ToList();
    // the optimizer may have joined or cut the literal: then the longest one written stands for it
    return (literals.Find(literal => literal.Value == text) ?? literals.MaxBy(literal => literal.Value.Length))?.Position ?? default;
  }
}
