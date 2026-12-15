using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>O0372 structural shutdown placement at the x86-16 selection boundary.</summary>
internal static class ShutdownCodeIsolation {

  /// <summary>
  /// Stable-partitions reachable terminal blocks after normal code. A terminal block cannot
  /// dominate any other reachable block, so moving it later preserves SSA selection order.
  /// The entry, unknown control flow and ordinary procedure returns are not shutdown evidence.
  /// </summary>
  internal static IReadOnlyList<IrBasicBlock> Order(IrFunction function, IReadOnlyList<IrBasicBlock> reversePostorder) {
    if (function.HasErrorHandler || function.HasInlineAsm || function.AddressTakenBlocks().Count != 0
        || reversePostorder.Count < 2)
      return reversePostorder;

    var isMain = function.Name == "main";
    var normal = new List<IrBasicBlock>(reversePostorder.Count) { reversePostorder[0] };
    var shutdown = new List<IrBasicBlock>();
    foreach (var block in reversePostorder.Skip(1))
      if (IsShutdown(block, isMain))
        shutdown.Add(block);
      else
        normal.Add(block);

    if (shutdown.Count == 0)
      return reversePostorder;
    normal.AddRange(shutdown);
    return normal;
  }

  private static bool IsShutdown(IrBasicBlock block, bool isMain)
    => block.Terminator is IrRet && isMain
       || block.Instructions is [.., IrCall { Callee: IrFunction { Name: "rt_end", IsDeclaration: true } }, IrUnreachable];
}
