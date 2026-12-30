namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>
/// Procedure addresses as numbers, for a target whose code addresses do not fit a PB code pointer - what
/// <see cref="ComputedJumpOrdinals"/> does for labels.
///
/// <para>
/// A procedure value is the 32-bit <c>CODEPTR32</c> or the code half of a pb36 delegate. A program only
/// carries it around, compares it and calls through it, so each procedure whose far entry is taken gets an
/// ordinal, module-wide and starting at 1; 0 stays the null pointer. A call through a closure becomes a call
/// of a dispatcher, one per signature: a switch over the ordinals of the procedures with that signature.
/// Every such call is then a direct one, which the inliner and the interprocedural passes can see through.
/// </para>
/// <para>
/// A closure keeps its eight bytes: the ordinal in the first word, the address of the captured record in
/// the other three (<c>IrLowering.StoreFlatEnvironment</c>). A capturing procedure takes that address as
/// its last parameter.
/// </para>
/// </summary>
public static class ProcedureOrdinals {

  /// <summary>The name of the parameter a capturing procedure receives its captured record in.</summary>
  public const string EnvironmentParameter = "closure.env";

  /// <summary>The environment's two words lead the arguments of a closure call (<c>IrLowering.LowerClosureCall</c>).</summary>
  private const int EnvironmentArguments = 2;

  public static void Run(IrModule module) {
    var targets = new List<IrFunction>();
    var calls = new List<IrCall>();
    foreach (var function in module.Functions.Where(f => !f.IsDeclaration))
      foreach (var block in function.Blocks)
        foreach (var instruction in block.Instructions.ToList())
          if (instruction is IrCast { Op: IrCastOp.PtrToInt, Value: IrFarEntry entry } cast) {
            var ordinal = targets.IndexOf(entry.Target) + 1;
            if (ordinal == 0) {
              targets.Add(entry.Target);
              ordinal = targets.Count;
            }
            cast.ReplaceAllUsesWith(new IrConstantInt(cast.Type, ordinal));
            cast.DropOperandUses();
            block.Remove(cast);
          } else if (instruction is IrCall { Convention: IrCallConvention.BasicClosure } call)
            calls.Add(call);

    var dispatchers = new List<IrFunction>();
    foreach (var call in calls) {
      var arguments = call.Args.Skip(EnvironmentArguments).ToList();
      var dispatcher = dispatchers.Find(d => d.ReturnType.Equals(call.Type)
        && d.Parameters.Skip(1).Select(p => p.Type).SequenceEqual(arguments.Select(a => a.Type)));
      if (dispatcher is null)
        dispatchers.Add(dispatcher = Dispatcher(module, $"$dispatch{dispatchers.Count + 1}", call.Type,
          arguments.Select(a => a.Type).ToList(), targets));
      var direct = new IrCall(call.Type, dispatcher, [call.Callee, .. arguments]);
      call.Parent!.InsertBefore(direct, call);
      call.ReplaceAllUsesWith(direct);
      call.DropOperandUses();
      call.Parent.Remove(call);
    }
  }

  private static IrFunction Dispatcher(IrModule module, string name, IrType result, List<IrType> types, List<IrFunction> targets) {
    var function = module.AddFunction(new IrFunction(name, result,
      [new IrArgument(IrType.Ptr, 0, "closure"), .. types.Select((type, i) => new IrArgument(type, i + 1, $"arg{i}"))]));
    var closure = function.Parameters[0];
    var b = new IrBuilder(function.CreateBlock("entry"));
    var ordinal = b.ZExt(b.Load(IrType.U16, closure), IrType.I32);
    var fitting = targets.Where(target => Fits(target, result, types)).ToList();
    IrValue? environment = null;
    if (fitting.Any(TakesEnvironment)) {
      IrValue address = new IrConstantInt(IrType.U64, 0);
      for (var word = 1; word <= 3; ++word)
        address = b.Or(address, b.Shl(b.ZExt(b.Load(IrType.U16, b.Gep(closure, new IrConstantInt(IrType.I16, word), IrType.I16)), IrType.U64),
          new IrConstantInt(IrType.U64, 16 * (word - 1))));
      environment = b.Cast(IrCastOp.IntToPtr, address, IrType.Ptr);
    }

    var nowhere = function.CreateBlock("nowhere");
    nowhere.Append(new IrUnreachable());
    var dispatch = new IrSwitch(ordinal, nowhere);
    function.Entry.Append(dispatch);
    foreach (var target in fitting) {
      var block = function.CreateBlock("call." + target.Name);
      dispatch.AddCase(targets.IndexOf(target) + 1, block);
      var into = new IrBuilder(block);
      var arguments = function.Parameters.Skip(1).ToList<IrValue>();
      if (TakesEnvironment(target))
        arguments.Add(environment!);
      var value = into.Call(target.ReturnType, target, target.Convention, arguments);
      if (result.IsVoid)
        into.Ret();
      else
        into.Ret(value);
    }
    return function;
  }

  private static bool TakesEnvironment(IrFunction target) => target.Parameters is [.., { Name: EnvironmentParameter }];

  private static bool Fits(IrFunction target, IrType result, List<IrType> types)
    => target.Parameters.Count - (TakesEnvironment(target) ? 1 : 0) == types.Count
       && target.ReturnType.SameStorage(result)
       && types.Select((type, i) => type.SameStorage(target.Parameters[i].Type)).All(fits => fits);
}
