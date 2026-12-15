using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend.X86Native;

/// <summary>Linear scan of native integer SSA intervals within scratch-safe lowering regions.</summary>
internal static class FlatX86RegisterAllocator {

  // AX/CX/DX remain scratch, BP/SP remain the frame. The encoder has only legacy registers.
  private static readonly X86Reg[] _pool = [X86Reg.Bx, X86Reg.Si, X86Reg.Di];

  internal static IReadOnlyDictionary<IrInstruction, X86Reg> Allocate(IrFunction function, X86Machine machine,
      IReadOnlyDictionary<IrInstruction, (int Start, int End)> ranges) {
    var assigned = new Dictionary<IrInstruction, X86Reg>();
    if (function.HasErrorHandler)
      return assigned;

    var regions = Regions(function, machine);
    var active = new List<(int End, X86Reg Register)>();
    foreach (var (value, range) in ranges.OrderBy(pair => pair.Value.Start)) {
      if (!CanAllocate(value, machine, regions, range))
        continue;
      active.RemoveAll(interval => interval.End < range.Start);
      foreach (var register in _pool) {
        // With no REX byte prefix, register numbers 6 and 7 name DH and BH, not SIL and DIL.
        if (value.Type.Bits <= 8 && register != X86Reg.Bx)
          continue;
        if (active.Any(interval => interval.Register == register))
          continue;
        assigned.Add(value, register);
        active.Add((range.End, register));
        break;
      }
    }
    return assigned;
  }

  private static bool CanAllocate(IrInstruction value, X86Machine machine,
      Dictionary<IrInstruction, (int Region, int Position)> regions, (int Start, int End) range) {
    if (!NativeInteger(value.Type, machine) || value is not (IrLoad or IrBinary)
        || value.HasNoUsers || !regions.TryGetValue(value, out var definition)
        || range.Start != definition.Position)
      return false;
    var last = definition.Position;
    foreach (var user in value.Users) {
      if (!regions.TryGetValue(user, out var use) || use.Region != definition.Region
          || use.Position <= definition.Position)
        return false;
      last = Math.Max(last, use.Position);
    }
    return range.End == last;
  }

  private static Dictionary<IrInstruction, (int Region, int Position)> Regions(IrFunction function, X86Machine machine) {
    var result = new Dictionary<IrInstruction, (int Region, int Position)>();
    var position = 0;
    var region = 0;
    foreach (var block in function.Blocks) {
      ++region;
      foreach (var instruction in block.Instructions) {
        if (IsScratchSafe(instruction, machine))
          result.Add(instruction, (region, position));
        else
          ++region;
        ++position;
      }
    }
    return result;
  }

  private static bool IsScratchSafe(IrInstruction instruction, X86Machine machine) => instruction switch {
    IrLoad or IrStore or IrRet => true,
    IrBinary binary => NativeInteger(binary.Type, machine)
      && binary.Op is IrBinaryOp.Add or IrBinaryOp.Sub or IrBinaryOp.And or IrBinaryOp.Or or IrBinaryOp.Xor,
    _ => false,
  };

  private static bool NativeInteger(IrType type, X86Machine machine)
    => type.IsInteger && (type.Bits is 1 or 8 or 16 or 32 || type.Bits == 64 && machine == X86Machine.Amd64);
}
