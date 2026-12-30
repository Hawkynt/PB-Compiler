using PowerBasic.Compiler.Ir;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// The lives of a function's SSA values, for a back end that keeps every value in a frame cell and
/// wants values that are never alive together to share one: the 6502's (O0408) and x86-32/x64's.
/// </summary>
public static class ValueLiveRanges {

  /// <summary>
  /// Each value's life as one span of instruction positions, numbered through the blocks in order: from
  /// where it is written to where it is last read, widened to every block it is live into or out of.
  /// A phi is written at the end of each predecessor, where its incoming value is read. The span is the
  /// hull of the true life, so two values whose spans do not meet are never alive together; a value and
  /// the operands of the instruction that writes it always meet, so a result never overwrites what it is
  /// computed from. A division's partner is written by the division (<see cref="IrDivRem"/>), so its life
  /// starts there.
  /// </summary>
  public static Dictionary<IrInstruction, (int Start, int End)> Of(IrFunction function, IReadOnlyList<IrInstruction> values) {
    var tracked = new HashSet<IrValue>(values, ReferenceEqualityComparer.Instance);
    var position = new Dictionary<IrInstruction, int>(ReferenceEqualityComparer.Instance);
    var first = new Dictionary<IrBasicBlock, int>();
    var last = new Dictionary<IrBasicBlock, int>();
    var counter = 0;
    foreach (var block in function.Blocks) {
      first[block] = counter;
      foreach (var instruction in block.Instructions)
        position[instruction] = counter++;
      last[block] = counter - 1;
    }
    var ranges = new Dictionary<IrInstruction, (int Start, int End)>(ReferenceEqualityComparer.Instance);
    void Cover(IrInstruction value, int at) {
      ranges[value] = ranges.TryGetValue(value, out var range) ? (Math.Min(range.Start, at), Math.Max(range.End, at)) : (at, at);
    }
    // what each block reads before writing it, and what it writes
    var upward = function.Blocks.ToDictionary(block => block, _ => new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance));
    var defined = function.Blocks.ToDictionary(block => block, _ => new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance));
    var incoming = function.Blocks.ToDictionary(block => block, _ => new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance));
    foreach (var block in function.Blocks)
      foreach (var instruction in block.Instructions) {
        if (instruction is IrPhi phi) {
          for (var k = 0; k < phi.Operands.Count; ++k)
            if (phi.Operands[k] is IrInstruction from && tracked.Contains(from)) {
              incoming[phi.IncomingBlocks[k]].Add(from);
              Cover(from, last[phi.IncomingBlocks[k]]);
            }
          if (tracked.Contains(phi)) {
            foreach (var predecessor in phi.IncomingBlocks)
              Cover(phi, last[predecessor]);
            Cover(phi, first[block]);
          }
          continue;
        }
        foreach (var operand in instruction.Operands)
          if (operand is IrInstruction used && tracked.Contains(used)) {
            Cover(used, position[instruction]);
            if (!defined[block].Contains(used))
              upward[block].Add(used);
          }
        if (tracked.Contains(instruction)) {
          Cover(instruction, position[instruction]);
          defined[block].Add(instruction);
        }
      }
    // live in and out of each block, to a fixed point - as bit sets over the tracked values, since the
    // sets of a large function's blocks hold thousands of values each and change one round at a time
    var tracking = new Dictionary<IrInstruction, int>(ReferenceEqualityComparer.Instance);
    var byIndex = new List<IrInstruction>();
    foreach (var value in values)
      if (tracking.TryAdd(value, byIndex.Count))
        byIndex.Add(value);
    var words = (byIndex.Count + 63) / 64;
    ulong[] Bits(IEnumerable<IrInstruction> set) {
      var bits = new ulong[words];
      foreach (var value in set)
        if (tracking.TryGetValue(value, out var i))
          bits[i >> 6] |= 1UL << (i & 63);
      return bits;
    }
    var blocks = function.Blocks;
    var blockIndex = new Dictionary<IrBasicBlock, int>(ReferenceEqualityComparer.Instance);
    for (var b = 0; b < blocks.Count; ++b)
      blockIndex.Add(blocks[b], b);
    var upwardBits = blocks.Select(block => Bits(upward[block])).ToArray();
    var definedBits = blocks.Select(block => Bits(defined[block])).ToArray();
    var incomingBits = blocks.Select(block => Bits(incoming[block])).ToArray();
    var headPhiBits = blocks.Select(block => Bits(block.Phis.Where(tracked.Contains))).ToArray();
    // a successor's own phis are written on the edge, so they are not live out of its predecessor
    var ownPhiBits = blocks.Select(_ => new ulong[words]).ToArray();
    for (var i = 0; i < byIndex.Count; ++i)
      if (byIndex[i] is IrPhi { Parent: { } home } && blockIndex.TryGetValue(home, out var at))
        ownPhiBits[at][i >> 6] |= 1UL << (i & 63);
    var liveIn = blocks.Select(_ => new ulong[words]).ToArray();
    var liveOut = blocks.Select(_ => new ulong[words]).ToArray();
    // a block is looked at again only when what is live into one of its successors has grown
    var predecessors = blocks.Select(_ => new List<int>()).ToArray();
    for (var b = 0; b < blocks.Count; ++b)
      foreach (var successor in blocks[b].Successors)
        predecessors[blockIndex[successor]].Add(b);
    var pending = new bool[blocks.Count];
    Array.Fill(pending, true);
    for (var changed = true; changed;) {
      changed = false;
      for (var b = blocks.Count - 1; b >= 0; --b) {
        if (!pending[b])
          continue;
        pending[b] = false;
        var output = liveOut[b];
        incomingBits[b].CopyTo(output, 0);
        foreach (var successor in blocks[b].Successors) {
          var s = blockIndex[successor];
          for (var w = 0; w < words; ++w)
            output[w] |= liveIn[s][w] & ~ownPhiBits[s][w];
        }
        var input = liveIn[b];
        var grown = false;
        for (var w = 0; w < words; ++w) {
          var bits = upwardBits[b][w] | output[w] & ~definedBits[b][w] | headPhiBits[b][w];
          grown |= bits != input[w];
          input[w] = bits;
        }
        if (!grown)
          continue;
        foreach (var predecessor in predecessors[b])
          pending[predecessor] = changed = true;
      }
    }
    void CoverAll(ulong[] bits, int at) {
      for (var w = 0; w < words; ++w)
        for (var word = bits[w]; word != 0; word &= word - 1)
          Cover(byIndex[w * 64 + System.Numerics.BitOperations.TrailingZeroCount(word)], at);
    }
    for (var b = 0; b < blocks.Count; ++b) {
      CoverAll(liveIn[b], first[blocks[b]]);
      CoverAll(liveOut[b], last[blocks[b]]);
    }
    foreach (var value in values) {
      if (!ranges.ContainsKey(value))
        Cover(value, position[value]);
      if (value is IrBinary division && IrDivRem.PartnerOf(division) is { } partner && ranges.ContainsKey(partner)) {
        var start = Math.Min(ranges[division].Start, ranges[partner].Start);
        ranges[division] = (start, ranges[division].End);
        ranges[partner] = (start, ranges[partner].End);
      }
    }
    return ranges;
  }
}
