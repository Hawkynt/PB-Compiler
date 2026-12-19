namespace PowerBasic.Compiler.Semantics;

/// <summary>
/// Which <c>$ERROR</c> runtime traps are armed: BOUNDS (Error 9 on an out-of-range subscript),
/// NUMERIC (Error 6 when a FOR counter wraps), OVERFLOW (Error 6 when INTEGER/LONG arithmetic wraps)
/// and STACK (Error 201 from the procedure-entry headroom probe).
/// </summary>
public readonly record struct RuntimeChecks(bool Bounds, bool Numeric, bool Overflow, bool Stack);
