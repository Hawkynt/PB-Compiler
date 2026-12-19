using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

/// <summary>O0286: a numeric READ parses its DATA item in place instead of copying it into a string first.</summary>
[TestFixture]
public sealed class O0286DataValueTests {

  public enum Between { Nothing, CursorStore, PoolStore, Call, Division }

  private sealed record Fixture(IrModule Module, IrFunction Function, IrCall Copy, IrCall Parse, IrValue Source, IrValue Length);

  [TestCase(Between.Nothing)]
  [TestCase(Between.CursorStore)]
  public void RunDataValues_GivenACopyOnlyParsed_ThenParsesTheDataBytesInPlace(Between between) {
    var fixture = Build(between);

    Assert.That(StringAllocationElimination.RunDataValues(fixture.Module), Is.EqualTo(1));
    var calls = fixture.Function.AllInstructions.OfType<IrCall>().ToList();
    var inPlace = calls.Single(call => call.Callee.Name == "rt_val_mem");
    Assert.Multiple(() => {
      Assert.That(calls.Select(call => call.Callee.Name), Has.None.EqualTo("rt_str_from_fixed"));
      Assert.That(calls.Select(call => call.Callee.Name), Has.None.EqualTo("rt_str_val"));
      Assert.That(inPlace.GetOperand(1), Is.SameAs(fixture.Source));
      Assert.That(inPlace.GetOperand(2), Is.SameAs(fixture.Length));
      Assert.That(inPlace.Type, Is.EqualTo(IrType.F64));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  [TestCase(Between.PoolStore)]
  [TestCase(Between.Call)]
  [TestCase(Between.Division)]
  public void RunDataValues_GivenWorkThatCouldChangeTheBytesOrFailBetween_ThenKeepsTheCopy(Between between)
    => AssertUnchanged(Build(between));

  [Test]
  public void RunDataValues_GivenTheCopyIsAlsoKept_ThenKeepsTheCopy() {
    var fixture = Build(Between.Nothing);
    var slot = fixture.Function.Entry!.InsertBefore(new IrAlloca(IrType.Ptr), fixture.Function.Entry.Instructions.First());
    fixture.Copy.Parent!.InsertBefore(new IrStore(fixture.Copy, slot), fixture.Parse);

    AssertUnchanged(fixture);
  }

  [Test]
  public void RunDataValues_GivenAnErrorHandler_ThenKeepsTheCopy() {
    var fixture = Build(Between.Nothing);
    fixture.Function.HasErrorHandler = true;

    AssertUnchanged(fixture);
  }

  [Test]
  public void RunDataValues_GivenASourceThatIsNotAGlobal_ThenKeepsTheCopy()
    => AssertUnchanged(Build(Between.Nothing, sourceIsArgument: true));

  [Test]
  public void RunDataValues_GivenTheParseInAnotherBlock_ThenKeepsTheCopy()
    => AssertUnchanged(Build(Between.Nothing, splitBlocks: true));

  [Test]
  public void RunDataValues_GivenTheEntryNameTakenByAnotherShape_ThenKeepsTheCopy() {
    var fixture = Build(Between.Nothing);
    fixture.Module.AddFunction(new IrFunction("rt_val_mem", IrType.I16, [new IrArgument(IrType.Ptr, 0)]));

    AssertUnchanged(fixture);
  }

  private static void AssertUnchanged(Fixture fixture) {
    Assert.That(StringAllocationElimination.RunDataValues(fixture.Module), Is.Zero);
    Assert.Multiple(() => {
      Assert.That(fixture.Copy.Parent, Is.Not.Null);
      Assert.That(fixture.Parse.Parent, Is.Not.Null);
      Assert.That(fixture.Parse.GetOperand(1), Is.SameAs(fixture.Copy));
      Assert.That(IrVerifier.Verify(fixture.Function), Is.Empty);
    });
  }

  // The shape IrLowering gives READ of a numeric item: length prefix, copy, cursor advance, parse.
  private static Fixture Build(Between between, bool sourceIsArgument = false, bool splitBlocks = false) {
    var module = new IrModule("read");
    var pool = module.AddGlobal(new IrGlobalVariable(".data", IrType.I8) {
      Bytes = [2, 0, (byte)'4', (byte)'2'], Count = 4, IsZeroInitialized = false,
    });
    var cursor = module.AddGlobal(new IrGlobalVariable(".data_cursor", IrType.I32));
    var fromFixed = module.AddFunction(new IrFunction("rt_str_from_fixed", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var val = module.AddFunction(new IrFunction("rt_str_val", IrType.F64, [new IrArgument(IrType.Ptr, 0)]));
    var newline = module.AddFunction(new IrFunction("rt_print_nl", IrType.Void));
    var outside = new IrArgument(IrType.Ptr, 0, "outside");
    var fn = module.AddFunction(new IrFunction("main", IrType.F64, [outside]));
    var entry = fn.CreateBlock("entry");

    var offset = entry.Append(new IrLoad(IrType.I32, cursor));
    var length = entry.Append(new IrCast(IrCastOp.ZExt,
      entry.Append(new IrLoad(IrType.I16, entry.Append(new IrGep(pool, offset)))), IrType.I32));
    IrValue source = sourceIsArgument
      ? outside
      : entry.Append(new IrGep(pool, entry.Append(new IrBinary(IrBinaryOp.Add, offset, new IrConstantInt(IrType.I32, 2)))));
    var copy = entry.Append(new IrCall(IrType.Ptr, fromFixed, [source, length]));
    switch (between) {
      case Between.CursorStore:
        entry.Append(new IrStore(entry.Append(new IrBinary(IrBinaryOp.Add, offset, length)), cursor));
        break;
      case Between.PoolStore:
        entry.Append(new IrStore(new IrConstantInt(IrType.I8, (byte)'7'), pool));
        break;
      case Between.Division:
        entry.Append(new IrStore(entry.Append(new IrBinary(IrBinaryOp.SDiv, offset, length)), cursor));
        break;
      case Between.Call:
        entry.Append(new IrCall(IrType.Void, newline, []));
        break;
    }
    var parseBlock = entry;
    if (splitBlocks) {
      parseBlock = fn.CreateBlock("parse");
      entry.Append(new IrBr(parseBlock));
    }
    var parse = parseBlock.Append(new IrCall(IrType.F64, val, [copy]));
    parseBlock.Append(new IrRet(parse));
    return new(module, fn, copy, parse, source, length);
  }
}
