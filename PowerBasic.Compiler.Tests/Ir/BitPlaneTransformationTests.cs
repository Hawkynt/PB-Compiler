using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class BitPlaneTransformationTests {

  [TestCase(IrBinaryOp.Xor, false, 35, false)]
  [TestCase(IrBinaryOp.And, false, 35, false)]
  [TestCase(IrBinaryOp.Or, false, 35, false)]
  [TestCase(IrBinaryOp.Xor, true, 35, false)]
  [TestCase(IrBinaryOp.Xor, true, 1000, false)]
  [TestCase(IrBinaryOp.And, true, 1000, true)]
  [TestCase(IrBinaryOp.Xor, false, 35, true)]
  public void BooleanNeighbours_GivenPrivateArrays_ThenWordResultsMatchScalarCells(
      IrBinaryOp operation, bool local, int count, bool circuit) {
    var (module, fn) = Build(operation, local: local, count: count, circuit: circuit);
    Assert.That(BitPlaneTransformation.Run(module), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var source = Enumerable.Range(0, count).Select(i => i % 3 == 0 || i % 7 == 0 ? -1 : 0).ToArray();
    var expected = new int[count];
    expected[0] = expected[^1] = -1;
    for (var i = 1; i < count - 1; ++i) {
      var binary = Apply(operation, source[i - 1], source[i + 1]);
      expected[i] = circuit ? binary ^ ~(i % 5 == 0 ? -1 : 0) : binary;
    }

    // Execute the emitted integer IR, rather than a second copy of the word formula.
    var memory = Execute(fn, module, count - 1);
    var words = memory.Single(pair => pair.Key.Name == "destination").Value;
    Assert.That(words, Has.Length.EqualTo((count + 15) / 16));
    Assert.That(memory.Single(pair => pair.Key.Name == "source").Value, Has.Length.EqualTo(words.Length));
    if (circuit)
      Assert.That(memory.Single(pair => pair.Key.Name == "third").Value, Has.Length.EqualTo(words.Length));
    var actual = Enumerable.Range(0, count).Select(i => -(words[i / 16] >> (i % 16) & 1)).ToArray();
    Assert.That(actual, Is.EqualTo(expected));
    var usedBits = (count - 1) % 16 + 1;
    Assert.That(words[^1] >> usedBits, Is.Zero, "unused bits must stay zero");
    Assert.That(memory.Single(pair => pair.Key.Name == "observed").Value,
      Is.EqualTo(new[] { 0xffff, expected[1] & 0xffff }), "scalar reads reconstruct BASIC Booleans");
    if (count > 64)
      Assert.That(fn.Blocks.Count, Is.GreaterThan(2), "large kernels must retain a compact word loop");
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

  private static (IrModule Module, IrFunction Function) Build(IrBinaryOp operation, string? problem = null,
      bool local = false, int count = 35, bool circuit = false) {
    var module = new IrModule("test") {
      OwnsGlobalStorageLayout = !local && problem != "ownership",
      OwnsFrameStorageLayout = local && problem != "ownership",
    };
    var fn = module.AddFunction(new IrFunction("f", IrType.I16));
    var entry = fn.CreateBlock("entry");
    IrValue Array(string name) => local
      ? entry.Append(new IrAlloca(IrType.I16) { Name = name, Count = count, IsSourceVariable = true })
      : module.AddGlobal(new IrGlobalVariable(name, IrType.I16) { Count = count });
    var source = Array("source");
    var destination = Array("destination");
    var third = circuit ? Array("third") : null;
    var observed = module.AddGlobal(new IrGlobalVariable("observed", IrType.I16) { Count = 2 });
    var header = fn.CreateBlock("header");
    var body = fn.CreateBlock("body");
    var exit = fn.CreateBlock("exit");
    void Set(IrValue global, int index, int value) {
      var at = entry.Append(new IrGep(global, new IrConstantInt(IrType.I32, index * 2)));
      entry.Append(new IrStore(new IrConstantInt(IrType.I16, value), at));
    }

    for (var i = 0; i < count; ++i)
      if (i % 3 == 0 || i % 7 == 0)
        Set(source, i, -1);
    if (third is not null)
      for (var i = 0; i < count; i += 5)
        Set(third, i, -1);
    Set(destination, 0, -1);
    Set(destination, count - 1, -1);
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
    var compare = header.Append(new IrCmp(IrCmpPred.Slt, counter, new IrConstantInt(IrType.I16, count - 1)));
    header.Append(new IrCondBr(compare, body, exit));
    var index = body.Append(new IrCast(IrCastOp.SExt, counter, IrType.I32));
    IrGep At(IrValue global, int delta) {
      var relative = body.Append(new IrBinary(IrBinaryOp.Add, index, new IrConstantInt(IrType.I32, delta)));
      var offset = body.Append(new IrBinary(IrBinaryOp.Mul, relative, new IrConstantInt(IrType.I32, 2)));
      return body.Append(new IrGep(global, offset));
    }

    var left = body.Append(new IrLoad(IrType.I16, At(source, -1)));
    var right = body.Append(new IrLoad(IrType.I16, At(source, 1)));
    IrValue value = body.Append(new IrBinary(operation, left, right));
    if (third is not null) {
      var thirdCell = body.Append(new IrLoad(IrType.I16, At(third, 0)));
      var inverted = body.Append(new IrBinary(IrBinaryOp.Xor, thirdCell, new IrConstantInt(IrType.I16, -1)));
      value = body.Append(new IrBinary(IrBinaryOp.Xor, value, inverted));
    }
    body.Append(new IrStore(value, At(problem == "inplace" ? source : destination, 0)));
    var next = body.Append(new IrBinary(IrBinaryOp.Add, counter, new IrConstantInt(IrType.I16, 1)));
    counter.AddIncoming(next, body);
    body.Append(new IrBr(header));
    for (var i = 0; i < 2; ++i) {
      var indexAtExit = new IrConstantInt(IrType.I32, i * 2);
      var at = exit.Append(new IrGep(destination, indexAtExit));
      var read = exit.Append(new IrLoad(IrType.I16, at));
      exit.Append(new IrStore(read, exit.Append(new IrGep(observed, indexAtExit))));
    }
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

  private static Dictionary<IrValue, int[]> Execute(IrFunction fn, IrModule module, int finalCounter) {
    var memory = module.Globals.ToDictionary(g => (IrValue)g, g => new int[g.Count]);
    foreach (var array in fn.AllInstructions.OfType<IrAlloca>())
      memory.Add(array, new int[array.Count]);
    var values = new Dictionary<IrValue, int>();
    int Value(IrValue value) => value is IrConstantInt c ? unchecked((int)c.ZeroExtended) : values[value];
    (IrValue Array, int Index) Address(IrValue pointer) => pointer switch {
      IrGlobalVariable or IrAlloca => (pointer, 0),
      IrGep gep => (gep.BasePtr, Value(gep.ByteOffset) / (gep.ElementType is null ? 2 : 1)),
      _ => throw new InvalidOperationException("unexpected address"),
    };
    var block = fn.Entry!;
    IrBasicBlock? previous = null;
    for (var steps = 0; steps < 10000; ++steps) {
      var next = block;
      foreach (var instruction in block.Instructions)
        switch (instruction) {
          case IrPhi phi:
            values[phi] = Value(phi.IncomingFrom(previous!)!);
            break;
          case IrLoad load:
            var (source, at) = Address(load.Pointer);
            values[load] = memory[source][at];
            break;
          case IrStore store:
            var (destination, index) = Address(store.Pointer);
            memory[destination][index] = Value(store.Value) & 0xffff;
            break;
          case IrBinary binary:
            var result = Apply(binary.Op, Value(binary.Lhs), Value(binary.Rhs));
            values[binary] = binary.Type.Bits == 16 ? result & 0xffff : result;
            break;
          case IrCmp compare:
            var left = Value(compare.Lhs);
            var right = Value(compare.Rhs);
            values[compare] = (compare.Pred switch {
              IrCmpPred.Ne => left != right,
              IrCmpPred.Slt => left < right,
              _ => throw new InvalidOperationException(compare.Pred.ToString()),
            }) ? 1 : 0;
            break;
          case IrCast cast:
            values[cast] = cast.Type.Bits == 16 ? Value(cast.Value) & 0xffff : Value(cast.Value);
            break;
          case IrRet ret:
            Assert.That(Value(ret.Value!), Is.EqualTo(finalCounter), "final FOR counter");
            return memory;
          case IrBr jump:
            next = jump.Target;
            break;
          case IrCondBr branch:
            next = Value(branch.Condition) != 0 ? branch.IfTrue : branch.IfFalse;
            break;
          case IrGep or IrAlloca:
            break;
          default:
            throw new InvalidOperationException(instruction.GetType().Name);
        }
      previous = block;
      block = next;
    }
    throw new InvalidOperationException("transformed kernel did not terminate");
  }
}
