using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax.Ast;

namespace PowerBasic.Compiler.CodeGen;

/// <summary>
/// The link-time public a procedure is known by: its <c>ALIAS</c> when it has one, otherwise its name
/// decorated the way a C compiler of that calling convention spells the public (docs/LINKER.md).
///
/// <list type="table">
///   <item><term>BASIC</term><description><c>Name</c> - what every PB unit has always exported.</description></item>
///   <item><term>CDECL</term><description><c>_Name</c>, case preserved (Microsoft C/C++ 7.0 <c>cl.hlp</c>
///     "C Calling Convention (/Gd)"; Borland C++ 4.0 Programmer's Guide, Table 2.9).</description></item>
///   <item><term>STDCALL</term><description><c>_Name@N</c>, N the decimal count of argument bytes on the
///     stack. This is the Win32 Microsoft rule; Borland's Table 2.9 lists "No change" for its own
///     <c>__stdcall</c>, and no 16-bit DOS compiler in the toolchain set emits stdcall at all, so the
///     Microsoft form is the one chosen and an <c>ALIAS</c> covers the other.</description></item>
///   <item><term>PASCAL</term><description><c>NAME</c>, upper case, no prefix (Microsoft <c>cl.hlp</c>
///     "Pascal Calling Convention (/Gc)"; Borland Table 2.9 "Uppercase").</description></item>
///   <item><term>FASTCALL / MSFASTCALL / BCFASTCALL</term><description><c>@Name</c>, case preserved.
///     Microsoft C/C++ 7.0 <c>cl.hlp</c> "Calling Conventions (/Gr, /Gc, /Gd)": "leading @, and mixed
///     case" - the 16-bit compilers append no <c>@N</c> suffix, which is a later Win32 addition.
///     Borland C++ 3.1 User's Guide, Appendix A "Function naming": the compiler prefixes the name
///     with an @.</description></item>
///   <item><term>WATCALL</term><description><c>Name_</c>, a trailing underscore: Open Watcom C/C++
///     User's Guide, the default <c>"*_"</c> object-name pattern of the register convention.</description></item>
/// </list>
///
/// The case of <c>Name</c> is the case the procedure was declared with, because a foreign public is
/// matched case-sensitively; the linker's leading-underscore fallback still applies on top.
/// </summary>
internal static class ExternalNameDecoration {

  /// <summary>The public under which <paramref name="procedure"/> is imported or exported.</summary>
  public static string LinkName(ProcedureSymbol procedure) {
    ArgumentNullException.ThrowIfNull(procedure);
    return procedure.Alias ?? Decorate(procedure.CallConv, procedure.Name, StackArgumentBytes(procedure));
  }

  /// <summary>Decorates <paramref name="name"/> for <paramref name="convention"/>.</summary>
  public static string Decorate(CallConvention convention, string name, int stackArgumentBytes) => convention switch {
    CallConvention.Cdecl => "_" + name,
    CallConvention.Stdcall => $"_{name}@{stackArgumentBytes}",
    CallConvention.Pascal => name.ToUpperInvariant(),
    CallConvention.Fastcall or CallConvention.MsFastcall or CallConvention.BcFastcall => "@" + name,
    CallConvention.Watcall => name + "_",
    _ => name,
  };

  /// <summary>
  /// The bytes a STDCALL caller pushes: one word per BYREF argument (a near pointer) and the value's
  /// size rounded up to whole words for a BYVAL one - the same slots the routed call site pushes.
  /// </summary>
  private static int StackArgumentBytes(ProcedureSymbol procedure)
    => procedure.Parameters.Sum(parameter => parameter.ByVal ? Math.Max(2, (parameter.Type.Size + 1) & ~1) : 2);
}
