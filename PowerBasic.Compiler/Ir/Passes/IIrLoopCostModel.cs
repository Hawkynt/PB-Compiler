namespace PowerBasic.Compiler.Ir.Passes;

/// <summary>Target-locality profitability queries for loop transformations.</summary>
public interface IIrLoopCostModel {
  /// <summary>Relative cost of advancing one memory access by the given unsigned byte stride.</summary>
  ulong LoopAccessCost(ulong stride, int accessBytes, int vectorBytes);
}
