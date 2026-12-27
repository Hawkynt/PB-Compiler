namespace PowerBasic.Compiler.Backend;

/// <summary>
/// Merges a register-to-register <c>MOV</c>'s two virtual registers into one, so the move disappears
/// and the value keeps a single register across it. It runs between scheduling and allocation, under
/// any optimizing objective (see <see cref="LinearScanAllocator"/>).
///
/// <para>
/// <b>What it is for.</b> Out-of-SSA is what makes this necessary rather than merely nice. A loop's
/// counter is a phi, so selection gives it one virtual register for the value entering the loop and
/// another for the value computed in the body, joined by a copy on the back edge - and a two-address
/// machine adds a second copy in front of the increment, because <c>ADD</c> writes one of the
/// registers it reads. The counter of <c>FOR i = 1 TO n</c> therefore comes out as
/// <c>MOV t, i / ADD t, 1 / MOV i, t</c> over two registers where the hardware wants <c>ADD i, 1</c>
/// over one. No preference can fix that: the two ranges genuinely overlap, so the allocator is right
/// to keep them apart, and residency without this pass buys a register the loop then copies out of
/// and back into on every iteration.
/// </para>
///
/// <para>
/// <b>Why merging those two is sound.</b> Overlapping is not the same as conflicting. What actually
/// stops two values sharing a register is a DEFINITION of one at a point where the other is still
/// wanted, so that is the whole test: for every instruction that writes <c>a</c>, <c>b</c> must be
/// dead immediately after it, and the other way round. The copies between them are exempt, because
/// after <c>a := b</c> the two hold the same bits and the merge turns the instruction into the no-op
/// it wants to be. Two values may therefore be live together for a whole loop and still merge, which
/// is exactly the case that matters - the counter entering the loop and the counter leaving it are
/// live together from the back edge onwards and are the same number.
/// </para>
///
/// <para>
/// An earlier version proved the weaker property "equal wherever both are live" by forward dataflow
/// and it MISCOMPILED, which is worth recording because the two read alike. Equality before an
/// instruction says nothing about what the instruction then does: in <c>MOV a, b / MOV b, c / use a</c>
/// the two are provably equal at the second instruction, and merging them makes that instruction
/// overwrite the value <c>a</c> is about to be read for. The property has to be about definitions, not
/// about points.
/// </para>
///
/// <para>
/// <b>What it deliberately refuses.</b> A value the prologue loads from an argument cell is never
/// merged: that definition is not an instruction, so the analysis cannot see it and would prove an
/// equality that the prologue then breaks. Nor is a copy with clobbers, a byte/word mismatch, or a
/// move that is not a plain register-to-register <c>MOV</c>. And the pass does not decide whether its
/// result is kept - merging unions two live ranges, so the merged value must avoid the clobbers of
/// BOTH, which can cost an allocation that two separate registers had. The caller allocates a COPY of
/// the function and keeps the coalesced form only when it allocates.
/// </para>
/// </summary>
internal static class CopyCoalescer {

  /// <summary>Merges what it can prove, and answers how many copies it removed.</summary>
  /// <remarks>
  /// <para>
  /// The merges are the ones a measurement per merge would make, in the same order: scan the copies,
  /// merge the first that may merge, measure liveness again, scan again from the top. Doing literally
  /// that is cubic in the length of a procedure (#922), so the pass measures once and keeps the facts
  /// up to date itself. That is exact because of the merge rule: when no definition of either register
  /// lands where the other is live, the merged register is live exactly where one of the two was - a
  /// path on which the union says live but the merged register is dead would have to cross a
  /// definition of one while the other is still wanted. A merge changes no fact about any other
  /// register, so a copy between two other registers that was refused stays refused, and the next scan
  /// need only start again at the first refused copy that names the merged register.
  /// </para>
  /// <para>
  /// The registers merged so far are classes of a union-find whose root is the name the merge keeps,
  /// the copy's source; the instructions are rewritten in one pass at the end.
  /// </para>
  /// </remarks>
  internal static int Run(X86MachineFunction function) {
    var pinned = ArgumentRegisters(function);
    var removed = 0;
    // a copy of a register to itself goes with the first merge, which changes what is live around it:
    // where there is one, the first merge is followed by a fresh measurement, as a round per merge has it
    for (var again = true; again;) {
      var copies = new List<(int Index, int Destination, int Source)>();
      foreach (var (index, instr) in Numbered(function))
        if (IsPlainCopy(instr, out var destination, out var source))
          copies.Add((index, destination.VirtualId, source.VirtualId));
      var once = copies.Exists(copy => copy.Destination == copy.Source);
      var classes = Classes.Of(function, LivenessAnalysis.Analyze(function));
      again = Scan(copies, classes, pinned, once);
      if (again)
        removed += Rewrite(function, classes);
      again &= once;
    }
    return removed;
  }

  /// <summary>Merges the copies the rule allows in the order a fresh scan per merge takes them, and answers whether it merged any.</summary>
  private static bool Scan(List<(int Index, int Destination, int Source)> copies, Classes classes, HashSet<int> pinned, bool once) {
    var merged = false;
    var refused = new List<int>();
    var isRefused = new bool[copies.Count];
    var refusedBy = new Dictionary<int, SortedSet<int>>();
    for (var k = 0; k < copies.Count; ++k) {
      var (_, d, s) = copies[k];
      var (a, b) = (classes.Find(d), classes.Find(s));
      if (a == b || pinned.Contains(a) || pinned.Contains(b))
        continue;
      if (!classes.CanMerge(a, b)) {
        refused.Add(k);
        isRefused[k] = true;
        Note(refusedBy, a, k);
        Note(refusedBy, b, k);
        continue;
      }
      classes.Union(a, b);
      merged = true;
      if (once)
        break;
      if (Merged(refusedBy, a, b, isRefused) is { } again && again < k) {
        // a copy refused before names the merged register: the next scan reaches it first
        for (; refused.Count > 0 && refused[^1] >= again; refused.RemoveAt(refused.Count - 1))
          isRefused[refused[^1]] = false;
        k = again - 1;
      }
    }
    return merged;
  }

  private static void Note(Dictionary<int, SortedSet<int>> refusedBy, int root, int copy) {
    if (!refusedBy.TryGetValue(root, out var set))
      refusedBy[root] = set = [];
    set.Add(copy);
  }

  /// <summary>Moves the refused copies of <paramref name="from"/> to <paramref name="to"/> and answers the first that still stands.</summary>
  private static int? Merged(Dictionary<int, SortedSet<int>> refusedBy, int from, int to, bool[] isRefused) {
    if (refusedBy.Remove(from, out var moved)) {
      if (refusedBy.TryGetValue(to, out var kept)) {
        if (kept.Count < moved.Count)
          (kept, moved) = (moved, kept);
        kept.UnionWith(moved);
        refusedBy[to] = kept;
      } else {
        refusedBy[to] = moved;
      }
    }
    if (!refusedBy.TryGetValue(to, out var set))
      return null;
    while (set.Count > 0 && !isRefused[set.Min])
      set.Remove(set.Min);
    return set.Count > 0 ? set.Min : null;
  }

  /// <summary>A register-to-register <c>MOV</c> between two virtual registers of the same width, with nothing pinned to it.</summary>
  private static bool IsPlainCopy(MInstr instr, out MReg destination, out MReg source) {
    destination = default;
    source = default;
    if (instr.Opcode != MOpcode.Mov || instr.Clobbers.Count > 0)
      return false;
    if (instr.Operands is not [MOperand.Register { Reg: { IsVirtual: true } d }, MOperand.Register { Reg: { IsVirtual: true } s }])
      return false;
    // the descriptor has to say what the shape implies - a hand-built MOV whose effect claims
    // something else is not a copy, and reading it as one would rewrite the wrong register
    if (instr.Effect.WrittenRegs is not [0] || instr.Effect.ReadRegs is not [1])
      return false;
    if (d.Size != s.Size)
      return false;
    (destination, source) = (d, s);
    return true;
  }

  /// <summary>
  /// The virtual registers the PROLOGUE writes - each one an argument word the emitter loads before
  /// the first instruction. That definition is not an instruction, so the rule below cannot see it and
  /// would merge across a write it does not know happens.
  /// </summary>
  private static HashSet<int> ArgumentRegisters(X86MachineFunction function) {
    var pinned = new HashSet<int>();
    foreach (var (virtualId, _, _) in function.ArgumentLoads)
      pinned.Add(virtualId);
    return pinned;
  }

  /// <summary>
  /// The registers merged so far, and what the merge rule reads about each class: where its registers
  /// are read and written, whether an inline-asm block names one, and where the class is live.
  /// </summary>
  /// <remarks>
  /// A register no merge has touched is live where the one measurement says. A class is not simply
  /// live where one of its registers was - a copy between two of them that the merge deletes may have
  /// been the only read keeping one alive - so a class answers from its own sites: the instructions
  /// that read or write one of its registers, the deleted copies left out, in the order of the
  /// function. Live after an instruction is then what the next site in the block does, or, past the
  /// last, whether the class is live out of the block, which a walk back from the blocks that read it
  /// first answers.
  /// </remarks>
  private sealed class Classes {

    /// <summary>An instruction that reads or writes a register of a class.</summary>
    private readonly record struct Site(int Index, bool Reads, bool Writes);

    private readonly Dictionary<int, int> _parent = [];
    private readonly Dictionary<int, List<Site>> _sites = [];
    private readonly Dictionary<int, bool[]> _liveOut = [];
    private readonly HashSet<int> _inAsm = [];
    private readonly IReadOnlyList<HashSet<int>> _after;
    private readonly Dictionary<int, List<int>> _liveAfterAt = [];
    private readonly Dictionary<int, (int Destination, int Source)> _copyAt = [];
    private readonly List<List<int>> _writes = [];
    private readonly List<int> _blockOf = [];
    private readonly List<List<int>> _predecessors = [];

    private Classes(IReadOnlyList<HashSet<int>> after) => this._after = after;

    internal static Classes Of(X86MachineFunction function, LivenessAnalysis.Liveness liveness) {
      var classes = new Classes(liveness.LiveAfter);
      var blockOf = new Dictionary<string, int>();
      for (var b = 0; b < function.Blocks.Count; ++b) {
        blockOf[function.Blocks[b].Label] = b;
        classes._predecessors.Add([]);
      }
      for (var b = 0; b < function.Blocks.Count; ++b)
        foreach (var successor in function.Blocks[b].SuccessorsWithAsmJumps())
          if (blockOf.TryGetValue(successor, out var s))
            classes._predecessors[s].Add(b);
      var index = 0;
      for (var b = 0; b < function.Blocks.Count; ++b)
        foreach (var instr in function.Blocks[b].Instructions) {
          classes._blockOf.Add(b);
          if (instr.Opcode == MOpcode.InlineAsm)
            classes.NoteAsm(instr);
          if (IsPlainCopy(instr, out var destination, out var source))
            classes._copyAt[index] = (destination.VirtualId, source.VirtualId);
          var (reads, writes) = LivenessAnalysis.RegistersOf(instr);
          classes._writes.Add(writes);
          foreach (var register in reads.Concat(writes).Distinct())
            classes.SitesOf(register).Add(new(index, reads.Contains(register), writes.Contains(register)));
          ++index;
        }
      for (var at = 0; at < liveness.LiveAfter.Count; ++at)
        foreach (var register in liveness.LiveAfter[at]) {
          if (!classes._liveAfterAt.TryGetValue(register, out var points))
            classes._liveAfterAt[register] = points = [];
          points.Add(at);
        }
      return classes;
    }

    private List<Site> SitesOf(int root) {
      if (!this._sites.TryGetValue(root, out var sites))
        this._sites[root] = sites = [];
      return sites;
    }

    private void NoteAsm(MInstr instr) {
      foreach (var operand in instr.Operands)
        switch (operand) {
          case MOperand.Register { Reg: { IsVirtual: true, VirtualId: var v } }:
            this._inAsm.Add(v);
            break;
          case MOperand.Memory memory:
            foreach (var register in (MReg?[])[memory.Base, memory.Index, memory.Segment])
              if (register is { IsVirtual: true, VirtualId: var named })
                this._inAsm.Add(named);
            break;
        }
    }

    /// <summary>The name the class of <paramref name="register"/> has now.</summary>
    internal int Find(int register) {
      var root = register;
      while (this._parent.TryGetValue(root, out var up))
        root = up;
      while (register != root) {
        var up = this._parent[register];
        this._parent[register] = root;
        register = up;
      }
      return root;
    }

    /// <summary>Merges the class <paramref name="from"/> into the class <paramref name="to"/>, whose name it keeps.</summary>
    internal void Union(int from, int to) {
      var sites = Merged(this.SitesOf(from), this.SitesOf(to));
      this._parent[from] = to;
      if (this._inAsm.Contains(from))
        this._inAsm.Add(to);
      this._sites.Remove(from);
      this._sites[to] = sites;
      this._liveOut.Remove(from);
      this._liveOut[to] = this.LiveOut(sites);
    }

    /// <summary>
    /// The sites of two classes in one list: an instruction both name reads what either reads and writes
    /// what either writes, unless it is a copy between the two, which the merge deletes.
    /// </summary>
    private List<Site> Merged(List<Site> first, List<Site> second) {
      var merged = new List<Site>(first.Count + second.Count);
      int i = 0, j = 0;
      while (i < first.Count || j < second.Count) {
        if (j == second.Count || (i < first.Count && first[i].Index < second[j].Index)) {
          merged.Add(first[i++]);
        } else if (i == first.Count || second[j].Index < first[i].Index) {
          merged.Add(second[j++]);
        } else {
          var (x, y) = (first[i++], second[j++]);
          if (!this._copyAt.ContainsKey(x.Index))
            merged.Add(new(x.Index, x.Reads || y.Reads, x.Writes || y.Writes));
        }
      }
      return merged;
    }

    /// <summary>Whether a class with these sites is live out of each block.</summary>
    private bool[] LiveOut(List<Site> sites) {
      var blocks = this._predecessors.Count;
      var first = new Site?[blocks];
      foreach (var site in sites)
        first[this._blockOf[site.Index]] ??= site;
      var liveIn = new bool[blocks];
      var liveOut = new bool[blocks];
      var work = new Stack<int>();
      for (var b = 0; b < blocks; ++b)
        if (first[b] is { Reads: true }) {
          liveIn[b] = true;
          work.Push(b);
        }
      while (work.Count > 0)
        foreach (var predecessor in this._predecessors[work.Pop()]) {
          liveOut[predecessor] = true;
          if (first[predecessor] is null && !liveIn[predecessor]) {
            liveIn[predecessor] = true;
            work.Push(predecessor);
          }
        }
      return liveOut;
    }

    /// <summary>
    /// Whether the classes <paramref name="a"/> and <paramref name="b"/> may become one register: no
    /// definition of either lands where the other is still live, the copies between them excepted.
    /// </summary>
    internal bool CanMerge(int a, int b) {
      // an inline-asm block's operands ARE its BASIC names' machine locations, so two names sharing a
      // register would resolve to one place; and it declares no def/use the rule could read anyway
      if (this._inAsm.Contains(a) || this._inAsm.Contains(b))
        return false;
      return this.Apart(a, b) && this.Apart(b, a);
    }

    /// <summary>Whether no write of the class <paramref name="written"/> lands where the class <paramref name="other"/> is live.</summary>
    private bool Apart(int written, int other) {
      var sites = this.SitesOf(written);
      // a register no merge has touched is live at few points as a rule: look at those instead
      if (!this._liveOut.ContainsKey(other) && this._liveAfterAt.TryGetValue(other, out var points) && points.Count < sites.Count) {
        foreach (var at in points)
          if (this.WritesAt(at, written) && !this.IsCopyBetween(at, written, other))
            return false;
        return true;
      }
      foreach (var site in sites)
        if (site.Writes && site.Index < this._after.Count && !this.IsCopyBetween(site.Index, written, other) && this.LiveAfter(site.Index, other))
          return false;
      return true;
    }

    /// <summary>Whether the instruction at <paramref name="at"/> writes the class <paramref name="root"/>, a copy deleted inside it apart.</summary>
    private bool WritesAt(int at, int root) {
      // a copy of a register to itself stays until the first rewrite; one a merge made is gone
      if (this._copyAt.TryGetValue(at, out var copy) && copy.Destination != copy.Source && this.Find(copy.Destination) == this.Find(copy.Source))
        return false;
      foreach (var register in this._writes[at])
        if (this.Find(register) == root)
          return true;
      return false;
    }

    private bool IsCopyBetween(int at, int a, int b) {
      if (!this._copyAt.TryGetValue(at, out var copy))
        return false;
      var (d, s) = (this.Find(copy.Destination), this.Find(copy.Source));
      return (d == a && s == b) || (d == b && s == a);
    }

    private bool LiveAfter(int at, int root) {
      if (!this._liveOut.TryGetValue(root, out var liveOut))
        return this._after[at].Contains(root);
      var sites = this._sites[root];
      int low = 0, high = sites.Count;
      while (low < high) {
        var middle = (low + high) / 2;
        if (sites[middle].Index <= at)
          low = middle + 1;
        else
          high = middle;
      }
      var block = this._blockOf[at];
      return low < sites.Count && this._blockOf[sites[low].Index] == block ? sites[low].Reads : liveOut[block];
    }
  }

  /// <summary>A copy from one of the pair to the other - the instruction the merge is trying to delete.</summary>
  private static bool IsCopyBetween(MInstr instr, int a, int b)
    => IsPlainCopy(instr, out var destination, out var source)
       && ((destination.VirtualId == a && source.VirtualId == b)
           || (destination.VirtualId == b && source.VirtualId == a));

  /// <summary>Rewrites every register as the name of its class and drops the copies that became no-ops.</summary>
  private static int Rewrite(X86MachineFunction function, Classes classes) {
    var removed = 0;
    foreach (var block in function.Blocks) {
      for (var i = block.Instructions.Count - 1; i >= 0; --i) {
        var rewritten = Rewrite(block.Instructions[i], classes);
        if (IsPlainCopy(rewritten, out var destination, out var source)
            && destination.VirtualId == source.VirtualId && destination.Size == source.Size) {
          block.Instructions.RemoveAt(i);
          ++removed;
          continue;
        }
        block.Instructions[i] = rewritten;
      }
    }
    // ArgumentLoads needs no rewriting: a value the prologue loads is never a merge candidate
    var moved = function.MovedValues.Select(classes.Find).ToList();
    function.MovedValues.Clear();
    function.MovedValues.UnionWith(moved);
    return removed;
  }

  private static MInstr Rewrite(MInstr instr, Classes classes) {
    List<MOperand>? rewritten = null;
    for (var i = 0; i < instr.Operands.Count; ++i) {
      var replacement = RewriteOperand(instr.Operands[i], classes);
      if (ReferenceEquals(replacement, instr.Operands[i]))
        continue;
      rewritten ??= [.. instr.Operands];
      rewritten[i] = replacement;
    }
    return rewritten is null ? instr
      : new(instr.Opcode, rewritten, instr.Effect, instr.Condition, instr.Clobbers);
  }

  private static MOperand RewriteOperand(MOperand operand, Classes classes) => operand switch {
    MOperand.Register register when register.Reg is { IsVirtual: true, VirtualId: var v } && classes.Find(v) is var to && to != v
      => register with { Reg = register.Reg with { VirtualId = to } },
    MOperand.Memory memory when Renamed(memory.Base, classes) || Renamed(memory.Index, classes) || Renamed(memory.Segment, classes)
      => memory with {
        Base = RewriteRegister(memory.Base, classes),
        Index = RewriteRegister(memory.Index, classes),
        Segment = RewriteRegister(memory.Segment, classes),
      },
    _ => operand,
  };

  private static bool Renamed(MReg? register, Classes classes)
    => register is { IsVirtual: true, VirtualId: var v } && classes.Find(v) != v;

  private static MReg? RewriteRegister(MReg? register, Classes classes)
    => register is { IsVirtual: true, VirtualId: var v } && classes.Find(v) is var to && to != v ? register.Value with { VirtualId = to } : register;

  private static IEnumerable<(int Index, MInstr Instr)> Numbered(X86MachineFunction function) {
    var index = 0;
    foreach (var block in function.Blocks)
      foreach (var instr in block.Instructions)
        yield return (index++, instr);
  }
}
