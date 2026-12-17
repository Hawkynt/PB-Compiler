using PowerBasic.Compiler.CodeGen;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// A signed-digit Horner chain for a native modular constant product. Digits run most significant
/// first; after the first digit, each step doubles the accumulator and optionally adds the source.
/// </summary>
internal sealed record ConstantMultiplyPlan(sbyte[] Digits, int InstructionCount) {

  internal static ConstantMultiplyPlan? Choose(long raw, int bits, TargetCost cost) {
    if (cost.Objective != CostObjective.Speed || bits is not (8 or 16 or 32))
      return null;

    // Signed representatives have the same low bits as unsigned ones; use long before taking
    // the magnitude so even the minimum signed dword is representable.
    var multiplier = bits switch {
      8 => (long)unchecked((sbyte)raw),
      16 => unchecked((short)raw),
      _ => unchecked((int)raw),
    };
    if (multiplier is 0 or 1 or -1)
      return null;

    var words = bits == 32 ? 2 : 1;
    var binary = Build(multiplier, words, signedDigits: false);
    var signed = Build(multiplier, words, signedDigits: true);
    var best = signed.InstructionCount < binary.InstructionCount ? signed : binary;
    return cost.PreferConstantMultiplyChain(best.InstructionCount) ? best : null;
  }

  private static ConstantMultiplyPlan Build(long multiplier, int words, bool signedDigits) {
    var magnitude = Math.Abs(multiplier);
    var sign = Math.Sign(multiplier);
    // A signed digit of -1 at the end of a run carries one into the next position.
    // The recurrence n = 2 * next + digit proves the expansion even for dense constants.
    var digits = new List<sbyte>();
    while (magnitude != 0) {
      var digit = (magnitude & 1) == 0 ? 0 : signedDigits && (magnitude & 3) == 3 ? -1 : 1;
      digits.Add((sbyte)(sign * digit));
      magnitude = (magnitude - digit) >> 1;
    }

    digits.Reverse();
    // Initial MOV (or zero then SUB for a negative leading digit), one SHL per following
    // digit, and an ADD/SUB for each nonzero lower digit. A word pair doubles every cost.
    var instructions = digits.Count + (digits[0] < 0 ? 1 : 0);
    for (var i = 1; i < digits.Count; ++i)
      if (digits[i] != 0)
        ++instructions;
    return new ConstantMultiplyPlan([.. digits], instructions * words);
  }
}
