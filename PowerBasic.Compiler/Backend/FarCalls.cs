using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Backend;

/// <summary>
/// How the procedures of a program with more than one code segment call each other ($SEGMENT,
/// #891), after PBC 3.50's own model. Every procedure is a FAR one, left by <c>RETF n</c>: a caller
/// in its own segment enters it by <c>PUSH CS</c> and a near call, any other caller by a far call
/// through its vector, a dword in DGROUP. The runtime stays near, in the main segment: code in a far
/// segment reaches it through a bridge there, <c>CALL routine</c> and <c>RETF</c>, which the
/// runtime's register arguments make enough.
/// </summary>
/// <param name="Segment">The code segment being emitted: 0 is the main one.</param>
/// <param name="IsFarProcedure">The function being emitted is a procedure, which returns by RETF; false for the module body.</param>
/// <param name="SegmentOf">The code segment of a far procedure, by IR name; null for a near callee (the runtime).</param>
/// <param name="VectorOf">The far vector of a procedure, by IR name.</param>
/// <param name="BridgeOf">The main segment bridge to a near callee.</param>
public sealed record FarCalls(int Segment, bool IsFarProcedure, Func<string, int?> SegmentOf,
    Func<string, Mem> VectorOf, Func<Label, Label> BridgeOf);
