namespace PowerBasic.Compiler.Ir.Profiling;

/// <summary>Insert original-site probes before the DOS middle end, using its normal IR and calling convention.</summary>
internal static class IrDosInstrumentation {
  public static byte[] Insert(IrModule module) {
    var sites = IrProfileSites.Capture(module);
    var keys = new List<object>();
    var offset = new IrArgument(IrType.I16, 0, "offset");
    var helper = new IrFunction(".profile.increment", IrType.Void, [offset]) { NoInline = true };
    IrCall Probe(object key) {
      var index = keys.Count;
      keys.Add(key);
      var displacement = checked(IrNativeProfile.HeaderSize + 8 * index);
      if (displacement > ushort.MaxValue - 7)
        throw new InvalidDataException("DOS profile counter vector exceeds one segment");
      return new(IrType.Void, helper, [IrBuilder.ConstInt(IrType.I16, displacement)]);
    }

    foreach (var function in module.Functions.Where(function => !function.IsDeclaration).ToArray())
      foreach (var block in function.Blocks.ToArray()) {
        var calls = block.Instructions.OfType<IrCall>().ToArray();
        if (sites.Block(block) is { } entry) {
          var anchor = block.Instructions.FirstOrDefault(instruction => instruction is not (IrPhi or IrAlloca));
          if (anchor is not null)
            block.InsertBefore(Probe(entry), anchor);
        }
        foreach (var call in calls)
          if (sites.Call(call) is { } key)
            block.InsertBefore(Probe(key), call);
        InstrumentEdges(function, block, sites, Probe);
      }
    var snapshot = IrNativeProfile.CreateSnapshot(keys);
    if (snapshot.Length > ushort.MaxValue)
      throw new InvalidDataException("DOS profile snapshot exceeds one segment");
    var data = module.AddGlobal(new IrGlobalVariable("rt_profile_data", IrType.I8) {
      Count = snapshot.Length,
    });
    module.AddFunction(helper);
    DefineIncrement(helper, offset, data);
    return snapshot;
  }

  private static void InstrumentEdges(IrFunction function, IrBasicBlock block, IrProfileSites sites,
      Func<object, IrCall> probe) {
    if (block.Terminator is IrBr branch) {
      if (sites.Edge(block, branch.Target) is { } key)
        block.InsertBefore(probe(key), branch);
      return;
    }
    if (block.Terminator is not (IrCondBr or IrSwitch))
      return;
    var edges = new Dictionary<IrBasicBlock, IrBasicBlock>(ReferenceEqualityComparer.Instance);
    foreach (var target in block.Successors.Distinct().ToArray()) {
      if (sites.Edge(block, target) is not { } key)
        continue;
      var stub = function.CreateBlock($".profile.edge.{block.ProfileId}.{target.ProfileId}");
      stub.Append(probe(key));
      stub.Append(new IrBr(target));
      edges.Add(target, stub);
      foreach (var phi in target.Phis)
        phi.RenameIncomingBlock(block, stub);
    }
    IrBasicBlock Target(IrBasicBlock original) => edges.GetValueOrDefault(original, original);
    switch (block.Terminator) {
      case IrCondBr conditional:
        conditional.IfTrue = Target(conditional.IfTrue);
        conditional.IfFalse = Target(conditional.IfFalse);
        break;
      case IrSwitch original:
        var rewritten = new IrSwitch(original.Condition, Target(original.DefaultTarget));
        foreach (var (value, target) in original.Cases)
          rewritten.AddCase(value, Target(target));
        original.EraseFromParent();
        block.Append(rewritten);
        break;
    }
  }

  private static void DefineIncrement(IrFunction function, IrArgument offset, IrGlobalVariable data) {
    var entry = function.CreateBlock("entry");
    var done = function.CreateBlock("done");
    done.Append(new IrRet());
    var builder = new IrBuilder(entry);
    var address = builder.Gep(data, offset);
    for (var i = 0; i < 4; ++i) {
      var word = builder.Gep(address, IrBuilder.ConstInt(IrType.I16, i * 2));
      var old = builder.Load(IrType.I16, word);
      var next = builder.Add(old, IrBuilder.ConstInt(IrType.I16, 1));
      builder.Store(next, word);
      var carry = function.CreateBlock($"carry.{i}");
      builder.CondBr(builder.Cmp(IrCmpPred.Eq, next, IrBuilder.ConstInt(IrType.I16, 0)), carry, done);
      builder.Position(carry);
    }
    // All four words wrapped: restore the saturated value.
    for (var i = 0; i < 4; ++i)
      builder.Store(IrBuilder.ConstInt(IrType.I16, -1), builder.Gep(address, IrBuilder.ConstInt(IrType.I16, i * 2)));
    builder.Br(done);
  }
}
