using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.Semantics;

public sealed partial class Binder {
  private readonly Dictionary<CallOrIndexExpr, CallOrIndexExpr> _sequenceCalls = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<Expression> _deferredSequenceCounts = new(ReferenceEqualityComparer.Instance);
  private readonly HashSet<string> _sequenceTypes = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<(string Source, string Operation, string? Callback), string> _sequenceShapes = [];
  private int _sequenceCounter;

  private bool IsSequenceOperator(CallOrIndexExpr call, Scope scope)
    => call.Suffix == TypeSuffix.None
      && !this._model.Procedures.ContainsKey(call.Name)
      && !this._genericProcs.ContainsKey(call.Name)
      && !this._generatorNames.Contains(call.Name)
      && (scope.Proc == null || !this._nestedProcs.TryGetValue(scope.Proc, out var nested) || !nested.ContainsKey(call.Name))
      && this.ResolveVariable(call.Name, call.Suffix, scope, create: false) == null
      && this.LookupArrayVariable(call.Name, call.Suffix, scope) == null;

  private (Expression Value, UdtType Type)? GetSequenceSource(Expression expression, Scope scope, bool planning = false) {
    if (expression is CallOrIndexExpr call) {
      var prepared = this.PrepareSequence(call, scope, planning) ?? call;
      if (this._generatorNames.Contains(prepared.Name) && this._model.Udts.TryGetValue(prepared.Name, out var type)) {
        if (prepared.Arguments.Count != this._generatorParams[prepared.Name].Count) {
          this.Error(call.Position, $"generator {call.Name} has an incorrect argument count");
          return null;
        }
        return (prepared, type);
      }
    }
    if (expression is NameExpr name
        && (planning
          ? this.ResolveVariable(name.Name, name.Suffix, scope, create: false) is { IsShared: true } shared ? shared.Type : null
          : this.BindExpression(name, scope)) is UdtType enumerator
        && this._generatorNames.Contains(enumerator.Name))
      return (name, enumerator);
    this.Error(expression.Position, "sequence operator needs a generator or enumerator source");
    return null;
  }

  private static PbType SequenceElement(UdtType type) => type.FindField(GeneratedPrefix + "Current")!.Type;

  private ProcedureSymbol? SequenceCallback(Expression expression, string operation, int arity) {
    if (expression is NameExpr name && this._model.Overloads.TryGetValue(name.Name, out var candidates)
        && candidates.Count == 1 && candidates[0] is { IsFunction: true, HasSretParam: false } proc
        && proc.VisibleParameterCount == arity && proc.Parameters.All(p => p.ByVal)
        && proc.ReturnType is ScalarType or StringType
        && proc.Parameters.All(p => p.Type is ScalarType or StringType))
      return proc;
    this.Error(expression.Position, $"{operation} needs a non-overloaded FUNCTION with {arity} BYVAL parameter(s)");
    return null;
  }

  private CallOrIndexExpr? PrepareSequence(CallOrIndexExpr call, Scope scope, bool planning = false) {
    if (this._sequenceCalls.TryGetValue(call, out var existing))
      return existing;
    var operation = call.Name.ToUpperInvariant();
    if (operation is not ("MAP" or "FILTER" or "TAKE") || !this.IsSequenceOperator(call, scope))
      return null;
    if (!this.Require(LanguageFeature.LazySequenceOperators, call.Position))
      return null;
    if (call.Arguments.Count != 2) {
      this.Error(call.Position, $"{operation} expects two arguments");
      return null;
    }
    if (this.GetSequenceSource(call.Arguments[0], scope, planning) is not { } source)
      return null;
    var element = SequenceElement(source.Type);
    if (element is not (ScalarType or StringType)) {
      this.Error(call.Position, $"{operation} needs a scalar or STRING element type");
      return null;
    }
    ProcedureSymbol? callback = null;
    if (operation == "TAKE") {
      var count = call.Arguments[1];
      // During generator layout the captured locals are not bound yet.
      if (planning)
        this._deferredSequenceCounts.Add(count);
      else if (!this.ValidateSequenceCount(count, scope))
        return null;
    } else {
      callback = this.SequenceCallback(call.Arguments[1], operation, 1);
      if (callback == null)
        return null;
      if (!Equals(callback.Parameters[0].Type, element) || operation == "FILTER" && callback.ReturnType is not ScalarType) {
        this.Error(call.Position, $"{operation} callback must accept the element type and FILTER must return a numeric value");
        return null;
      }
    }
    var resultType = operation == "MAP" ? callback!.ReturnType! : element;
    var shape = (source.Type.Name, operation, callback?.Name);
    if (!this._sequenceShapes.TryGetValue(shape, out var name))
      this._sequenceShapes[shape] = name = this.DefineSequenceType(call.Position, source.Type, resultType, operation, callback);
    Expression[] arguments = operation == "TAKE" ? [source.Value, call.Arguments[1]] : [source.Value];
    return this._sequenceCalls[call] = new CallOrIndexExpr(call.Position, name, TypeSuffix.None, arguments);
  }

  private bool ValidateSequenceCount(Expression count, Scope scope) {
    if (this.BindExpression(count, scope) is ScalarType { IsIntegral: true, ByteSize: <= 4 }
        || this._folder.TryFold(count)?.Integer is >= int.MinValue and <= int.MaxValue)
      return true;
    this.Error(count.Position, "TAKE needs an integral LONG count");
    return false;
  }

  // Every adapter is a normal enumerator UDT. The source lives inline, not on the heap,
  // and a successful MoveNext makes exactly one result visible to the consumer.
  private string DefineSequenceType(SourcePosition pos, UdtType source, PbType element, string operation, ProcedureSymbol? callback) {
    var name = GeneratedPrefix + "seq" + ++this._sequenceCounter;
    var intType = new TypeName(pos, BuiltinType.Integer);
    var longType = new TypeName(pos, BuiltinType.Long);
    var elementType = this.TypeNameOf(element, pos)!;
    var fields = new List<TypeField> {
      new(pos, GeneratedPrefix + "state", intType, null),
      new(pos, GeneratedPrefix + "source", this.TypeNameOf(source, pos)!, null),
      new(pos, GeneratedPrefix + "Current", elementType, null),
    };
    var parameters = new List<string> { "source" };
    if (operation == "TAKE") {
      fields.Add(new(pos, GeneratedPrefix + "limit", longType, null));
      fields.Add(new(pos, GeneratedPrefix + "remaining", longType, null));
      parameters.Add("limit");
    }
    var members = new TypeMember[] {
      new(pos, TypeMemberKind.PropertyGet, "Current", TypeSuffix.None, [], elementType, [], IsAuto: true),
      new(pos, TypeMemberKind.Function, "MoveNext", TypeSuffix.None, [], intType,
        BuildSequenceMoveNext(pos, operation, callback)),
      new(pos, TypeMemberKind.Sub, "Reset", TypeSuffix.None, [], null, [
        new MemberCallStmt(pos, ThisField(pos, GeneratedPrefix + "source"), "Reset", []),
        new AssignStmt(pos, ThisField(pos, GeneratedPrefix + "state"), new IntegerLiteralExpr(pos, 0, TypeSuffix.None)),
      ]),
    };
    var decl = new TypeDecl(pos, name, fields) { Members = members };
    this.DefineUdt(name, fields, false, pos);
    var first = this._model.ProcedureList.Count;
    this.DefineTypeMembers(decl, PropertyBackingFields(decl).ToDictionary(b => b.Prop, b => b, StringComparer.OrdinalIgnoreCase));
    foreach (var proc in this._model.ProcedureList.Skip(first))
      this.QueueSequenceProcedure(proc);
    this._generatorNames.Add(name);
    this._generatorParams[name] = parameters;
    this._sequenceTypes.Add(name);
    return name;
  }

  private void QueueSequenceProcedure(ProcedureSymbol proc) {
    this._genericInstanceProcs.Add(proc);
    this._genericBindQueue.Enqueue(proc);
  }

  private static IReadOnlyList<Statement> BuildSequenceMoveNext(SourcePosition pos, string operation, ProcedureSymbol? callback) {
    Expression Int(long value) => new IntegerLiteralExpr(pos, value, TypeSuffix.None);
    Expression Field(string field) => ThisField(pos, GeneratedPrefix + field);
    Expression Member(string member) => new MemberExpr(pos, Field("source"), member, TypeSuffix.None);
    Expression Result() => new NameExpr(pos, "MoveNext", TypeSuffix.None);
    Statement Store(Expression target, Expression value) => new AssignStmt(pos, target, value);
    Statement If(Expression condition, params Statement[] body) => new IfStmt(pos, condition, body, [], null);
    Expression Compare(BinaryOp op, Expression left, long right) => new BinaryExpr(pos, op, left, Int(right));
    var body = new List<Statement> {
      Store(Result(), Int(0)),
      If(Compare(BinaryOp.Less, Field("state"), 0), new ExitStmt(pos, ExitKind.Function)),
    };
    if (operation == "TAKE") {
      body.Add(If(Compare(BinaryOp.Equal, Field("state"), 0),
        Store(Field("remaining"), Field("limit")), Store(Field("state"), Int(1))));
      body.Add(If(Compare(BinaryOp.LessEqual, Field("remaining"), 0),
        new ExitStmt(pos, ExitKind.Function)));
    }
    Expression Apply() => new CallOrIndexExpr(pos, callback!.Name, TypeSuffix.None, [Member("Current")]);
    var accepted = new List<Statement> {
      Store(Field("Current"), operation == "MAP" ? Apply() : Member("Current")),
    };
    if (operation == "TAKE")
      accepted.Add(Store(Field("remaining"), new BinaryExpr(pos, BinaryOp.Subtract, Field("remaining"), Int(1))));
    accepted.Add(Store(Result(), Int(-1)));
    accepted.Add(new ExitStmt(pos, ExitKind.Function));
    IReadOnlyList<Statement> loop = operation == "FILTER"
      ? [If(Apply(), [.. accepted])]
      : accepted;
    body.Add(new DoLoopStmt(pos, LoopTestKind.While, Member("MoveNext"), LoopTestKind.None, null, loop));
    body.Add(Store(Field("state"), Int(-1)));
    return body;
  }

  private bool TryBindSequenceAssignment(AssignStmt assignment, CallOrIndexExpr call, Scope scope) {
    var prepared = this.PrepareSequence(call, scope) ?? call;
    if (!this._sequenceTypes.Contains(prepared.Name))
      return false;
    var targetType = this.BindAssignTarget(assignment.Target, scope);
    if (!Equals(targetType, this._model.Udts[prepared.Name])) {
      this.Error(assignment.Position, "sequence construction requires its inferred enumerator TYPE");
      return true;
    }
    var writes = new List<Statement>();
    this.BuildSequenceConstruction(assignment.Target, prepared, writes);
    var group = new GroupStmt(assignment.Position, writes);
    this.BindStatement(group, scope);
    this._model.DesugaredStatements[assignment] = group;
    return true;
  }

  // A nested generator construction writes directly into the adapter's source field.
  // No generator is resumed and each constructor argument is stored exactly once.
  private void BuildSequenceConstruction(Expression target, CallOrIndexExpr call, List<Statement> writes) {
    var pos = call.Position;
    Expression Field(string name) => new MemberExpr(pos, target, GeneratedPrefix + name, TypeSuffix.None);
    writes.Add(new AssignStmt(pos, Field("state"), new IntegerLiteralExpr(pos, 0, TypeSuffix.None)));
    var names = this._generatorParams[call.Name];
    for (var i = 0; i < names.Count && i < call.Arguments.Count; ++i) {
      var field = Field(names[i]);
      var argument = call.Arguments[i];
      if (argument is CallOrIndexExpr inner && this._generatorNames.Contains(inner.Name)
          && this._model.Udts[call.Name].FindField(GeneratedPrefix + names[i])?.Type is UdtType)
        this.BuildSequenceConstruction(field, inner, writes);
      else
        writes.Add(new AssignStmt(pos, field, argument));
    }
  }

  private PbType? TryBindReduce(CallOrIndexExpr call, Scope scope) {
    if (!call.Name.Equals("REDUCE", StringComparison.OrdinalIgnoreCase) || !this.IsSequenceOperator(call, scope))
      return null;
    if (!this.Require(LanguageFeature.LazySequenceOperators, call.Position))
      return PbType.Integer;
    if (this._model.Desugared.TryGetValue(call, out var existing))
      return this.BindExpression(existing, scope);
    if (call.Arguments.Count != 3)
      return this.ErrorType(call.Position, "REDUCE expects source, FUNCTION and seed");
    if (this.GetSequenceSource(call.Arguments[0], scope) is not { } source
        || this.SequenceCallback(call.Arguments[1], "REDUCE", 2) is not { } callback)
      return PbType.Integer;
    var accumulator = callback.ReturnType!;
    this.CheckAssignable(accumulator, this.BindExpression(call.Arguments[2], scope), call.Arguments[2].Position);
    if (!Equals(callback.Parameters[0].Type, accumulator) || !Equals(callback.Parameters[1].Type, SequenceElement(source.Type)))
      return this.ErrorType(call.Position, "REDUCE callback must accept accumulator and element types and return the accumulator type");
    var pos = call.Position;
    var parameters = new List<Parameter>();
    var arguments = new List<Expression>();
    var captured = this.CaptureSequenceArguments(source.Value, source.Type, parameters, arguments);
    var seed = this.CaptureSequenceArgument(call.Arguments[2], accumulator, parameters, arguments);
    var name = GeneratedPrefix + "reduce" + ++this._sequenceCounter;
    var iterator = new NameExpr(pos, GeneratedPrefix + "iterator", TypeSuffix.None);
    var result = new NameExpr(pos, name, TypeSuffix.None);
    var declaration = new DimStmt(pos, StorageClass.Dim, false,
      [new VariableDecl(pos, iterator.Name, TypeSuffix.None, null, this.TypeNameOf(source.Type, pos))]);
    var update = new CallOrIndexExpr(pos, callback.Name, TypeSuffix.None,
      [result, new MemberExpr(pos, iterator, "Current", TypeSuffix.None)]);
    var body = new Statement[] {
      declaration, new AssignStmt(pos, iterator, captured), new AssignStmt(pos, result, seed),
      new DoLoopStmt(pos, LoopTestKind.While, new MemberExpr(pos, iterator, "MoveNext", TypeSuffix.None),
        LoopTestKind.None, null, [new AssignStmt(pos, result, update)]),
    };
    var proc = this.DefineProcedure(name, true, TypeSuffix.None, this.TypeNameOf(accumulator, pos),
      parameters, false, body, pos);
    this.QueueSequenceProcedure(proc);
    var lowered = new CallOrIndexExpr(pos, name, TypeSuffix.None, arguments);
    this._model.Desugared[call] = lowered;
    return this.BindExpression(lowered, scope);
  }

  // REDUCE is a scalar expression, so its synthesized worker receives the leaf
  // constructor arguments as ordinary parameters and owns its iterator locally.
  private Expression CaptureSequenceArguments(Expression source, UdtType type, List<Parameter> parameters, List<Expression> arguments) {
    if (source is not CallOrIndexExpr call || !this._generatorNames.Contains(call.Name))
      return this.CaptureSequenceArgument(source, type, parameters, arguments);
    var captured = new List<Expression>();
    var names = this._generatorParams[call.Name];
    for (var i = 0; i < names.Count; ++i) {
      var fieldType = type.FindField(GeneratedPrefix + names[i])!.Type;
      captured.Add(fieldType is UdtType nested
        ? this.CaptureSequenceArguments(call.Arguments[i], nested, parameters, arguments)
        : this.CaptureSequenceArgument(call.Arguments[i], fieldType, parameters, arguments));
    }
    return call with { Arguments = captured };
  }

  private Expression CaptureSequenceArgument(Expression argument, PbType type, List<Parameter> parameters, List<Expression> arguments) {
    var name = GeneratedPrefix + "arg" + parameters.Count;
    parameters.Add(new Parameter(argument.Position, name, TypeSuffix.None, this.TypeNameOf(type, argument.Position),
      ByVal: type is not UdtType, Seg: false, IsArray: false));
    arguments.Add(argument);
    return new NameExpr(argument.Position, name, TypeSuffix.None);
  }
}
