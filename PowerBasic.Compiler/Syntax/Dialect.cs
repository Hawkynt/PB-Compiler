namespace PowerBasic.Compiler.Syntax;

/// <summary>
/// Compiler dialect selected with <c>--dialect</c> (default <see cref="Pb35"/>).
/// Two ordered families share the value space: the Borland lineage (Turbo
/// Basic, PB's direct ancestor by the same author, sits below PB 2.0 so every
/// PB feature gate automatically excludes it) occupies values &lt; 100; the
/// Microsoft lineage (QuickBASIC and its BASIC PDS successor) starts at 100.
/// Ordinal comparisons are only meaningful within one family - cross-family
/// checks go through <see cref="DialectFacts"/>.
/// </summary>
public enum Dialect {
  Tb10 = 10,
  Tb11 = 11,
  Pb20 = 20,
  Pb21 = 21,
  Pb30 = 30,
  Pb31 = 31,
  Pb32 = 32,
  Pb35 = 35,
  /// <summary>
  /// The envisioned optimizing successor (docs/PB36.md). Today it is a strict
  /// superset of <see cref="Pb35"/> with byte-identical observable behavior that
  /// only switches the (now dialect-agnostic) optimizer on by default - i.e. a
  /// preset for "pb35 front-end + Optimize". It is kept as its own dialect on
  /// purpose: it is the planned home for genuinely new syntax and a richer
  /// runtime that WOULD make it a real language - e.g. <c>VAR</c>/<c>AUTO</c>
  /// type inference with fused declare+initialize, lambdas and expression-bodied
  /// members (VB.NET-style), EMS/XMS-backed heaps beyond 1 MB, a deterministic
  /// reference-counting GC, and additional data types. Those are future work;
  /// for now pb36 == optimized pb35.
  /// </summary>
  Pb36 = 36,
  /// <summary>BASICA - IBM's Advanced BASIC interpreter (Microsoft lineage, pre-QuickBASIC). Line-numbered, Microsoft Binary Format (MBF) floats. Verified against the genuine interpreter by output diff (not byte-identical EXE).</summary>
  Basica = 100,
  /// <summary>GW-BASIC - Microsoft's MS-DOS BASIC interpreter, language-identical to <see cref="Basica"/> (MBF floats, line numbers).</summary>
  Gw = 101,
  Qb10 = 110,
  Qb20 = 120,
  Qb30 = 130,
  Qb40 = 140,
  Qb45 = 145,
  /// <summary>QBasic - the interpreter shipped with MS-DOS 5.0+ (the QuickBASIC 4.5 environment minus the compiler/linker). Mostly the language surface of <see cref="Qb45"/>, excluding compiler/library-only features such as UEVENT; IEEE floats; cannot produce an EXE itself, so it is verified by interpreter output diff.</summary>
  Qbasic = 146,
  Pds70 = 170,
  Pds71 = 171,
}

/// <summary>BASIC product family; feature gating and runtime quirks route on it.</summary>
public enum DialectFamily {
  /// <summary>Turbo Basic and PowerBASIC (Bob Zale's lineage).</summary>
  Borland,
  /// <summary>QuickBASIC and BASIC PDS.</summary>
  Microsoft,
}

/// <summary>Version-gated language features (see docs/DIALECTS.md for the researched matrix).</summary>
public enum LanguageFeature {
  // PB 3.0
  InlineAsm,
  UnsignedTypes,
  QuadType,
  TypeUnion,
  HugeArrays,
  // PB 3.1
  TypedRadixLiterals,
  AliasClause,
  AnyParameter,
  UdtComparison,
  // PB 3.2
  Pointers,
  CodePointers,
  Ptr32Functions,
  IdentifierUnderscores,
  // PB 3.5
  AsciizType,
  ConcatOperator,
  ElseIfMeta,
  TrimFunction,
  RedimPreserve,
  IndexedPointers,
  StdInOut,
  SizeofFunction,
  ErrClear,
  RndRange,
  CvStartOffset,
  VirtualArrays,
  AscStatement,
  SetEof,
  ConsInOut,
  StringPtrInType,
  // PB 3.6 (new syntax, see docs/PB36-LANGUAGE.md)
  ExpressionBodiedProc,
  CompoundAssignment,
  DimInitializer,
  TernaryIf,
  ObjectInitializer,
  ShortCircuitOps,
  SubFunctionOverloading,
  ShiftRotateOps,
  PointerArithmetic,
  EnumType,
  WithBlock,
  ArenaRegions,
  DefaultParameters,
  NamedArguments,
  XmsEmsArrays,
  FromEndIndex,
  ArrayInitializer,
  NestedProcedures,
  Lambdas,
  ProcPointers,
  ForEach,
  StringInterpolation,
  TryCatch,
  Generators,
  TypeMethods,
  Generics,
  Defer,
  OperatorOverloading,
  Tuples,
  BitFields,
  TypeLayout,
  TypeAlias,
  StaticAssert,
  InOperator,
  StackArrays,
  ArraySlices,
  LazySequenceOperators,
  DiscriminatedUnions,
  ResourceEmbed,
  Contracts,
  CompileTimeReflection,
  NullableTypes,
  OutcomePropagation,
  WideIntegers,
  /// <summary>
  /// Integer <c>+ - *</c> and unary <c>-</c> computed exactly as integers, at a width that holds the
  /// exact result, and wrapped only where a narrower store takes it. PB 2.0-3.5 compute the same
  /// operators in SINGLE/DOUBLE, which rounds a 32-bit product and overflows a narrow store.
  /// </summary>
  ExactIntegerArithmetic,
  /// <summary>
  /// A QWORD or INT128..UINT512 count or position given to STRING$, SPACE$, LEFT$, RIGHT$, MID$ or
  /// INSTR is taken at its own width and saturated to the INTEGER range instead of truncated to its low
  /// word, so a count no string can hold raises "String too long" rather than wrapping to a short or
  /// empty string. The pb35 types keep their low word.
  /// </summary>
  SaturatingStringCounts,
  SizedTypeNames,
  WrappingQuadArithmetic,
  SegmentedPeekPoke,
  NullConditional,
  Events,
  UsingStatement,
  NoInline,

  // Statements the Borland line has always had and the Microsoft line never did. They are gated at
  // the OLDEST Borland dialect, so within that family they are simply always available; what the gate
  // buys is the other half - a feature absent from the Microsoft table is unavailable in every
  // Microsoft dialect, which is exactly the truth about these.
  IncrDecrStatements,
  DelayStatement,
  SharedTypeClause,
  ExtendedNumericTypes,
  PublicStorage,
  // The same shape, settled against the genuine compilers rather than the history books: PBC 3.0
  // and 3.5 compile all four cleanly, and BC 1.00 and 4.50 reject every one of them (each a Severe
  // Error against a control program that compiles with none). They were accepted in every dialect
  // here, BASICA included, until that was checked.
  EquateStatement,
  IterateStatement,
  LabeledLoopTransfers,
  ArraySortScan,
  BitStatements,
  /// <summary>The REPLACE ... WITH ... IN statement. BC answers it "Equal sign missing", reading REPLACE as a variable.</summary>
  ReplaceStatement,
  /// <summary>EXT storage declarations, which PBC 3.0 and 3.5 do not know - separated from <see cref="PublicStorage"/>, which they do.</summary>
  ExtStorage,
  /// <summary>LOCAL as a declaration inside a procedure. BC answers it "Statement unrecognizable".</summary>
  LocalStorage,
  OnLocalError,
  /// <summary>OPEN's LOCK SHARED. Microsoft spells that mode as a bare SHARED and answers the pair "Syntax error"; LOCK READ / WRITE are in both lineages.</summary>
  LockShared,

  // The other direction, which had nowhere to be recorded until the Borland table learned to say
  // "never": statements MICROSOFT has and Bob Zale's line does not. PBC 3.0 and 3.5 answer VIEW
  // PRINT and VIEW TEXT with "\"(\" expected" - their VIEW is the graphics viewport and nothing
  // else - PCOPY with "Undefined error", and DIM SHARED with "Variable expected" at the SHARED.
  ViewPrint,
  PCopy,
  DimShared,
  /// <summary>
  /// VIEW TEXT and $OPTION VIDEO, which NO oracle here accepts - not PBC 3.0 or 3.5, not BC 4.50, not BC
  /// 7.10. They are pinned at pb36 rather than removed, which is this compiler's own dialect and
  /// therefore a claim about nothing but itself; Turbo Basic cannot be asked, its oracle being
  /// IDE-only, so the history is not pinned any deeper than it was measured.
  /// </summary>
  ViewText,
  OptionVideo,

  /// <summary>
  /// <c>BYVAL</c> on a parameter of a procedure DEFINITION - <c>SUB S(BYVAL n%)</c>.
  ///
  /// Only the definition. Microsoft's BC accepts <c>DECLARE SUB Foo(BYVAL n%)</c>, because there
  /// BYVAL describes how a NON-BASIC routine is called, and rejects the same word in a SUB header
  /// with "Formal parameter specification illegal" - a BASIC procedure in that lineage takes its
  /// arguments by reference and there is no spelling that says otherwise. Both halves were read off
  /// BC 7.00 rather than inferred, which is why the gate is this narrow.
  /// </summary>
  ByValParameter,

  /// <summary>
  /// <c>CALL S(BYVAL x)</c>: a BYVAL override at the call site. QuickBASIC 1.00-3.00 have no such
  /// spelling; a copy is passed there by parenthesizing the variable.
  /// </summary>
  ByValArgument,

  /// <summary>
  /// The PB 3.0 machine-level wave: REG, and the SHIFT / ROTATE STATEMENTS. Not to be confused with
  /// <see cref="ShiftRotateOps"/>, which is the PB 3.6 operator spelling of the same idea
  /// (<c>x &lt;&lt; 1</c>) - the statement came fifteen years earlier.
  /// </summary>
  RegStatement,
  ShiftRotateStatements,

  /// <summary>
  /// <c>UNION</c> specifically. QuickBASIC 4.0 brought TYPE to the Microsoft line but never the
  /// overlapping variant, so the two share <see cref="TypeUnion"/> for the TYPE half and part company
  /// here - which is why the gate exists at all rather than TYPE and UNION being one feature.
  /// </summary>
  UnionType,

  /// <summary>
  /// The 32-bit LONG. This one is genuinely in both lineages but not from the beginning of either:
  /// Turbo Basic brought it to Bob Zale's line and carried it into PowerBASIC, and QuickBASIC brought
  /// it to Microsoft's - but BASICA and GW-BASIC have only INTEGER, SINGLE, DOUBLE and STRING, so
  /// DEFLNG is meaningless there.
  /// </summary>
  LongType,
  /// <summary>Named statement labels; BASICA/GW-BASIC accept numeric line labels only.</summary>
  NamedLabels,
  /// <summary>Multi-line IF / ELSEIF / END IF; BASICA/GW-BASIC have only single-line IF.</summary>
  BlockIf,
  /// <summary>DO / LOOP; BASICA/GW-BASIC use WHILE / WEND instead.</summary>
  DoLoop,
  /// <summary>SELECT CASE blocks, absent from BASICA/GW-BASIC.</summary>
  SelectCase,
  /// <summary>SUB/FUNCTION/DECLARE procedures, absent from BASICA/GW-BASIC.</summary>
  Procedures,
  /// <summary>Structured EXIT statements, absent from BASICA/GW-BASIC.</summary>
  ExitStatement,
  /// <summary>PowerBASIC/Turbo Basic's EXIT FAR extension, absent from the Microsoft line.</summary>
  ExitFar,
  /// <summary>PowerBASIC/Turbo Basic compiler metastatements such as $CPU.</summary>
  MetaStatements,
  /// <summary>QuickBASIC/PDS REM/apostrophe comment metacommands such as REM $INCLUDE.</summary>
  MicrosoftCommentMetaStatements,
  /// <summary>PB-Compiler's PB 3.6-only cross-dialect runtime directive.</summary>
  CompatMeta,
  /// <summary>The $DIM ALL / $DIM ARRAY declaration-discipline metastatement (PB 3.0; docs/DIALECTS.md).</summary>
  DimMetaStatement,
  /// <summary>PB 3.6 optimizer modes, 80486+ tiers, and CPU feature flags.</summary>
  ExtendedMetaArguments,
  /// <summary>User-defined event registration and control (UEVENT).</summary>
  UserEventTrapping,
  ForceInline,
  /// <summary>pb36: a FOR loop whose limit is its counter type's range end stops there instead of wrapping; unsigned counters count down.</summary>
  EdgeSafeForLoops,
  /// <summary>pb36: 64-bit integers print, convert and parse with every digit; HEX$/OCT$/BIN$ and PRINT USING work at the value's own width; BIT() of a QUAD reads all 64 bits.</summary>
  ExactIntegerText,
  /// <summary>pb36: the bit intrinsics POPCNT/ZEROCNT/LZCNT/TZCNT/LOCNT/TOCNT, PDEP/PEXT/BSWAP/BITREV/SHUFFLE, the sized converters CINT8/CQWD/CINT128..CUINT512 and the 64-bit and wider MKx$/CVx forms.</summary>
  BitIntrinsics,
}

/// <summary>
/// The single data-driven gating table: which dialect introduced which feature,
/// and the diagnostic text used when source needs a newer dialect.
/// </summary>
public static class DialectFacts {

  private static readonly Dictionary<LanguageFeature, (Dialect? Min, string What)> _gates = new() {
    [LanguageFeature.InlineAsm] = (Dialect.Pb30, "inline assembler ('!' statements)"),
    [LanguageFeature.UnsignedTypes] = (Dialect.Pb30, "unsigned types (BYTE/WORD/DWORD, '?'/'??'/'???' suffixes)"),
    [LanguageFeature.QuadType] = (Dialect.Pb30, "QUAD (64-bit) type ('&&' suffix)"),
    [LanguageFeature.TypeUnion] = (Dialect.Pb30, "TYPE/UNION user-defined types"),
    [LanguageFeature.HugeArrays] = (Dialect.Pb30, "HUGE arrays"),
    [LanguageFeature.TypedRadixLiterals] = (Dialect.Pb31, "type suffix on a radix literal"),
    [LanguageFeature.AliasClause] = (Dialect.Pb31, "ALIAS clause"),
    [LanguageFeature.AnyParameter] = (Dialect.Pb31, "ANY parameter type"),
    [LanguageFeature.UdtComparison] = (Dialect.Pb31, "whole-value TYPE/UNION comparison"),
    [LanguageFeature.Pointers] = (Dialect.Pb32, "data pointers (PTR types, '@' dereference)"),
    [LanguageFeature.CodePointers] = (Dialect.Pb32, "code pointers (CALL/GOTO/GOSUB DWORD)"),
    [LanguageFeature.Ptr32Functions] = (Dialect.Pb32, "VARPTR32/STRPTR32/CODEPTR32"),
    [LanguageFeature.IdentifierUnderscores] = (Dialect.Pb32, "underscores in identifiers and labels"),
    [LanguageFeature.AsciizType] = (Dialect.Pb35, "ASCIIZ strings"),
    [LanguageFeature.ConcatOperator] = (Dialect.Pb35, "'&' string concatenation operator"),
    [LanguageFeature.ElseIfMeta] = (Dialect.Pb35, "$ELSEIF metastatement"),
    [LanguageFeature.TrimFunction] = (Dialect.Pb35, "TRIM$"),
    [LanguageFeature.RedimPreserve] = (Dialect.Pb35, "REDIM PRESERVE"),
    [LanguageFeature.IndexedPointers] = (Dialect.Pb35, "indexed pointer dereference '@p[i]'"),
    [LanguageFeature.StdInOut] = (Dialect.Pb35, "STDIN/STDOUT"),
    [LanguageFeature.SizeofFunction] = (Dialect.Pb35, "SIZEOF"),
    [LanguageFeature.ErrClear] = (Dialect.Pb35, "ERRCLEAR"),
    [LanguageFeature.RndRange] = (Dialect.Pb35, "RND(a, z) range form"),
    [LanguageFeature.CvStartOffset] = (Dialect.Pb35, "CVx start offset"),
    [LanguageFeature.VirtualArrays] = (Dialect.Pb35, "VIRTUAL arrays"),
    [LanguageFeature.AscStatement] = (Dialect.Pb35, "ASC statement"),
    [LanguageFeature.SetEof] = (Dialect.Pb35, "SETEOF"),
    [LanguageFeature.ConsInOut] = (Dialect.Pb35, "CONSIN/CONSOUT"),
    [LanguageFeature.StringPtrInType] = (Dialect.Pb35, "STRING PTR fields inside TYPE/UNION"),
    [LanguageFeature.ExpressionBodiedProc] = (Dialect.Pb36, "expression-bodied FUNCTION ('= expression' single-expression body)"),
    [LanguageFeature.CompoundAssignment] = (Dialect.Pb36, "compound assignment operators (+=, -=, *=, /=, \\=, ^=, &=, <<=, >>=, >>>=, <<>=, <>>=)"),
    [LanguageFeature.DimInitializer] = (Dialect.Pb36, "DIM with initializer ('DIM x = value' / 'DIM x AS type = value')"),
    [LanguageFeature.TernaryIf] = (Dialect.Pb36, "ternary IF() operator ('IF(condition, trueValue, falseValue)')"),
    [LanguageFeature.ObjectInitializer] = (Dialect.Pb36, "object initializer ('NEW type { .field = value }')"),
    [LanguageFeature.ShortCircuitOps] = (Dialect.Pb36, "short-circuit operators (ANDALSO / ORELSE)"),
    [LanguageFeature.SubFunctionOverloading] = (Dialect.Pb36, "SUB/FUNCTION overloading (same name, different signature)"),
    [LanguageFeature.ShiftRotateOps] = (Dialect.Pb36, "shift/rotate operators (<<, >>, >>>, <<>, <>>)"),
    [LanguageFeature.PointerArithmetic] = (Dialect.Pb36, "scaled pointer arithmetic (ptr +* index / ptr -* index)"),
    [LanguageFeature.EnumType] = (Dialect.Pb36, "ENUM declarations"),
    [LanguageFeature.WithBlock] = (Dialect.Pb36, "WITH ... END WITH blocks"),
    [LanguageFeature.ArenaRegions] = (Dialect.Pb36, "ARENA ... END ARENA region allocation"),
    [LanguageFeature.DefaultParameters] = (Dialect.Pb36, "default parameter values ('param AS type = value')"),
    [LanguageFeature.NamedArguments] = (Dialect.Pb36, "named arguments ('name := value')"),
    [LanguageFeature.XmsEmsArrays] = (Dialect.Pb36, "XMS/EMS arrays ('DIM XMS/EMS a(...)')"),
    [LanguageFeature.FromEndIndex] = (Dialect.Pb36, "from-end array index ('arr(^n)')"),
    [LanguageFeature.ArrayInitializer] = (Dialect.Pb36, "collection literal ('{ v1, v2, lo TO hi, ..arr }')"),
    [LanguageFeature.NestedProcedures] = (Dialect.Pb36, "nested local SUB/FUNCTION (with stack capture of outer locals)"),
    [LanguageFeature.Lambdas] = (Dialect.Pb36, "inline lambdas ('FUNCTION(params) = expr', 'SUB(params) statement')"),
    [LanguageFeature.ProcPointers] = (Dialect.Pb36, "typed procedure pointers ('DIM f AS FUNCTION(types) AS type')"),
    [LanguageFeature.ForEach] = (Dialect.Pb36, "FOR EACH ... IN (array, slice or generator)"),
    [LanguageFeature.StringInterpolation] = (Dialect.Pb36, "interpolated string ('$\"text {expr} {expr:fmt}\"')"),
    [LanguageFeature.TryCatch] = (Dialect.Pb36, "structured exception handling (TRY / CATCH / FINALLY / END TRY)"),
    [LanguageFeature.Generators] = (Dialect.Pb36, "generators (YIELD)"),
    [LanguageFeature.TypeMethods] = (Dialect.Pb36, "TYPE methods/properties (SUB / FUNCTION / PROPERTY members)"),
    [LanguageFeature.Generics] = (Dialect.Pb36, "compile-time generics ('TYPE Name OF T' / 'AS Name OF type')"),
    [LanguageFeature.Defer] = (Dialect.Pb36, "DEFER statement (runs on block exit)"),
    [LanguageFeature.OperatorOverloading] = (Dialect.Pb36, "OPERATOR overloading inside a TYPE"),
    [LanguageFeature.Tuples] = (Dialect.Pb36, "tuples / multiple return values ('AS (T1, T2)', 'a, b = f()')"),
    [LanguageFeature.BitFields] = (Dialect.Pb36, "bit-field TYPE members ('field AS BIT * n')"),
    [LanguageFeature.TypeLayout] = (Dialect.Pb36, "TYPE layout control ('TYPE Name PACKED | ALIGN n | SIZE n', 'field AS T AT offset')"),
    [LanguageFeature.TypeAlias] = (Dialect.Pb36, "type alias ('TYPE Name AS type')"),
    [LanguageFeature.StaticAssert] = (Dialect.Pb36, "compile-time assertion ('$ASSERT cond [, \"message\"]')"),
    [LanguageFeature.InOperator] = (Dialect.Pb36, "membership test ('x IN lo TO hi', 'x IN {a, b, lo TO hi}')"),
    [LanguageFeature.StackArrays] = (Dialect.Pb36, "stack arrays ('DIM STACK a(1 TO n) AS T' - frame-resident, reentrant)"),
    [LanguageFeature.ArraySlices] = (Dialect.Pb36, "array slices ('b() = a(lo TO hi)', 'FOR EACH v IN a(lo TO hi)' - bounds omissible or from-end ^n)"),
    [LanguageFeature.LazySequenceOperators] = (Dialect.Pb36, "lazy sequence operators (MAP/FILTER/TAKE/REDUCE)"),
    [LanguageFeature.DiscriminatedUnions] = (Dialect.Pb36, "discriminated unions ('UNION Name / CASE Tag / fields... / END UNION' with IS pattern tests)"),
    [LanguageFeature.ResourceEmbed] = (Dialect.Pb36, "embedded binary resource ('$RESOURCE name, \"file\"')"),
    [LanguageFeature.Contracts] = (Dialect.Pb36, "contracts ('REQUIRE cond [, \"msg\"]' - checked at run time unless $ERROR CONTRACTS OFF)"),
    [LanguageFeature.CompileTimeReflection] = (Dialect.Pb36, "compile-time reflection (TYPEOF$/FIELDCOUNT/FIELDNAME$/FIELDOFFSET/FIELDSIZE, SIZEOF of a type name)"),
    [LanguageFeature.OutcomePropagation] = (Dialect.Pb36, "Outcome result propagation ('PROPAGATE(expression)')"),
    [LanguageFeature.NullableTypes] = (Dialect.Pb36, "nullable types ('AS T?', NOTHING, the '??' null-coalescing operator)"),
    [LanguageFeature.WideIntegers] = (Dialect.Pb36, "wide integer types (INT128/256/512, UINT128/256/512 - emulated multi-word)"),
    [LanguageFeature.ExactIntegerArithmetic] = (Dialect.Pb36, "exact integer arithmetic (integer '+ - *' computed as integers, wrapped at the store)"),
    [LanguageFeature.SaturatingStringCounts] = (Dialect.Pb36, "QWORD and wide string counts (a QWORD or INT128..UINT512 STRING$/SPACE$/LEFT$/RIGHT$/MID$/INSTR count saturates instead of wrapping: too long a string raises Error 15)"),
    [LanguageFeature.SizedTypeNames] = (Dialect.Pb36, "sized type names (INT8/INT16/INT32/INT64, UINT8/UINT16/UINT32/UINT64, QWORD - explicit-width spellings of the existing types)"),
    [LanguageFeature.WrappingQuadArithmetic] = (Dialect.Pb36, "QUAD/INT64 '+', '-' and '*' wrap modulo 2^64 on every target (the x86-16 x87 path stored the integer indefinite on overflow)"),
    [LanguageFeature.SegmentedPeekPoke] = (Dialect.Pb36, "segmented PEEK/POKE ('POKE seg:offset, val' / 'PEEK(seg:offset)')"),
    [LanguageFeature.NullConditional] = (Dialect.Pb36, "null-conditional access ('obj?.field', 'arr?[i]')"),
    [LanguageFeature.Events] = (Dialect.Pb36, "events ('EVENT name AS delegate', 'name += handler', raised by invoking 'name(args)')"),
    [LanguageFeature.UsingStatement] = (Dialect.Pb36, "USING statement ('USING v AS Type' - Dispose runs on scope exit)"),
    [LanguageFeature.NoInline] = (Dialect.Pb36, "NOINLINE procedure modifier ('SUB Name(...) NOINLINE' - the optimizer keeps a real call)"),
    [LanguageFeature.ForceInline] = (Dialect.Pb36, "FORCEINLINE procedure modifier ('SUB Name(...) FORCEINLINE' - bypasses the inlining heuristic)"),
    [LanguageFeature.EdgeSafeForLoops] = (Dialect.Pb36, "FOR loops that end at their counter type's range edge and count unsigned counters down"),
    [LanguageFeature.ExactIntegerText] = (Dialect.Pb36, "exact 64-bit integer text (PRINT/STR$/WRITE/VAL/INPUT) and radix/USING text at the value's own width; BIT() of a QUAD reads all 64 bits"),
    [LanguageFeature.BitIntrinsics] = (Dialect.Pb36, "bit intrinsics (POPCNT/ZEROCNT/LZCNT/TZCNT/LOCNT/TOCNT, PDEP/PEXT/BSWAP/BITREV/SHUFFLE, CINT8/CQWD/CINT128..CUINT512, MKQ$/CVQ, MKQWD$/CVQWD, MKBITS$/CVBITS)"),
    [LanguageFeature.IncrDecrStatements] = (Dialect.Tb10, "INCR / DECR"),
    [LanguageFeature.DelayStatement] = (Dialect.Tb10, "DELAY"),
    [LanguageFeature.SharedTypeClause] = (Dialect.Tb10, "SHARED / STATIC inside a DIM type clause ('DIM x AS SHARED type')"),
    [LanguageFeature.ExtendedNumericTypes] = (Dialect.Tb10, "the extended numeric types (EXT / FIX / BCD / FLEX)"),
    [LanguageFeature.PublicStorage] = (Dialect.Tb10, "PUBLIC storage declarations"),
    [LanguageFeature.EquateStatement] = (Dialect.Tb10, "the equate statement ('%name = value')"),
    [LanguageFeature.IterateStatement] = (Dialect.Tb10, "ITERATE"),
    [LanguageFeature.LabeledLoopTransfers] = (Dialect.Pb36, "labeled ITERATE / EXIT"),
    [LanguageFeature.ArraySortScan] = (Dialect.Tb10, "the ARRAY SORT / ARRAY SCAN statements"),
    [LanguageFeature.BitStatements] = (Dialect.Tb10, "the BIT SET / BIT RESET / BIT TOGGLE statements"),
    [LanguageFeature.ByValParameter] = (Dialect.Tb10, "a BYVAL parameter in a procedure definition"),
    [LanguageFeature.ByValArgument] = (Dialect.Tb10, "a BYVAL argument in a call"),
    // The precise Borland version floor remains unverified.
    [LanguageFeature.UserEventTrapping] = (Dialect.Tb10, "UEVENT event trapping"),
    [LanguageFeature.ReplaceStatement] = (Dialect.Tb10, "the REPLACE ... WITH ... IN statement"),
    // EXT parts company with PUBLIC, which it used to share a gate with: PBC 3.0 and 3.5 accept
    // PUBLIC p% and answer EXT e% with "Undefined SUB/FUNCTION reference" - they do not know the
    // word, and read it as a call. Turbo Basic cannot be asked here (its oracle is IDE-only and
    // needs a display), so the claim is pinned no further back than the dialect that does have it.
    [LanguageFeature.ExtStorage] = (Dialect.Pb36, "EXT storage declarations"),
    [LanguageFeature.LocalStorage] = (Dialect.Tb10, "LOCAL declarations"),
    // PBC 3.0 and 3.5 take it; PB 2.1 has no command line to ask
    [LanguageFeature.OnLocalError] = (Dialect.Pb30, "ON LOCAL ERROR"),
    [LanguageFeature.LockShared] = (Dialect.Tb10, "OPEN's LOCK SHARED (Microsoft spells that mode as a bare SHARED)"),
    [LanguageFeature.ViewPrint] = (null, "VIEW PRINT"),
    [LanguageFeature.PCopy] = (null, "PCOPY"),
    [LanguageFeature.DimShared] = (null, "DIM SHARED (the Microsoft spelling; PowerBASIC writes DIM x AS SHARED t)"),
    [LanguageFeature.ViewText] = (Dialect.Pb36, "VIEW TEXT"),
    [LanguageFeature.OptionVideo] = (Dialect.Pb36, "$OPTION VIDEO"),
    [LanguageFeature.RegStatement] = (Dialect.Pb30, "the REG statement"),
    [LanguageFeature.ShiftRotateStatements] = (Dialect.Pb30, "the SHIFT / ROTATE statements"),
    [LanguageFeature.UnionType] = (Dialect.Pb30, "UNION (the overlapping variant of TYPE)"),
    [LanguageFeature.LongType] = (Dialect.Tb10, "LONG (32-bit) type"),
    [LanguageFeature.NamedLabels] = (Dialect.Tb10, "named labels"),
    [LanguageFeature.BlockIf] = (Dialect.Tb10, "multi-line IF blocks"),
    [LanguageFeature.DoLoop] = (Dialect.Tb10, "DO / LOOP"),
    [LanguageFeature.SelectCase] = (Dialect.Tb10, "SELECT CASE"),
    [LanguageFeature.Procedures] = (Dialect.Tb10, "SUB/FUNCTION procedures"),
    [LanguageFeature.ExitStatement] = (Dialect.Tb10, "EXIT statements"),
    [LanguageFeature.ExitFar] = (Dialect.Tb10, "EXIT FAR"),
    [LanguageFeature.MetaStatements] = (Dialect.Tb10, "compiler metastatements"),
    // The Borland minimum is unused: the lexer only recognizes this syntax in the Microsoft family.
    [LanguageFeature.MicrosoftCommentMetaStatements] = (Dialect.Pb36, "REM/apostrophe comment metacommands"),
    // pb35, not pb36: $COMPAT is what the DECOMPILER emits so that a cross-family program recompiles
    // under --dialect pb35 with its own runtime semantics - "un-parses back to compile-clean PB 3.5"
    // is the contract, and roundtrip-check.sh recompiles at pb35 exactly. Gating it at pb36 made
    // BasicWriter's own output uncompilable by the gate that checks it (28 of the corpus failed).
    // pb35, and genuine PBC 3.50 answers it "Error 418: Statement expected" - which is not a
    // disagreement to fix but the definition of the thing: $COMPAT is THIS compiler's own directive,
    // written by the decompiler so that a cross-family program recompiles with its source dialect's
    // runtime, and the recompile is pb35 (scripts/roundtrip-check.sh). Gating it to pb36 made every
    // round trip of a qb/tb/pds program fail to rebuild. It is excluded from the oracle probes
    // instead, because a vintage compiler has nothing to say about a directive it never had.
    [LanguageFeature.CompatMeta] = (Dialect.Pb35, "$COMPAT metastatement"),
    // PB 3.0 per docs/DIALECTS.md, which lists "$DIM ALL/ARRAY" among that release's additions. The
    // argument was already validated; nothing checked the dialect, so Turbo Basic took it too.
    [LanguageFeature.DimMetaStatement] = (Dialect.Pb30, "the $DIM ALL / $DIM ARRAY metastatement"),
    [LanguageFeature.ExtendedMetaArguments] = (Dialect.Pb36, "extended metastatement arguments and 80486+ CPU tiers"),
  };

  /// <summary>Version-gated intrinsic functions (checked by the binder at call sites).</summary>
  private static readonly Dictionary<string, LanguageFeature> _intrinsicGates = new(StringComparer.OrdinalIgnoreCase) {
    ["TRIM$"] = LanguageFeature.TrimFunction,
    ["SIZEOF"] = LanguageFeature.SizeofFunction,
    ["ERRCLEAR"] = LanguageFeature.ErrClear,
    ["CONSIN"] = LanguageFeature.ConsInOut,
    ["CONSOUT"] = LanguageFeature.ConsInOut,
    ["VARPTR32"] = LanguageFeature.Ptr32Functions,
    ["STRPTR32"] = LanguageFeature.Ptr32Functions,
    ["CODEPTR32"] = LanguageFeature.Ptr32Functions,
    ["POPCNT"] = LanguageFeature.BitIntrinsics, ["ZEROCNT"] = LanguageFeature.BitIntrinsics,
    ["LZCNT"] = LanguageFeature.BitIntrinsics, ["TZCNT"] = LanguageFeature.BitIntrinsics,
    ["LOCNT"] = LanguageFeature.BitIntrinsics, ["TOCNT"] = LanguageFeature.BitIntrinsics,
    ["PDEP"] = LanguageFeature.BitIntrinsics, ["PEXT"] = LanguageFeature.BitIntrinsics,
    ["BSWAP"] = LanguageFeature.BitIntrinsics, ["BITREV"] = LanguageFeature.BitIntrinsics,
    ["SHUFFLE"] = LanguageFeature.BitIntrinsics,
    ["CINT8"] = LanguageFeature.BitIntrinsics, ["CQWD"] = LanguageFeature.BitIntrinsics,
    ["CINT128"] = LanguageFeature.BitIntrinsics, ["CINT256"] = LanguageFeature.BitIntrinsics,
    ["CINT512"] = LanguageFeature.BitIntrinsics, ["CUINT128"] = LanguageFeature.BitIntrinsics,
    ["CUINT256"] = LanguageFeature.BitIntrinsics, ["CUINT512"] = LanguageFeature.BitIntrinsics,
    ["MKQ$"] = LanguageFeature.BitIntrinsics, ["CVQ"] = LanguageFeature.BitIntrinsics,
    ["MKQWD$"] = LanguageFeature.BitIntrinsics, ["CVQWD"] = LanguageFeature.BitIntrinsics,
    ["MKBITS$"] = LanguageFeature.BitIntrinsics, ["CVBITS"] = LanguageFeature.BitIntrinsics,
  };

  /// <summary>
  /// Features the Microsoft lineage provides, with the QB/PDS version that
  /// introduced them. A feature absent here is Borland-only and unavailable in
  /// every Microsoft dialect (and vice versa for the PB gate table).
  /// </summary>
  private static readonly Dictionary<LanguageFeature, Dialect> _microsoftGates = new() {
    [LanguageFeature.TypeUnion] = Dialect.Qb40,        // TYPE...END TYPE (QB has no UNION; the binder rejects UNION separately)
    // 7.1, not 7.0: BC 7.00 reads PRESERVE as the array's name and asks for the "(" that should
    // follow it; BC 7.10 compiles it. Plain QuickBASIC REDIM never preserves anything.
    [LanguageFeature.RedimPreserve] = Dialect.Pds71,
    // QB 4.00, not 1.00: BASCOM 1.00, QB 2.00 and QB 3.00 take CLNG, CVL and MKL$ as plain variable
    // names (#900) - LONG, its & suffix and its built-ins all arrive with 4.00. BASICA and GW-BASIC
    // never had it.
    [LanguageFeature.LongType] = Dialect.Qb40,
    [LanguageFeature.NamedLabels] = Dialect.Qb10,
    [LanguageFeature.BlockIf] = Dialect.Qb10,
    [LanguageFeature.DoLoop] = Dialect.Qb10,
    [LanguageFeature.SelectCase] = Dialect.Qb10,
    [LanguageFeature.Procedures] = Dialect.Qb10,
    [LanguageFeature.ExitStatement] = Dialect.Qb10,
    [LanguageFeature.MicrosoftCommentMetaStatements] = Dialect.Qb10,
    // BC 7.00 answers a BYVAL parameter on a definition with "Formal parameter specification
    // illegal" and BC 7.10 compiles it - the boundary is between the two PDS releases, which is
    // where the oracles put it rather than where the manuals were consulted.
    [LanguageFeature.ByValParameter] = Dialect.Pds71,
    // BASCOM 1.00 answers CALL S(BYVAL X!) with a syntax error and QB 3.00 with "Missing right
    // parenthesis": before 4.00 a copy is passed by parenthesizing the variable, CALL S((X!)).
    [LanguageFeature.ByValArgument] = Dialect.Qb40,
    // Microsoft KB Q33488: introduced in 4.00b (represented by qb40).
    [LanguageFeature.UserEventTrapping] = Dialect.Qb40,
    [LanguageFeature.ViewPrint] = Dialect.Qb10,
    [LanguageFeature.PCopy] = Dialect.Qb10,
    [LanguageFeature.DimShared] = Dialect.Qb10,
  };

  /// <summary>Human-readable dialect name, e.g. "PB 3.5", "TB 1.1", "QB 4.5", "PDS 7.1", "GW-BASIC".</summary>
  public static string DisplayName(this Dialect dialect) {
    switch (dialect) {
      case Dialect.Basica: return "BASICA";
      case Dialect.Gw: return "GW-BASIC";
      case Dialect.Qbasic: return "QBasic";
    }
    var v = (int)dialect % 100;
    var prefix = dialect.Family() == DialectFamily.Microsoft
      ? dialect >= Dialect.Pds70 ? "PDS" : "QB"
      : dialect.IsTurboBasic() ? "TB" : "PB";
    return $"{prefix} {v / 10}.{v % 10}";
  }

  /// <summary>The canonical lowercase token for a dialect (the <c>--dialect</c> / <c>$COMPAT</c> spelling); the inverse of <see cref="TryParse"/>.</summary>
  public static string CanonicalName(this Dialect dialect) => dialect switch {
    Dialect.Basica => "basica", Dialect.Gw => "gw", Dialect.Qbasic => "qbasic",
    _ => (dialect.Family() == DialectFamily.Microsoft
        ? dialect >= Dialect.Pds70 ? "pds" : "qb"
        : dialect.IsTurboBasic() ? "tb" : "pb") + ((int)dialect % 100),
  };

  /// <summary>Parses a dialect token (<c>tb11</c>, <c>qb45</c>, <c>pds70</c>, <c>pb35</c>, ...); the inverse of <see cref="CanonicalName"/>.</summary>
  public static bool TryParse(string name, out Dialect dialect) {
    switch (name.Trim().ToLowerInvariant()) {
      case "basica": dialect = Dialect.Basica; return true;
      case "gw": case "gwbasic": dialect = Dialect.Gw; return true;
      case "qbasic": dialect = Dialect.Qbasic; return true;
      case "qb10": dialect = Dialect.Qb10; return true;
      case "qb20": dialect = Dialect.Qb20; return true;
      case "qb30": dialect = Dialect.Qb30; return true;
      case "qb40": dialect = Dialect.Qb40; return true;
      case "qb45": dialect = Dialect.Qb45; return true;
      case "pds70": dialect = Dialect.Pds70; return true;
      case "pds71": dialect = Dialect.Pds71; return true;
      case "tb10": dialect = Dialect.Tb10; return true;
      case "tb11": dialect = Dialect.Tb11; return true;
      case "pb20": dialect = Dialect.Pb20; return true;
      case "pb21": dialect = Dialect.Pb21; return true;
      case "pb30": dialect = Dialect.Pb30; return true;
      case "pb31": dialect = Dialect.Pb31; return true;
      case "pb32": dialect = Dialect.Pb32; return true;
      case "pb35": dialect = Dialect.Pb35; return true;
      case "pb36": dialect = Dialect.Pb36; return true;
      default: dialect = Dialect.Pb35; return false;
    }
  }

  /// <summary>The classic Microsoft BASIC interpreters (BASICA / GW-BASIC / QBasic): they ship no compiler, so they are oracle-verified by output diff rather than a byte-identical EXE.</summary>
  public static bool IsInterpreter(this Dialect dialect)
    => dialect is Dialect.Basica or Dialect.Gw or Dialect.Qbasic;

  /// <summary>BASICA / GW-BASIC: the line-numbered MBF-float interpreters (language-identical; pre-QuickBASIC).</summary>
  public static bool IsGwBasica(this Dialect dialect)
    => dialect is Dialect.Basica or Dialect.Gw;

  /// <summary>The MBF storage used by the interpreters and default QuickBASIC compilers before 4.0.</summary>
  public static bool HasMbfStorage(this Dialect dialect)
    => dialect is Dialect.Basica or Dialect.Gw or Dialect.Qb10 or Dialect.Qb20 or Dialect.Qb30;

  /// <summary>Turbo Basic 1.x - Borland's PB predecessor (16-digit double-everything runtime).</summary>
  public static bool IsTurboBasic(this Dialect dialect) => dialect <= Dialect.Tb11;

  /// <summary>
  /// QB 1.0-3.0 share the BASCOM runtime heritage: half-away-from-zero
  /// float-to-integer rounding and a CP/M-style ^Z terminating sequential
  /// output (oracle-verified identical across all three).
  /// </summary>
  public static bool IsBascomRuntime(this Dialect dialect)
    => dialect.Family() == DialectFamily.Microsoft && dialect < Dialect.Qb40;

  /// <summary>Product family - ordinal dialect comparisons are only valid within one family. The Microsoft lineage occupies values &gt;= 100 (the interpreters BASICA/GW-BASIC sit below QB 1.0).</summary>
  public static DialectFamily Family(this Dialect dialect)
    => (int)dialect >= 100 ? DialectFamily.Microsoft : DialectFamily.Borland;

  /// <summary>True for a Borland-lineage dialect of at least <paramref name="min"/> (false for every Microsoft dialect).</summary>
  public static bool IsPbAtLeast(this Dialect dialect, Dialect min)
    => dialect.Family() == DialectFamily.Borland && dialect >= min;

  /// <summary>Lowest Borland-lineage dialect providing <paramref name="feature"/>; null when that lineage never had it.</summary>
  public static Dialect? MinimumDialect(LanguageFeature feature) => _gates[feature].Min;

  /// <summary>
  /// A null minimum in either table means the family never had the feature, which is how a
  /// Microsoft-only statement is spelled: the Microsoft table says a version and the Borland one
  /// says nothing. Until VIEW PRINT, PCOPY and DIM SHARED were measured, only the other direction
  /// could be expressed - the Borland table was indexed unconditionally - so a statement Bob Zale's
  /// compilers do not have had nowhere to be recorded and was quietly accepted everywhere.
  /// </summary>
  public static bool IsAvailable(LanguageFeature feature, Dialect dialect)
    => dialect.Family() == DialectFamily.Microsoft
      ? !(feature == LanguageFeature.UserEventTrapping && dialect == Dialect.Qbasic)
        && _microsoftGates.TryGetValue(feature, out var min) && dialect >= min
      : _gates[feature].Min is { } borland && dialect >= borland;

  /// <summary>Diagnostic text: "X requires PowerBASIC 3.2 (current dialect: PB 3.0)".</summary>
  public static string RequirementMessage(LanguageFeature feature, Dialect dialect) {
    var (min, what) = _gates[feature];
    if (feature == LanguageFeature.UserEventTrapping && dialect == Dialect.Qbasic)
      return $"{what} is not available in QBasic";
    if (dialect.Family() == DialectFamily.Microsoft)
      return _microsoftGates.TryGetValue(feature, out var msMin)
        ? $"{what} requires {msMin.DisplayName()} (current dialect: {dialect.DisplayName()})"
        : $"{what} is not available in the Microsoft BASIC family (current dialect: {dialect.DisplayName()})";
    return min is { } pb
      ? $"{what} requires PowerBASIC {(int)pb / 10}.{(int)pb % 10} (current dialect: {dialect.DisplayName()})"
      : $"{what} is not available in the PowerBASIC / Turbo Basic family (current dialect: {dialect.DisplayName()})";
  }

  /// <summary>
  /// The names of the built-in function catalog (<c>Semantics.Intrinsics</c>) that the Microsoft lineage
  /// reserves, each with the first release that does. Measured rather than read from manuals: every
  /// catalog name was assigned to as a plain variable (<c>NAME = 1</c>, <c>NAME$ = "A"</c>) and compiled
  /// by genuine BASCOM 1.00, QB 3.00, BC 4.00, BC 4.50, BC 7.00 and BC 7.10, and run by GW-BASIC 3.23
  /// under ON ERROR; a line the original refused names one of its built-ins. QB 2.00 prints no listing
  /// to redirect and sits between two identical answers. Four names the probe cannot settle come from
  /// the language itself: TIME$ and DATE$ assign as statements, GW reads INPUT$ = as an INPUT that
  /// waits for the keyboard, and the run never came back from TAB.
  /// A catalog name missing here is PowerBASIC's alone. A Microsoft program is free to call its own
  /// FUNCTION Round! or Repeat$, or to keep an array named TALLY, and the original compilers let it.
  /// </summary>
  private static readonly Dictionary<string, Dialect> _microsoftIntrinsics = new(StringComparer.OrdinalIgnoreCase) {
    // GW-BASIC 3.23 and BASICA
    ["CHR$"] = Dialect.Basica, ["STR$"] = Dialect.Basica, ["STRING$"] = Dialect.Basica, ["SPACE$"] = Dialect.Basica,
    ["LEFT$"] = Dialect.Basica, ["RIGHT$"] = Dialect.Basica, ["MID$"] = Dialect.Basica, ["HEX$"] = Dialect.Basica,
    ["OCT$"] = Dialect.Basica, ["INKEY$"] = Dialect.Basica, ["ENVIRON$"] = Dialect.Basica, ["TIME$"] = Dialect.Basica,
    ["DATE$"] = Dialect.Basica, ["ERDEV$"] = Dialect.Basica, ["MKI$"] = Dialect.Basica, ["MKS$"] = Dialect.Basica,
    ["MKD$"] = Dialect.Basica, ["CINT"] = Dialect.Basica, ["CSNG"] = Dialect.Basica, ["CDBL"] = Dialect.Basica,
    ["CVI"] = Dialect.Basica, ["CVS"] = Dialect.Basica, ["CVD"] = Dialect.Basica, ["VAL"] = Dialect.Basica,
    ["ABS"] = Dialect.Basica, ["SGN"] = Dialect.Basica, ["INT"] = Dialect.Basica, ["FIX"] = Dialect.Basica,
    ["SQR"] = Dialect.Basica, ["SIN"] = Dialect.Basica, ["COS"] = Dialect.Basica, ["TAN"] = Dialect.Basica,
    ["ATN"] = Dialect.Basica, ["EXP"] = Dialect.Basica, ["LOG"] = Dialect.Basica, ["RND"] = Dialect.Basica,
    ["LEN"] = Dialect.Basica, ["ASC"] = Dialect.Basica, ["INSTR"] = Dialect.Basica, ["ERR"] = Dialect.Basica,
    ["ERL"] = Dialect.Basica, ["ERDEV"] = Dialect.Basica, ["FRE"] = Dialect.Basica, ["EOF"] = Dialect.Basica,
    ["LOF"] = Dialect.Basica, ["LOC"] = Dialect.Basica, ["TIMER"] = Dialect.Basica, ["CSRLIN"] = Dialect.Basica,
    ["POS"] = Dialect.Basica, ["LPOS"] = Dialect.Basica, ["SCREEN"] = Dialect.Basica, ["POINT"] = Dialect.Basica,
    ["PMAP"] = Dialect.Basica, ["PLAY"] = Dialect.Basica, ["INPUT$"] = Dialect.Basica, ["PEEK"] = Dialect.Basica,
    ["INP"] = Dialect.Basica, ["VARPTR"] = Dialect.Basica, ["SPC"] = Dialect.Basica, ["TAB"] = Dialect.Basica,
    // added by QuickBASIC 1.00
    ["COMMAND$"] = Dialect.Qb10, ["UBOUND"] = Dialect.Qb10, ["LBOUND"] = Dialect.Qb10,
    // added by QuickBASIC 4.00 (QB 1.00-3.00 still let a program name a variable CLNG or SEEK)
    ["UCASE$"] = Dialect.Qb40, ["LCASE$"] = Dialect.Qb40, ["LTRIM$"] = Dialect.Qb40, ["RTRIM$"] = Dialect.Qb40,
    ["MKL$"] = Dialect.Qb40, ["CLNG"] = Dialect.Qb40, ["CVL"] = Dialect.Qb40, ["FREEFILE"] = Dialect.Qb40,
    ["SEEK"] = Dialect.Qb40, ["SETMEM"] = Dialect.Qb40, ["FILEATTR"] = Dialect.Qb40, ["VARSEG"] = Dialect.Qb40,
    // added by BASIC PDS 7.00
    ["DIR$"] = Dialect.Pds70, ["CURDIR$"] = Dialect.Pds70,
  };

  /// <summary>
  /// Whether <paramref name="dialect"/> has the catalog built-in <paramref name="name"/>. The Borland
  /// lineage shares one catalog, narrowed per release by <see cref="IntrinsicGate"/>; a Microsoft dialect
  /// has only what <see cref="_microsoftIntrinsics"/> records for it. QBasic is the QB 4.5 language, so
  /// what 4.5 lacks it lacks too.
  /// </summary>
  public static bool HasIntrinsic(this Dialect dialect, string name)
    => dialect.Family() != DialectFamily.Microsoft
      || _microsoftIntrinsics.TryGetValue(name, out var min) && dialect >= min;

  /// <summary>
  /// Argument counts the Microsoft lineage allows where PowerBASIC allows more (or fewer). Every
  /// Microsoft compiler measured - BASCOM 1.00, BC 4.00, BC 4.50, BC 7.10 - and GW-BASIC 3.23 refuse
  /// PowerBASIC's extra forms (STR$ with digits, LTRIM$ with a character set, HEX$ with a width, ASC
  /// with a position, CHR$ with a list, RND with a range, PEEK with a segment) and want POS, FRE and
  /// LPOS called with their dummy argument. INSTR's start position is in every one of them, GW-BASIC
  /// included.
  /// </summary>
  private static readonly Dictionary<string, (int Min, int Max)> _microsoftArity = new(StringComparer.OrdinalIgnoreCase) {
    ["STR$"] = (1, 1), ["LTRIM$"] = (1, 1), ["RTRIM$"] = (1, 1), ["HEX$"] = (1, 1), ["OCT$"] = (1, 1),
    ["ASC"] = (1, 1), ["CHR$"] = (1, 1), ["RND"] = (0, 1), ["PEEK"] = (1, 1),
    ["POS"] = (1, 1), ["FRE"] = (1, 1), ["LPOS"] = (1, 1),
  };

  /// <summary>The argument counts <paramref name="dialect"/> accepts for a catalog built-in.</summary>
  public static (int Min, int Max) IntrinsicArity(this Dialect dialect, string name, int min, int max)
    => dialect.Family() == DialectFamily.Microsoft && _microsoftArity.TryGetValue(name, out var arity) ? arity : (min, max);

  /// <summary>Gate of an intrinsic function name; null when the intrinsic is available everywhere.</summary>
  public static LanguageFeature? IntrinsicGate(string name) => _intrinsicGates.TryGetValue(name, out var feature) ? feature : null;
}
