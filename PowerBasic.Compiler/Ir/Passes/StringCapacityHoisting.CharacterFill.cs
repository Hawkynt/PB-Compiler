using PowerBasic.Compiler.Ir.Analysis;

namespace PowerBasic.Compiler.Ir.Passes;

public static partial class StringCapacityHoisting {

  private const string _CHR = "rt_str_chr";
  private const string _FREE = "rt_str_free";
  private const string _FILL = "rt_str_string";

  /// <summary>
  /// O0073: an empty accumulator plus an invariant CHR$ repeated a known number of times
  /// is STRING$(count, code). The existing capacity-hoisting proof supplies the loop topology.
  /// </summary>
  private static bool TryFillCharacters(IrModule module, IrBasicBlock header) {
    if (MatchCounted(header) is not { } loop || loop.Trips > short.MaxValue
        || loop.Region.Any(block => block.IsSourceEmptyLoopHeader
          || header.Parent!.AddressTakenBlocks().Contains(block)))
      return false;

    var calls = loop.Region.SelectMany(block => block.Instructions).OfType<IrCall>().ToList();
    if (calls.Count != 4 || calls.FirstOrDefault(call => call.Callee is IrFunction { Name: _CONCAT }) is not { } concat
        || concat.ArgCount != 2 || concat.Parent is not { } body
        || ReferenceEquals(body, header)
        || concat.GetOperand(1) is not IrCall { Callee: IrFunction { Name: _DUP }, ArgCount: 1 } borrow
        || concat.GetOperand(2) is not IrCall { Callee: IrFunction { Name: _CHR }, ArgCount: 1 } character
        || calls.FirstOrDefault(call => call.Callee is IrFunction { Name: _FREE }) is not { ArgCount: 1 } release
        || borrow.GetOperand(1) is not IrPhi text || !ReferenceEquals(text.Parent, header)
        || !ReferenceEquals(release.GetOperand(1), text)
        || text.IncomingFrom(loop.Preheader) is not IrNullPtr
        || !ReferenceEquals(text.IncomingFrom(loop.Latch), concat)
        || !OnlyOwnedReaders(loop, text, borrow, character, concat, release))
      return false;

    var code = character.GetOperand(1);
    if (!Equals(code.Type, IrType.I32) || !IsLoopInvariant(code, loop.Region)
        || !body.Instructions.OfType<IrCall>().SequenceEqual([borrow, character, concat, release]))
      return false;

    foreach (var instruction in loop.Region.SelectMany(block => block.Instructions))
      if (instruction is not IrCall && !IrEffects.ForInstruction(instruction).CanDiscard)
        return false;

    var fill = Declare(module, _FILL, IrType.Ptr, IrType.I32, IrType.I32);
    var built = loop.Preheader.InsertBefore(new IrCall(IrType.Ptr, fill,
      [IrBuilder.ConstI32((int)loop.Trips), code]), loop.Preheader.Terminator!);
    for (var i = 0; i < text.IncomingBlocks.Count; ++i)
      if (ReferenceEquals(text.IncomingBlocks[i], loop.Preheader))
        text.SetOperand(i, built);
    concat.ReplaceAllUsesWith(text);
    release.EraseFromParent();
    concat.EraseFromParent();
    character.EraseFromParent();
    borrow.EraseFromParent();
    return true;
  }

  private static bool OnlyOwnedReaders(CountedLoop loop, IrPhi text, IrCall borrow,
      IrCall character, IrCall concat, IrCall release)
    => borrow.Users.Count == 1 && ReferenceEquals(borrow.Users[0], concat)
       && character.Users.Count == 1 && ReferenceEquals(character.Users[0], concat)
       && concat.Users.Count == 1 && ReferenceEquals(concat.Users[0], text)
       && text.Users.Where(user => user.Parent is { } block && loop.Region.Contains(block))
         .All(user => ReferenceEquals(user, borrow) || ReferenceEquals(user, release));
}
