namespace PowerBasic.Compiler.Ir.Analysis;

/// <summary>O0104: static CFG edge estimates, not measured execution counts.</summary>
public static class IrBranchProbabilities {

  /// <summary>Infers a normalized probability for each distinct outgoing edge, without changing the CFG.</summary>
  public static IReadOnlyDictionary<(IrBasicBlock Source, IrBasicBlock Target), double> Infer(IrFunction function) {
    ArgumentNullException.ThrowIfNull(function);
    var loops = new IrAnalysisManager(function).Get(IrAnalyses.Loops);
    var probabilities = new Dictionary<(IrBasicBlock, IrBasicBlock), double>();
    foreach (var block in function.Blocks) {
      var successors = block.Successors.Distinct().ToArray();
      if (block.Terminator is IrCondBr branch && successors.Length == 2) {
        var probability = TrueProbability(block, branch, loops);
        probabilities.Add((block, branch.IfTrue), probability);
        probabilities.Add((block, branch.IfFalse), 1 - probability);
      } else
        foreach (var successor in successors)
          probabilities.Add((block, successor), 1.0 / successors.Length);
    }
    return probabilities;
  }

  private static double TrueProbability(IrBasicBlock block, IrCondBr branch, IrLoopAnalysis loops) {
    var yes = branch.IfTrue;
    var no = branch.IfFalse;
    var yesStops = Stops(yes);
    var noStops = Stops(no);
    if (yesStops != noStops)
      return yesStops ? 0.01 : 0.99;

    // The innermost natural loop distinguishes continuation from exit regardless of label order
    // or the polarity of a comparison against a loop bound.
    if (loops.LoopFor(block) is { } loop) {
      var yesContinues = loop.Contains(yes);
      var noContinues = loop.Contains(no);
      if (yesContinues != noContinues)
        return yesContinues ? 0.9 : 0.1;
      if (ReferenceEquals(yes, loop.Header) != ReferenceEquals(no, loop.Header))
        return ReferenceEquals(yes, loop.Header) ? 0.9 : 0.1;
    }

    var yesReturns = yes.Terminator is IrRet;
    var noReturns = no.Terminator is IrRet;
    if (yesReturns != noReturns)
      return yesReturns ? 0.2 : 0.8;

    // Lowering gives structured IF arms and their continuation different label stems. When both
    // return, an arm returning before the continuation is still an early-exit hint, not a proof.
    if (yesReturns && noReturns) {
      if (IsIfArm(yes) && IsContinuation(no))
        return 0.2;
      if (IsIfArm(no) && IsContinuation(yes))
        return 0.8;
    }
    return 0.5;
  }

  private static bool Stops(IrBasicBlock block)
    => block.Terminator is IrUnreachable
       || block.Instructions.Any(instruction => instruction is IrCall {
         Callee: IrFunction { Name: "rt_error" or "rt_end" }
       });

  private static bool IsIfArm(IrBasicBlock block)
    => block.Label.StartsWith("if.then", StringComparison.Ordinal);

  private static bool IsContinuation(IrBasicBlock block)
    => block.Label.StartsWith("if.end", StringComparison.Ordinal)
       || block.Label.StartsWith("if.next", StringComparison.Ordinal);
}
