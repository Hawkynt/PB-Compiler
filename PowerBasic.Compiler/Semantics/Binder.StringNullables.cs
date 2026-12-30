using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Semantics;

/// <summary>
/// pb36 <c>STRING?</c> (#1028). A TYPE holds no dynamic string - its handle would need an owner that
/// frees and copies it - so the value and the presence flag of a <c>STRING?</c> variable are two
/// ordinary variables beside it, <c>$val.name</c> and <c>$has.name</c>, and every use of the nullable is
/// written over to them. Its strings are then assigned, copied and released like any other.
/// </summary>
public sealed partial class Binder {

  /// <summary>
  /// The variable behind <c>s.Value</c> or <c>s.HasValue</c> of a <c>STRING?</c>, or null when the
  /// expression is neither. The parts come into being beside the nullable, in its storage class.
  /// </summary>
  private NameExpr? StringNullablePart(Expression? expression, Scope scope) {
    if (expression is not MemberExpr { Target: NameExpr { Suffix: TypeSuffix.None } owner, Suffix: TypeSuffix.None } member
        || this.LookupVariable(VariableKey(owner.Name, TypeSuffix.None), scope) is not { } symbol
        || !this._model.IsStringNullable(symbol.Type))
      return null;
    var isFlag = member.Member.Equals("HasValue", StringComparison.OrdinalIgnoreCase);
    if (!isFlag && !member.Member.Equals("Value", StringComparison.OrdinalIgnoreCase))
      return null;
    if (symbol.Storage == VariableStorage.Parameter)
      this.Error(member.Position, $"{owner.Name} AS STRING? cannot be a parameter: pass its .Value and .HasValue");

    var name = SemanticModel.StringNullablePartName(symbol.Name, isFlag);
    var key = VariableKey(name, TypeSuffix.None);
    var variables = symbol.Storage == VariableStorage.Global || scope.Proc is null ? this._model.ModuleVariables : scope.Proc.Variables;
    if (!variables.TryGetValue(key, out var part))
      variables[key] = part = new(name, isFlag ? PbType.Integer : PbType.String, symbol.Storage);
    part.IsShared |= symbol.Storage == VariableStorage.Global && scope.Proc is not null;
    return new(member.Position, name, TypeSuffix.None);
  }

  /// <summary><c>t = s</c> between two <c>STRING?</c> variables: both parts are copied, the string as a string.</summary>
  private static GroupStmt CopyStringNullable(AssignStmt a) {
    AssignStmt Part(string member) => new(a.Position,
      new MemberExpr(a.Position, a.Target, member, TypeSuffix.None), new MemberExpr(a.Position, a.Value, member, TypeSuffix.None));
    return new(a.Position, [Part("Value"), Part("HasValue")]);
  }

  /// <summary>
  /// An intrinsic reads the value of a <c>STRING?</c> argument, as an operator does: error 5 when it is
  /// empty. Null when no argument is one.
  /// </summary>
  private PbType? TryBindStringNullableArguments(CallOrIndexExpr call, Scope scope) {
    bool IsOne(Expression e) => e is NameExpr { Suffix: TypeSuffix.None } n
      && this._model.IsStringNullable(this.LookupVariable(VariableKey(n.Name, TypeSuffix.None), scope)?.Type);
    if (!call.Arguments.Any(IsOne))
      return null;
    var unwrapped = call with { Arguments = [.. call.Arguments.Select(a => IsOne(a) ? this.CheckedNullableValue(a, scope) : a)] };
    var type = this.BindExpression(unwrapped, scope);
    this._model.Desugared[call] = unwrapped;
    return type;
  }
}
