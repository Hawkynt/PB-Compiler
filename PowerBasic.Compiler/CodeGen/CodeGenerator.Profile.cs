using PowerBasic.Compiler.Asm;
using PowerBasic.Compiler.Backend;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Profiling;
using PowerBasic.Compiler.Runtime;

namespace PowerBasic.Compiler.CodeGen;

public sealed partial class CodeGenerator {
  /// <summary>Collect block samples at the DOS BIOS timer rate instead of execution counts.</summary>
  public bool SampleProfile { get; init; }
  private IrProfileSites? _sampleSites;
  private readonly List<(IrProfileBlockKey Key, Label Start, Label End)> _sampleRanges = [];
  private readonly HashSet<IrProfileBlockKey> _sampleKeys = [];

  private Action<MBlock, Label, Label>? SampleObserver(IrFunction? function) {
    if (this._sampleSites is not { } sites || function is null)
      return null;
    var blocks = function.Blocks.ToDictionary(block => block.Label);
    return (machine, start, end) => {
      if (start.Position < end.Position && blocks.TryGetValue(machine.Label, out var block)
          && sites.Block(block) is IrProfileBlockKey key && this._sampleKeys.Add(key))
        this._sampleRanges.Add((key, start, end));
    };
  }

  private static string OldVector(int vector) => $"rt_profile_old_{vector:X2}";

  private bool EmitDosSamplingRoutines() {
    var snapshot = IrNativeProfile.CreateSnapshot(this._sampleRanges.Select(range => (object)range.Key).ToArray());
    if (snapshot.Length > ushort.MaxValue) {
      this.Errors.Add(new(default, "DOS sampled profile exceeds one segment"));
      return false;
    }
    this._profileSnapshot = snapshot;
    var asm = this._asm;
    this.EmitSampleInstall(asm);
    this.EmitSampleRestore(asm, restoreGuards: false);
    this.EmitSampleRestore(asm, restoreGuards: true);
    this.EmitSampleInterrupt(asm);
    foreach (var vector in new[] { 0x23, 0x24 }) {
      asm.MarkLabel($"rt_profile_guard_{vector:X2}");
      asm.Call(asm.Lbl("rt_profile_disable_timer"));
      asm.JmpFar(Mem.Dword(asm.Lbl(OldVector(vector))).Cs());
    }
    asm.MarkLabel("rt_profile_sample_flush");
    asm.Call(asm.Lbl("rt_profile_disable_timer"));
    asm.Call(asm.Lbl("rt_profile_restore_guards"));
    DosRuntime.EmitProfileFile(asm, snapshot.Length);
    asm.Ret();
    return true;
  }

  private void EmitDosSamplingData(Assembler asm) {
    foreach (var vector in new[] { 8, 0x23, 0x24 }) {
      asm.MarkLabel(OldVector(vector));
      asm.Dw(0, 0);
    }
    asm.MarkLabel("rt_profile_timer_active");
    asm.Db([0]);
    asm.MarkLabel("rt_profile_guards_active");
    asm.Db([0]);
    asm.MarkLabel("rt_profile_ranges");
    foreach (var (_, start, end) in this._sampleRanges) {
      asm.Dw(start);
      asm.Dw(end);
    }
  }

  // Capture all previous handlers before installing any of ours. Guard vectors are installed
  // before IRQ0, so a DOS abort during installation cannot leave a dangling IRQ0 handler.
  private void EmitSampleInstall(Assembler asm) {
    asm.MarkLabel("rt_profile_install");
    foreach (var vector in new[] { 8, 0x23, 0x24 }) {
      var old = asm.Lbl(OldVector(vector));
      asm.Mov(Reg.AX, 0x3500 | vector);
      asm.Int(0x21);
      asm.Mov(Mem.Word(old), Reg.BX);
      asm.Mov(Mem.Word(old, 2), Reg.ES);
    }
    asm.Mov(Mem.Byte(asm.Lbl("rt_profile_guards_active")), 1);
    foreach (var vector in new[] { 0x23, 0x24 }) {
      asm.Mov(Reg.DX, Imm.OffsetOf(asm.Lbl($"rt_profile_guard_{vector:X2}")));
      asm.Mov(Reg.AX, 0x2500 | vector);
      asm.Int(0x21);
    }
    asm.Mov(Mem.Byte(asm.Lbl("rt_profile_timer_active")), 1);
    asm.Mov(Reg.DX, Imm.OffsetOf(asm.Lbl("rt_profile_irq")));
    asm.Mov(Reg.AX, 0x2508);
    asm.Int(0x21);
    asm.Ret();
  }

  // The abort guards may run inside DOS. Restore the IVT atomically instead of calling
  // the non-reentrant DOS vector service from a handler. Preserve every touched register.
  private void EmitSampleRestore(Assembler asm, bool restoreGuards) {
    asm.MarkLabel(restoreGuards ? "rt_profile_restore_guards" : "rt_profile_disable_timer");
    var active = asm.Lbl(restoreGuards ? "rt_profile_guards_active" : "rt_profile_timer_active");
    var done = asm.DefineLabel();
    asm.Pushf();
    asm.Cli();
    asm.Push(Reg.AX);
    asm.Push(Reg.ES);
    asm.Cmp(Mem.Byte(active).Cs(), 0);
    asm.Je(done);
    asm.Mov(Mem.Byte(active).Cs(), 0);
    asm.Xor(Reg.AX, Reg.AX);
    asm.Mov(Reg.ES, Reg.AX);
    foreach (var vector in restoreGuards ? new[] { 0x23, 0x24 } : new[] { 8 }) {
      var old = asm.Lbl(OldVector(vector));
      asm.Mov(Reg.AX, Mem.Word(old).Cs());
      asm.Mov(Mem.Word(vector * 4).Es(), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(old, 2).Cs());
      asm.Mov(Mem.Word(vector * 4 + 2).Es(), Reg.AX);
    }
    asm.MarkLabel(done);
    asm.Pop(Reg.ES);
    asm.Pop(Reg.AX);
    asm.Popf();
    asm.Ret();
  }

  private void EmitSampleInterrupt(Assembler asm) {
    asm.MarkLabel("rt_profile_irq");
    var chain = asm.DefineLabel();
    var next = asm.DefineLabel();
    var loop = asm.DefineLabel();
    var hit = asm.DefineLabel();
    asm.Push(Reg.BP);
    asm.Mov(Reg.BP, Reg.SP);
    asm.Pushf();
    foreach (var register in new[] { Reg.AX, Reg.BX, Reg.CX, Reg.DX, Reg.SI, Reg.DS })
      asm.Push(register);
    asm.Mov(Reg.AX, Reg.CS);
    asm.Cmp(Reg.AX, Mem.Word(Reg.BP, 4)); // interrupted CS
    asm.Jne(chain);
    asm.Mov(Reg.DS, Reg.AX);
    asm.Mov(Reg.DX, Mem.Word(Reg.BP, 2)); // interrupted IP
    asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_profile_ranges")));
    asm.Mov(Reg.BX, Imm.OffsetOf(asm.Lbl("rt_profile_data"), IrNativeProfile.HeaderSize));
    asm.Mov(Reg.CX, this._sampleRanges.Count);
    asm.Cmp(Reg.CX, 0);
    asm.Je(chain);
    asm.MarkLabel(loop);
    asm.Cmp(Reg.DX, Mem.Word(Reg.SI));
    asm.Jb(chain); // ranges are in physical emission order
    asm.Cmp(Reg.DX, Mem.Word(Reg.SI, 2));
    asm.Jb(hit);
    asm.MarkLabel(next);
    asm.Add(Reg.SI, 4);
    asm.Add(Reg.BX, 8);
    asm.Dec(Reg.CX);
    asm.Jne(loop);
    asm.Jmp(chain);
    asm.MarkLabel(hit);
    for (var word = 0; word < 4; ++word) {
      asm.Add(Mem.Word(Reg.BX, word * 2), 1);
      asm.Jnc(chain);
    }
    for (var word = 0; word < 4; ++word)
      asm.Dec(Mem.Word(Reg.BX, word * 2)); // saturated
    asm.MarkLabel(chain);
    foreach (var register in new[] { Reg.DS, Reg.SI, Reg.DX, Reg.CX, Reg.BX, Reg.AX })
      asm.Pop(register);
    asm.Popf();
    asm.Pop(Reg.BP);
    asm.JmpFar(Mem.Dword(asm.Lbl(OldVector(8))).Cs());
  }
}
