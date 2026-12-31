using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Backend.X86Native;

public static partial class X86NativeCompiler {

  /// <summary>The whole-program half: sizes, frames, globals, constants and the entry point.</summary>
  private sealed partial class ModuleGenerator(IrModule module, X86Machine machine, bool scatter = false,
      X86OperatingSystem operatingSystem = X86OperatingSystem.Linux,
      IReadOnlyDictionary<IrFunction, IReadOnlyList<IrBasicBlock>>? orders = null, bool collectRanges = false) {

    private readonly X86Assembler _asm = new(machine);
    private readonly bool _scatter = scatter;
    private readonly Dictionary<IrFunction, X86Label> _entries = [];
    private readonly Dictionary<IrFunction, Frame> _frames = [];
    private readonly Dictionary<IrGlobalVariable, X86Label> _globals = [];
    private readonly Dictionary<string, X86Label> _constants = [];
    private X86Label _returnArea;
    private X86Label _staging;
    private int _stagingBytes = 16;
    private X86Label _controlWord;

    /// <summary>
    /// ON ERROR's state, as the DOS runtime keeps it: the handler - nought when disarmed, the
    /// <see cref="_resumeNextStub"/> for ON ERROR RESUME NEXT - with the frame and stack it runs in
    /// (the triple TRY saves and restores as <c>rt_onerr</c>, <c>rt_onerr_bp</c> and <c>rt_onerr_sp</c>),
    /// the current statement's restart and resume addresses, and the pair a fault latched for RESUME.
    /// EXIT FAR's unwind point is a triple of its own.
    /// </summary>
    private X86Label _errorHandler, _errorFrame, _errorStack, _statementStart, _statementNext, _faultStart, _faultNext,
      _statementFrame, _statementStack, _faultFrame, _faultStack, _resumeNextStub, _exitFarTarget, _exitFarFrame, _exitFarStack, _stackTop, _processStack;

    /// <summary>
    /// Whether the statements publish the frame and stack they run on too, so that RESUME can go back into a
    /// procedure the handler's body called (#965, <c>IrLowering.ResumableFrames</c>).
    /// </summary>
    private bool _resumesInProcedures;

    /// <summary>What describes the current statement, each with the cell a fault latches it in.</summary>
    private (X86Label Live, X86Label Latched)[] StatementCells => [
      (this._statementStart, this._faultStart), (this._statementNext, this._faultNext),
      .. this._resumesInProcedures
        ? [(this._statementFrame, this._faultFrame), (this._statementStack, this._faultStack)]
        : Array.Empty<(X86Label, X86Label)>()];

    /// <summary>Makes the statement that failed the current one again, on the frame and stack it ran on.</summary>
    private void RestoreFaultedStatement() {
      foreach (var (live, latched) in this.StatementCells) {
        this._asm.Mov(this.Word, X86Reg.Ax, X86Mem.At(latched));
        this._asm.Mov(this.Word, X86Mem.At(live), X86Reg.Ax);
      }
      this._asm.Mov(this.Word, X86Reg.Bp, X86Mem.At(this._faultFrame));
      this._asm.Mov(this.Word, X86Reg.Sp, X86Mem.At(this._faultStack));
    }

    /// <summary>The program's ERR cell, when it reads ERR at all.</summary>
    private X86Label? ErrorCode
      => module.Globals.FirstOrDefault(global => global.Name == "rt_err") is { } err ? this._globals[err] : null;

    /// <summary>The line cell a numbered line writes and the one an error keeps it in, when the program asks for the latter.</summary>
    private (X86Label Live, X86Label Latched)? ErrorLine
      => module.FindGlobal("rt_erl") is { } live && module.FindGlobal("rt_eerl") is { } latched
        ? (this._globals[live], this._globals[latched]) : null;

    /// <summary>The portable runtime's <c>rt_error</c>, through which BASIC's run-time errors are raised.</summary>
    private IrFunction? ErrorFunction
      => module.FindFunction("rt_error") is { IsDeclaration: false } error ? error : null;

    private bool IsBsd => operatingSystem is X86OperatingSystem.FreeBsd or X86OperatingSystem.NetBsd;
    private X86Width Word => machine.Word();
    private int WordBytes => machine.Word().Bytes();

    public Dictionary<IrBasicBlock, (int Start, int End)>? Ranges { get; } = collectRanges ? new() : null;

    public IReadOnlyList<IrBasicBlock> OrderFor(IrFunction function)
      => orders?.GetValueOrDefault(function) ?? function.Blocks;

    public Program Generate() {
      var defined = module.Functions.Where(function => !function.IsDeclaration).ToList();
      var main = defined.FirstOrDefault(function => function.Name == "main")
        ?? throw Decline("the module has no main program");
      foreach (var function in defined) {
        if (function.HasInlineAsm)
          throw Decline($"'{function.Name}' contains inline assembly, which is 16-bit DOS text");
        this._entries.Add(function, this._asm.NewLabel(function.Name));
      }
      foreach (var function in defined)
        this._frames.Add(function, this.LayOut(function));
      foreach (var global in module.Globals)
        this._globals.Add(global, this._asm.NewLabel(global.Name));
      this._returnArea = this._asm.NewLabel("pb.return");
      this._staging = this._asm.NewLabel("pb.staging");
      this._controlWord = this._asm.NewLabel("pb.controlWord");
      this._resumeNextStub = this._asm.NewLabel("pb.resumeNext");
      this._exitFarTarget = this._asm.NewLabel("pb.exitFarTarget");
      this._exitFarFrame = this._asm.NewLabel("pb.exitFarFrame");
      this._exitFarStack = this._asm.NewLabel("pb.exitFarStack");
      this._errorHandler = this._asm.NewLabel("pb.errorHandler");
      this._errorFrame = this._asm.NewLabel("pb.errorFrame");
      this._errorStack = this._asm.NewLabel("pb.errorStack");
      this._statementStart = this._asm.NewLabel("pb.statementStart");
      this._statementNext = this._asm.NewLabel("pb.statementNext");
      this._faultStart = this._asm.NewLabel("pb.faultStart");
      this._faultNext = this._asm.NewLabel("pb.faultNext");
      this._statementFrame = this._asm.NewLabel("pb.statementFrame");
      this._statementStack = this._asm.NewLabel("pb.statementStack");
      this._faultFrame = this._asm.NewLabel("pb.faultFrame");
      this._faultStack = this._asm.NewLabel("pb.faultStack");
      this._resumesInProcedures = module.FindFunction("rt_resume_frame") is not null;
      this._stackTop = this._asm.NewLabel("pb.stackTop");
      this._processStack = this._asm.NewLabel("pb.processStack");

      // _start: the program, then exit(0) - the stack pointer as the kernel left it
      var start = this._asm.NewLabel("_start");
      this._asm.Bind(start);
      // where the kernel left argc, the argument vector and the environment - only _start has them
      this._asm.Mov(this.Word, X86Mem.At(this._processStack),
        operatingSystem == X86OperatingSystem.FreeBsd && machine == X86Machine.Amd64 ? X86Reg.Di : X86Reg.Sp);
      this._addressesFitDword = this.KeepsDwordAddresses(defined);
      this._dataSegmentVariables = this.DataSegmentVariables();
      X86Label? lowStack = this._addressesFitDword || module.AddressesDataBySegment ? this._asm.NewLabel("pb.lowStack") : null;
      this._lowStack = lowStack;
      if (lowStack != null)
        this.EnterLowStack(lowStack.Value);
      this._asm.Mov(this.Word, X86Mem.At(this._stackTop), X86Reg.Sp);
      this._asm.Call(this._entries[main]);
      this.EmitExit(null);

      // pb_main: the program for a C caller, which expects EBX, ESI, EDI and EBP kept
      var export = this._asm.NewLabel("pb_main");
      this._asm.Bind(export);
      foreach (var register in (X86Reg[])[X86Reg.Bx, X86Reg.Si, X86Reg.Di, X86Reg.Bp])
        this._asm.Push(register);
      if (lowStack != null) {
        this._asm.Mov(this.Word, X86Reg.Bx, X86Reg.Sp);
        this.EnterLowStack(lowStack.Value);
        this._asm.Push(X86Reg.Bx);
        this._asm.Push(X86Reg.Bx);
      }
      this._asm.Mov(this.Word, X86Mem.At(this._stackTop), X86Reg.Sp);
      this._asm.Call(this._entries[main]);
      if (lowStack != null) {
        this._asm.Pop(X86Reg.Cx);
        this._asm.Mov(this.Word, X86Reg.Sp, X86Reg.Cx);
      }
      foreach (var register in (X86Reg[])[X86Reg.Bp, X86Reg.Di, X86Reg.Si, X86Reg.Bx])
        this._asm.Pop(register);
      this._asm.Ret();

      foreach (var function in defined)
        new FunctionGenerator(this, function).Generate();
      this.EmitProfileWriter();

      // ON ERROR RESUME NEXT arms this as its handler: a fault goes straight on with the next statement
      this._asm.Bind(this._resumeNextStub);
      if (this._resumesInProcedures)
        this.RestoreFaultedStatement();
      this._asm.JumpIndirect(X86Mem.At(this._faultNext));

      if (lowStack != null)
        this.PlaceLowStack(lowStack.Value);
      foreach (var (global, label) in this._globals) {
        if (this._asm.Labels.ContainsKey(label))
          continue; // already placed after a non-fallthrough code block, or in the data segment
        var size = this.SizeOf(global.ValueType) * global.Count;
        if (!global.HasConstantInitializer) {
          this._asm.Reserve(label, Math.Max(size, 1), 16);
          continue;
        }
        var bytes = new byte[Math.Max(size, global.Bytes?.Length ?? 0)];
        if (global.HasLookupTableInitializer)
          global.GetLookupTableInitializerLittleEndian().CopyTo(bytes, 0);
        else if (global.FloatingValues is { } floats)
          for (var i = 0; i < floats.Length; ++i)
            FloatBytes(global.ValueType, floats[i]).CopyTo(bytes, i * this.SizeOf(global.ValueType));
        else if (global.IntegerValues is not null)
          global.GetIntegerInitializerLittleEndian().CopyTo(bytes, 0);
        else if (global.ExtendedValues is not null)
          throw Decline($"global '{global.Name}' has an unsupported extended initializer");
        else
          global.Bytes!.CopyTo(bytes, 0);
        this._asm.DataBytes(label, bytes, 16);
      }
      this._asm.Reserve(this._returnArea, 16, 16);
      this._asm.Reserve(this._staging, this._stagingBytes, 16);
      this._asm.Reserve(this._controlWord, 4, 4);
      foreach (var cell in (X86Label[])[this._errorHandler, this._errorFrame, this._errorStack,
          this._statementStart, this._statementNext, this._faultStart, this._faultNext,
          this._exitFarTarget, this._exitFarFrame, this._exitFarStack, this._stackTop, this._processStack,
          .. this._resumesInProcedures ? [this._statementFrame, this._statementStack, this._faultFrame, this._faultStack]
            : Array.Empty<X86Label>()])
        this._asm.Reserve(cell, this.WordBytes, this.WordBytes);
      return new(this._asm, start, export) { OperatingSystem = operatingSystem };
    }

    /// <summary><c>exit(code)</c>: the code from memory, or zero.</summary>
    private void EmitExit(X86Mem? code) {
      this.FlushProfile();
      if (machine == X86Machine.Amd64) {
        if (code is { } place)
          this._asm.Mov(X86Width.Dword, X86Reg.Di, place);
        else
          this._asm.Alu(X86Alu.Xor, X86Width.Dword, X86Reg.Di, X86Reg.Di);
      } else {
        if (code is { } place)
          this._asm.Mov(X86Width.Dword, X86Reg.Bx, place);
        else
          this._asm.Alu(X86Alu.Xor, X86Width.Dword, X86Reg.Bx, X86Reg.Bx);
      }
      if (this.IsBsd)
        this.EmitBsdSystemCall(1, 1);
      else {
        this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, machine == X86Machine.Amd64 ? 231 : 1);
        this._asm.SystemCall();
      }
    }

    /// <summary>BSD system call, with portable negative errno and restored i386 stack.</summary>
    private void EmitBsdSystemCall(int number, int argumentCount) {
      if (machine == X86Machine.I386) {
        ReadOnlySpan<X86Reg> registers = [X86Reg.Bx, X86Reg.Cx, X86Reg.Dx];
        for (var i = argumentCount - 1; i >= 0; --i)
          this._asm.Push(registers[i]);
        // The kernel expects a C return address before the first argument.
        this._asm.Push(X86Reg.Ax);
      }
      this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, number);
      this._asm.SystemCall();
      var success = this._asm.NewLabel("bsd.syscall.success");
      this._asm.Jump(X86Cond.AboveOrEqual, success);
      this._asm.Unary(X86Unary.Neg, this.Word, X86Reg.Ax);
      this._asm.Bind(success);
      if (machine == X86Machine.I386)
        this._asm.AluImmediate(X86Alu.Add, X86Width.Dword, X86Reg.Sp, (argumentCount + 1) * 4);
    }

    private const int LowStackBytes = 8 << 20, GuardBytes = 4096;

    /// <summary>A DS is 64 KB; its variables take at most half of it, so that the main program's frame fits below them.</summary>
    private const int DataSegmentBytes = 1 << 16, DataSegmentVariableBytes = DataSegmentBytes / 2;

    /// <summary>The bytes of the program's own stack that hold variables, above where the stack starts.</summary>
    private int _lowStackVariableBytes;
    private List<(IrGlobalVariable Global, int Offset)> _dataSegmentVariables = [];
    private bool _addressesFitDword;
    private X86Label? _lowStack;

    /// <summary>
    /// The variables that go into the data segment's 64 KB with the stack, each at its offset above the
    /// point the stack starts at: smallest first, since what does not fit is out of PEEK's reach.
    /// </summary>
    private List<(IrGlobalVariable Global, int Offset)> DataSegmentVariables() {
      var placed = new List<(IrGlobalVariable, int)>();
      if (!module.AddressesDataBySegment)
        return placed;
      var at = 0;
      foreach (var (global, size) in module.Globals
          .Where(global => !global.HasConstantInitializer && !global.Name.StartsWith("rt", StringComparison.Ordinal))
          .Select(global => (Global: global, Size: Math.Max(1L, (long)this.SizeOf(global.ValueType) * global.Count)))
          .OrderBy(entry => entry.Size)) {
        if (at + size > DataSegmentVariableBytes)
          break;
        placed.Add((global, at));
        at = (at + (int)size + 15) / 16 * 16;
      }
      this._lowStackVariableBytes = at;
      return placed;
    }

    /// <summary>The program's own stack, with the data segment - when it has one - as its topmost 64 KB.</summary>
    private void PlaceLowStack(X86Label stack) {
      this._asm.Reserve(stack, LowStackBytes, module.AddressesDataBySegment ? DataSegmentBytes : 16);
      foreach (var (global, offset) in this._dataSegmentVariables)
        this._asm.ReserveWithin(this._globals[global], stack, LowStackBytes - this._lowStackVariableBytes + offset);
    }

    /// <summary>
    /// Whether the program keeps addresses in PB's four-byte pointers. The image and its heap sit
    /// below 4 GB; the stack x64 systems hand a process does not, so such a program runs on its own.
    /// </summary>
    private bool KeepsDwordAddresses(List<IrFunction> defined)
      => machine == X86Machine.Amd64 && defined.Any(function => function.Blocks.Any(block => block.Instructions.Any(
        instruction => instruction is IrCast { Op: IrCastOp.PtrToInt } cast && cast.Type.Equals(IrType.U32))));

    /// <summary>
    /// Moves to the program's own stack of the usual 8 MB, its lowest whole page closed to access so that
    /// running out faults as it does on the system's.
    /// </summary>
    private void EnterLowStack(X86Label stack) {
      var top = X86Mem.At(stack, LowStackBytes - this._lowStackVariableBytes);
      if (machine == X86Machine.I386) {
        this._asm.Mov(X86Width.Dword, X86Reg.Si, X86Reg.Bx);   // the caller's stack pointer is kept in EBX
        this._asm.Lea(X86Width.Dword, X86Reg.Bx, X86Mem.At(stack, GuardBytes - 1));
        this._asm.AluImmediate(X86Alu.And, X86Width.Dword, X86Reg.Bx, -GuardBytes);
        this._asm.Lea(X86Width.Dword, X86Reg.Sp, top);
        this._asm.MovImmediate(X86Width.Dword, X86Reg.Cx, GuardBytes);
        this._asm.Alu(X86Alu.Xor, X86Width.Dword, X86Reg.Dx, X86Reg.Dx);
        if (this.IsBsd)
          this.EmitBsdSystemCall(74, 3);
        else {
          this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, 125);
          this._asm.SystemCall();
        }
        this._asm.Mov(X86Width.Dword, X86Reg.Bx, X86Reg.Si);
        return;
      }
      if (this._addressesFitDword)
        this._asm.MovAddress32(X86Reg.Di, stack, GuardBytes - 1);   // the first whole page inside
      else
        this._asm.Lea(this.Word, X86Reg.Di, X86Mem.At(stack, GuardBytes - 1));
      this._asm.AluImmediate(X86Alu.And, this.Word, X86Reg.Di, -GuardBytes);
      this._asm.Lea(this.Word, X86Reg.Sp, top);
      this._asm.MovImmediate(X86Width.Dword, X86Reg.Si, GuardBytes);
      this._asm.Alu(X86Alu.Xor, X86Width.Dword, X86Reg.Dx, X86Reg.Dx);
      this._asm.MovImmediate(X86Width.Dword, X86Reg.Ax, this.IsBsd ? 74 : 10);   // mprotect(stack, page, PROT_NONE)
      this._asm.SystemCall();
    }

    /// <summary>The bytes a value of <paramref name="type"/> occupies in memory.</summary>
    public int SizeOf(IrType type) {
      if (type.IsFloat) {
        // an MBF cell is only ever copied here: MbfStorageConversion turned its conversions into calls
        if (type.IsMbf)
          return type.Bits / 8;
        return type.Bits switch { 32 => 4, 64 => 8, 80 => 10, _ => throw Decline($"{type} has no native lowering") };
      }
      // a far-heap pointer is DOS's; on a flat machine every pointer is the same width
      if (type.IsPointer)
        return this.WordBytes;
      if (type.IsInteger)
        return type.Bits switch {
          1 or 8 => 1,
          16 => 2,
          32 => 4,
          64 => 8,
          _ => throw Decline($"{type.Bits}-bit integers have no native lowering yet"),
        };
      if (type.IsVoid)
        return 0;
      throw Decline($"type {type} has no native lowering");
    }

    private static X87Format FormatOf(IrType type) => type.Bits switch {
      32 => X87Format.Single,
      64 => X87Format.Double,
      _ => X87Format.Extended,
    };

    private static byte[] FloatBytes(IrType type, double value) => type.Bits switch {
      32 => BitConverter.GetBytes((float)value),
      64 => BitConverter.GetBytes(value),
      _ => Float80Bytes(IrFloat80.FromDouble(value)),
    };

    private static byte[] Float80Bytes(IrFloat80 value) {
      var bytes = new byte[10];
      BitConverter.GetBytes(value.Significand).CopyTo(bytes, 0);
      BitConverter.GetBytes(value.SignExponent).CopyTo(bytes, 8);
      return bytes;
    }

    /// <summary>A float constant, in its format, in the data section - one copy per distinct bit pattern.</summary>
    private X86Label Constant(IrConstantFloat constant) {
      if (constant.Type.IsMbf)
        throw Decline("Microsoft Binary Format floats have no native lowering yet");
      var key = $"{constant.Type.Bits}:{constant.BitPatternKey()}";
      if (this._constants.TryGetValue(key, out var label))
        return label;
      label = this._asm.NewLabel("pb.float." + key);
      var bytes = constant.Type.Bits == 80 ? Float80Bytes(constant.Float80) : FloatBytes(constant.Type, constant.Value);
      this._asm.DataBytes(label, bytes, 16);
      this._constants.Add(key, label);
      return label;
    }

    /// <summary>
    /// A function's frame: arguments above the frame pointer, in the area the caller filled; every
    /// local and spilled SSA value below it, each aligned to its own size.
    /// </summary>
    private Frame LayOut(IrFunction function) {
      var frame = new Frame();
      var above = 2 * this.WordBytes;
      foreach (var parameter in function.Parameters) {
        frame.Places.Add(parameter, above);
        above += this.ArgumentSlot(parameter.Type);
      }
      var below = 0;
      void Add(IrValue value, int bytes) {
        var alignment = bytes >= 8 ? 8 : bytes >= 4 ? 4 : bytes >= 2 ? 2 : 1;
        below = (below + bytes + alignment - 1) / alignment * alignment;
        frame.Places.Add(value, -below);
      }
      var values = new List<IrInstruction>();
      foreach (var instruction in function.Blocks.SelectMany(block => block.Instructions)) {
        if (instruction is IrAlloca alloca)
          Add(alloca, Math.Max(1, this.SizeOf(alloca.Allocated) * alloca.Count));
        else if (!instruction.Type.IsVoid && (instruction is IrPhi || !instruction.HasNoUsers))
          values.Add(instruction);
      }
      // scratch for conversions through memory
      Add(frame.Scratch, 16);
      // a procedure that arms a handler keeps its caller's here, to put back when it returns
      if (function.KeepsCallersHandler)
        Add(frame.SavedHandler, 3 * this.WordBytes);
      // a function with a handler can resume anywhere, which no live range accounts for: one cell per value
      if (function.HasErrorHandler) {
        foreach (var value in values)
          Add(value, this.SizeOf(value.Type));
        frame.Size = (below + 15) / 16 * 16;
        return frame;
      }
      // the rest share cells between values never alive together (ValueLiveRanges): a value of b bytes,
      // aligned to its size, takes the lowest offset in the shared area no live value overlaps
      var floor = (below + 15) / 16 * 16;
      var ranges = ValueLiveRanges.Of(function, values);
      frame.Registers = FlatX86RegisterAllocator.Allocate(function, machine, ranges);
      var active = new List<(int End, int Offset, int Bytes)>();   // kept sorted by Offset
      var used = 0;
      foreach (var value in values.Where(value => !frame.Registers.ContainsKey(value))
          .OrderBy(value => ranges[value].Start)) {
        var (start, end) = ranges[value];
        active.RemoveAll(slot => slot.End < start);
        var size = this.SizeOf(value.Type);
        var alignment = size >= 8 ? 8 : size >= 4 ? 4 : size >= 2 ? 2 : 1;
        var bytes = (size + alignment - 1) / alignment * alignment;
        var offset = FrameSlotPacking.FirstFreeOffset(active, 0, bytes, alignment);
        FrameSlotPacking.Insert(active, (end, offset, bytes));
        frame.Places.Add(value, -(floor + offset + bytes));
        used = Math.Max(used, offset + bytes);
      }
      frame.Size = (floor + used + 15) / 16 * 16;
      return frame;
    }

    /// <summary>The stack bytes an argument of <paramref name="type"/> takes: its size, rounded up to a word.</summary>
    private int ArgumentSlot(IrType type) {
      var size = this.SizeOf(type);
      return (size + this.WordBytes - 1) / this.WordBytes * this.WordBytes;
    }

    /// <summary>One function's storage, as displacements from the frame pointer.</summary>
    private sealed class Frame {
      public Dictionary<IrValue, int> Places { get; } = [];
      public IReadOnlyDictionary<IrInstruction, X86Reg> Registers { get; set; }
        = new Dictionary<IrInstruction, X86Reg>();
      public IrValue Scratch { get; } = new IrUndef(IrType.I64);
      public IrValue SavedHandler { get; } = new IrUndef(IrType.I64);
      public int Size { get; set; }
    }
  }
}
