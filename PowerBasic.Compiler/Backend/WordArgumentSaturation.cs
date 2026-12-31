using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Gives a LONG that a DOS runtime routine takes in a word register the nearest value a word can hold, in the
/// procedures the optimizer leaves alone because they publish their statements (#965).
///
/// <para>
/// The selector hands over the low word of a LONG only where it can show that this is the whole value, and
/// refuses the program otherwise. Elsewhere the optimizer finds that proof: a FOR counter with constant bounds,
/// a <c>FREEFILE</c>. Without it <c>ASC(s$, n&amp;)</c> would build or not depending on whether the program says
/// <c>RESUME</c> somewhere else. The low word of a value that does not fit names another file or another
/// position; the nearest word does not, since no string and no file number reaches 32767.
/// </para>
/// </summary>
internal static class WordArgumentSaturation {

  /// <summary>Returns the number of arguments that got the conversion.</summary>
  public static int Run(IrModule module) {
    var converted = 0;
    foreach (var function in module.Functions.Where(function => !function.IsDeclaration && function.PublishesStatements))
      foreach (var block in function.Blocks)
        foreach (var call in block.Instructions.OfType<IrCall>().ToList())
          if (call.Callee is IrFunction { IsDeclaration: true } callee && RuntimeAbi.For(callee.Name) is { } routine)
            for (var index = 0; index < Math.Min(call.ArgCount, routine.Args.Length); ++index)
              if (routine.Args[index].Kind == RuntimeAbi.ArgKind.Word && call.Args.ElementAt(index) is var argument
                  && argument.Type is { IsInteger: true, Bits: 32 } && !InstructionSelector.IsWordSized(argument)) {
                // operand 0 is the callee
                call.SetOperand(index + 1, Saturate(block, call, argument));
                ++converted;
              }
    return converted;
  }

  private static IrValue Saturate(IrBasicBlock block, IrInstruction before, IrValue value) {
    T Emit<T>(T instruction) where T : IrInstruction => block.InsertBefore(instruction, before);
    IrConstantInt Wide(long constant) => new(IrType.I32, constant);
    IrConstantInt Word(long constant) => new(IrType.I16, constant);

    // both readings of a word are whole: -32768 to 65535
    var tooLow = Emit(new IrCmp(IrCmpPred.Slt, value, Wide(short.MinValue)));
    var tooHigh = Emit(new IrCmp(IrCmpPred.Sgt, value, Wide(ushort.MaxValue)));
    var word = Emit(new IrCast(IrCastOp.Trunc, value, IrType.I16));
    var raised = Emit(new IrSelect(tooLow, Word(short.MinValue), word));
    return Emit(new IrCast(IrCastOp.SExt, Emit(new IrSelect(tooHigh, Word(short.MaxValue), raised)), IrType.I32));
  }
}
