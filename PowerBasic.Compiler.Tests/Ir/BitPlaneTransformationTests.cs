using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class BitPlaneTransformationTests {

  [TestCase(IrBinaryOp.Xor)]
  [TestCase(IrBinaryOp.And)]
  [TestCase(IrBinaryOp.Or)]
  public void BooleanNeighbours_GivenPrivateArrays_ThenWordResultsMatchScalarCells(IrBinaryOp operation) {
    var (module, fn) = Build(operation);
    Assert.That(BitPlaneTransformation.Run(module), Is.EqualTo(1));
    Assert.Multiple(() => {
      Assert.That(module.FindGlobal("source")!.Count, Is.EqualTo(3));
      Assert.That(module.FindGlobal("destination")!.Count, Is.EqualTo(3));
      Assert.That(fn.Blocks.Count, Is.EqualTo(2));
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });

    var source = Enumerable.Range(0, 35).Select(i => i % 3 == 0 || i % 7 == 0 ? -1 : 0).ToArray();
    var expected = new int[35];
    expected[0] = expected[34] = -1;
    for (var i = 1; i < 34; ++i)
      expected[i] = Apply(operation, source[i - 1], source[i + 1]);

    // Execute the emitted straight-line integer IR, rather than a second copy of the word formula.
    var memory = Execute(fn, module);
    var words = memory[module.FindGlobal("destination")!];
    var actual = Enumerable.Range(0, 35).Select(i => -(words[i / 16] >> (i % 16) & 1)).ToArray();
    Assert.That(actual, Is.EqualTo(expected));
    Assert.That(words[2] & 0xfff8, Is.Zero, "unused bits must stay zero");
  }

  [TestCase("nonboolean")]
  [TestCase("escape")]
  [TestCase("inplace")]
  [TestCase("bounds")]
  [TestCase("ownership")]
  public void UnsafeArray_GivenUnprovenRepresentation_ThenTheLoopIsPreserved(string problem) {
    var (module, fn) = Build(IrBinaryOp.Xor, problem);
    Assert.That(BitPlaneTransformation.Run(module), Is.Zero);
    Assert.That(module.FindGlobal("source")!.Count, Is.EqualTo(35));
    Assert.That(fn.Blocks.Count, Is.EqualTo(4));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  private static (IrModule Module, IrFunction Function) Build(IrBinaryOp operation, string? problem = null) {
    var module = new IrModule("test") { OwnsGlobalStorageLayout = problem != "ownership" };
    var source = module.AddGlobal(new IrGlobalVariable("source", IrType.I16) { Count = 35 });
    var destination = module.AddGlobal(new IrGlobalVariable("destination", IrType.I16) { Count = 35 });
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    void Set(IrGlobalVariable global, int index, int value) {
      var at = entry.Append(new IrGep(global, new IrConstantInt(IrType.I32, index * 2)));
      entry.Append(new IrStore(new IrConstantInt(IrType.I16, value), at));
    }

    for (var i = 0; i < 35; ++i)
      if (i % 3 == 0 || i % 7 == 0)
        Set(source, i, -1);
    Set(destination, 0, -1);
    Set(destination, 34, -1);
    if (problem == "nonboolean")
      Set(source, 1, 1);
    if (problem == "escape") {
      var external = module.AddFunction(new IrFunction("external", IrType.Void,
        [new IrArgument(IrType.Ptr, 0, "p")]));
      entry.Append(new IrCall(IrType.Void, external, [source]));
    }

    entry.Append(new IrBr(header));
    var counter = header.AppendPhi(new IrPhi(IrType.I16));
    counter.AddIncoming(new IrConstantInt(IrType.I16, problem == "bounds" ? 0 : 1), entry);
    var compare = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, 34)));
    header.Append(new IrCondBr(compare, body, exit));
    var index = body.Append(new IrCast(IrCastOp.SExt, counter, IrType.I32));
    IrGep At(IrGlobalVariable global, int delta) {
      var relative = body.Append(new IrBinary(IrBinaryOp.Add, index, new IrConstantInt(IrType.I32, delta)));
      var offset = body.Append(new IrBinary(IrBinaryOp.Mul, relative, new IrConstantInt(IrType.I32, 2)));
      return body.Append(new IrGep(global, offset));
    }

    var left = body.Append(new IrLoad(IrType.I16, At(source, -1)));
    var right = body.Append(new IrLoad(IrType.I16, At(source, 1)));
    var value = body.Append(new IrBinary(operation, left, right));
    body.Append(new IrStore(value, At(problem == "inplace" ? source : destination, 0)));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    counter.AddIncoming(next, body);
    body.Append(new IrBr(header));
    exit.Append(new IrRet(counter));
    return (module, fn);
  }

  private static int Apply(IrBinaryOp op, int left, int right) => op switch {
    IrBinaryOp.And => left & right,
    IrBinaryOp.Or => left | right,
    IrBinaryOp.Xor => left ^ right,
    IrBinaryOp.Add => left + right,
    IrBinaryOp.Sub => left - right,
    IrBinaryOp.Shl => left << right,
    IrBinaryOp.LShr => left >> right,
    _ => throw new InvalidOperationException(op.ToString()),
  };

  private static Dictionary<IrGlobalVariable, int[]> Execute(IrFunction fn, IrModule module) {
    var memory = module.Globals.ToDictionary(g => g, g => new int[g.Count]);
    var values = new Dictionary<IrValue, int>();
    int Value(IrValue value) => value is IrConstantInt c ? (int)c.ZeroExtended : values[value];
    (IrGlobalVariable Global, int Index) Address(IrValue pointer) => pointer switch {
      IrGlobalVariable global => (global, 0),
      IrGep { BasePtr: IrGlobalVariable global } gep =>
        (global, Value(gep.ByteOffset) / (gep.ElementType is null ? 2 : 1)),
      _ => throw new InvalidOperationException("unexpected address"),
    };
    foreach (var instruction in fn.AllInstructions)
      switch (instruction) {
        case IrLoad load:
          var (source, at) = Address(load.Pointer);
          values[load] = memory[source][at];
          break;
        case IrStore store:
          var (destination, index) = Address(store.Pointer);
          memory[destination][index] = Value(store.Value) & 0xffff;
          break;
        case IrBinary binary:
          values[binary] = Apply(binary.Op, Value(binary.Lhs), Value(binary.Rhs)) & 0xffff;
          break;
        case IrRet ret:
          Assert.That(Value(ret.Value!), Is.EqualTo(34), "final FOR counter");
          break;
        case IrGep or IrBr:
          break;
        default:
          throw new InvalidOperationException(instruction.GetType().Name);
      }
    return memory;
  }
}
