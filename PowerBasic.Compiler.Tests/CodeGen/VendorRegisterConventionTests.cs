using System.Text;
using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Emit.Omf;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;

namespace PowerBasic.Compiler.Tests.CodeGen;

/// <summary>
/// The vendor register conventions against hand-assembled leaf objects written from the vendors'
/// documentation, not from this compiler (docs/LINKER.md): <c>MSFASTCALL</c> and <c>BCFASTCALL</c>
/// (Microsoft C/C++ 7.0 <c>clang.hlp</c> "__fastcall", Borland C++ 3.1 User's Guide Table A.2) and
/// <c>WATCALL</c>'s float class (Open Watcom C/C++ User's Guide, "Calling Conventions for 80x87-based
/// Applications"). Each leaf reads its arguments from exactly the registers and stack cells the
/// specification names, so a BASIC caller that places them anywhere else prints a wrong number. The
/// publics carry no <c>ALIAS</c>: they are the automatically decorated names. Genuine vendor objects
/// are exercised by <see cref="CInteropTests"/> where the vintage toolchains are available.
/// </summary>
[TestFixture]
public sealed class VendorRegisterConventionTests {

  private static byte[] Record(byte type, params byte[][] parts) {
    var body = parts.SelectMany(p => p).ToArray();
    return [type, (byte)(body.Length + 1), (byte)((body.Length + 1) >> 8), .. body, 0];
  }
  private static byte[] Str(string s) { var b = Encoding.ASCII.GetBytes(s); return [(byte)b.Length, .. b]; }
  private static byte[] U16(int v) => [(byte)v, (byte)(v >> 8)];

  private static PbuFile ObjectUnit(string symbol, byte[] code) {
    byte[] obj = [
      .. Record(0x80, Str("LEAF")),
      .. Record(0x96, Str("_TEXT"), Str("CODE")),
      .. Record(0x98, [0x28], U16(code.Length), [1], [2], [0]),
      .. Record(0x90, [0], [1], Str(symbol), U16(0), [0]),
      .. Record(0xA0, [1], U16(0), code),
      .. Record(0x8A, [0]),
    ];
    return OmfToPbu.Convert(OmfReader.ReadObject(obj));
  }

  private static string Run(string source, PbuFile unit, bool optimize) {
    var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35), Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty, "bind: " + string.Join("; ", model.Errors));
    var generator = new CodeGenerator(model) { Optimize = optimize };
    var exe = generator.EmitExecutable([unit], []);
    Assert.That(generator.Errors, Is.Empty, "codegen: " + string.Join("; ", generator.Errors));
    Assert.That(generator.BackendRoutedNames, Does.Contain("main"));
    return Cpu8086.Run(exe).Output.Trim().Replace("\r\n", "|");
  }

  // int _fastcall deref(int *p, int a) { return *p - a; } - p in BX (a near pointer tries BX first),
  // a in AX:  mov cx,[bx] / sub cx,ax / mov ax,cx / ret
  private static readonly byte[] _deref = [0x8B, 0x0F, 0x2B, 0xC8, 0x8B, 0xC1, 0xC3];

  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Call_GivenNearPointerAndInt_ThenPointerArrivesInBxAndIntInAx(string convention, bool optimize) {
    var source = $"""
      DECLARE FUNCTION deref {convention} (p AS INTEGER, BYVAL a AS INTEGER) AS INTEGER
      DIM value AS INTEGER
      value = 1000
      PRINT deref(value, 7)
      value = -50
      PRINT deref(value, 3)
      END
      """;
    Assert.That(Run(source, ObjectUnit("@deref", _deref), optimize), Is.EqualTo("993 |-53"));
  }

  // long _fastcall lsub(long a, unsigned b) { return a - b; } - a in DX:AX, b in BX:
  // sub ax,bx / sbb dx,0 / ret
  private static readonly byte[] _lsub = [0x2B, 0xC3, 0x83, 0xDA, 0x00, 0xC3];

  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Call_GivenLongThenInt_ThenLongArrivesInDxAxAndIntInBx(string convention, bool optimize) {
    var source = $"""
      DECLARE FUNCTION lsub {convention} (BYVAL a AS LONG, BYVAL b AS INTEGER) AS LONG
      PRINT lsub(70000, 5)
      PRINT lsub(-131072, 3)
      END
      """;
    Assert.That(Run(source, ObjectUnit("@lsub", _lsub), optimize), Is.EqualTo("69995 |-131075"));
  }

  // int _fastcall stk(long a, long b, int c) { return (int)b - c; } - a in DX:AX, b on the stack
  // (no second long pair exists), c in BX; the callee pops b:
  // push bp / mov bp,sp / mov ax,[bp+4] / sub ax,bx / pop bp / ret 4
  private static readonly byte[] _stk = [0x55, 0x8B, 0xEC, 0x8B, 0x46, 0x04, 0x2B, 0xC3, 0x5D, 0xC2, 0x04, 0x00];

  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Call_GivenSecondLong_ThenItIsPushedAndALaterIntStillTakesBx(string convention, bool optimize) {
    var source = $"""
      DECLARE FUNCTION stk {convention} (BYVAL a AS LONG, BYVAL b AS LONG, BYVAL c AS INTEGER) AS INTEGER
      PRINT stk(1, 500, 8)
      PRINT stk(2, 40, -2)
      PRINT 7
      END
      """;
    Assert.That(Run(source, ObjectUnit("@stk", _stk), optimize), Is.EqualTo("492 | 42 | 7"));
  }

  // int _fastcall fl(float x, int a) { return a; } - x on the stack (floats never take a register),
  // a in AX although an argument before it was pushed: ret 4
  private static readonly byte[] _fl = [0xC2, 0x04, 0x00];

  [TestCase("MSFASTCALL", false)]
  [TestCase("MSFASTCALL", true)]
  [TestCase("BCFASTCALL", false)]
  [TestCase("BCFASTCALL", true)]
  public void Call_GivenFloatThenInt_ThenFloatIsPushedAndIntTakesAx(string convention, bool optimize) {
    var source = $"""
      DECLARE FUNCTION fl {convention} (BYVAL x AS SINGLE, BYVAL a AS INTEGER) AS INTEGER
      PRINT fl(1.5, 42)
      PRINT fl(-2.25, -9)
      PRINT 7
      END
      """;
    Assert.That(Run(source, ObjectUnit("@fl", _fl), optimize), Is.EqualTo("42 |-9 | 7"));
  }

  // long wfl(unsigned a, float x, long b) { return b - a; } under wcc's default -fpi: a in AX, x on the
  // stack, and b after it on the stack too; pushed right to left, removed by the caller:
  // push bp / mov bp,sp / mov bx,ax / mov ax,[bp+8] / mov dx,[bp+10] / sub ax,bx / sbb dx,0 / pop bp / ret
  private static readonly byte[] _wfl =
    [0x55, 0x8B, 0xEC, 0x8B, 0xD8, 0x8B, 0x46, 0x08, 0x8B, 0x56, 0x0A, 0x2B, 0xC3, 0x83, 0xDA, 0x00, 0x5D, 0xC3];

  [TestCase(false)]
  [TestCase(true)]
  public void Call_GivenWatcallFloat_ThenItAndTheFollowingLongUseTheStack(bool optimize) {
    const string source = """
      DECLARE FUNCTION wfl WATCALL (BYVAL a AS INTEGER, BYVAL x AS SINGLE, BYVAL b AS LONG) AS LONG
      PRINT wfl(5, 2.5, 70000)
      PRINT wfl(3, 0.5, -65536)
      PRINT 7
      END
      """;
    Assert.That(Run(source, ObjectUnit("wfl_", _wfl), optimize), Is.EqualTo("69995 |-65539 | 7"));
  }
}
