using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class O0215UdtSelfCopyTests {

  private const string _POINT = "TYPE Point\n  X AS INTEGER\n  Y AS INTEGER\n  Tag AS STRING * 4\nEND TYPE\n";
  private const string _MEMCPY = "llvm.memcpy.p0.p0.i32";

  [TestCase("p = p", 0)]
  [TestCase("p = q", 1)]
  public void Pipeline_GivenByRefRecords_ThenOnlyProvenSelfCopyDisappears(string assignment, int expected) {
    var module = Lower(_POINT + "SUB Probe(p AS Point, q AS Point)\n" + assignment
      + "\nEND SUB\nDIM a AS Point, b AS Point\nCALL Probe(a, b)\nEND");
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));
    Assert.That(Copies(probe), Is.EqualTo(1), "faithful lowering retains the copy");

    Optimize(module);

    Assert.That(Copies(probe), Is.EqualTo(expected));
  }

  [TestCase("grid(2) = grid(2)", 0)]
  [TestCase("grid(2) = grid(1)", 1)]
  public void Pipeline_GivenStaticRecordElements_ThenOnlyIdenticalOffsetsElide(string assignment, int expected) {
    var module = Lower(_POINT + "DIM grid(0 TO 3) AS Point\n" + assignment
      + "\nPRINT grid(2).X\nEND");
    var main = module.Functions.Single(f => f.Name == "main");
    Assert.That(Copies(main), Is.EqualTo(1));

    Optimize(module);

    Assert.That(Copies(main), Is.EqualTo(expected));
  }

  [TestCase(true, 0)]
  [TestCase(false, 1)]
  public void Pipeline_GivenVariableOffsets_ThenRequiresCongruentAddresses(bool sameIndex, int expected) {
    var root = new IrArgument(IrType.Ptr, 0);
    var firstIndex = new IrArgument(IrType.I32, 1);
    var secondIndex = new IrArgument(IrType.I32, 2);
    var fn = new IrFunction("probe", IrType.Void, [root, firstIndex, secondIndex]);
    var copy = new IrFunction(_MEMCPY, IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var target = b.Gep(root, firstIndex);
    var source = b.Gep(root, sameIndex ? firstIndex : secondIndex);
    b.Call(IrType.Void, copy, target, source, IrBuilder.ConstI32(8), IrBuilder.ConstBool(false));
    b.Ret();

    // The address computations are distinct instructions; only GVN can prove the variable offsets
    // equal. A shared base with two unknown offsets must not suffice.
    Assert.That(AggregateBlockScalarization.Run(fn), Is.Zero);
    Gvn.Run(fn);
    AggregateBlockScalarization.Run(fn);

    Assert.Multiple(() => {
      Assert.That(Copies(fn), Is.EqualTo(expected));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [TestCase(true, 0)]
  [TestCase(false, 1)]
  public void Scalarization_GivenOpaqueAddress_ThenOnlyTypedFarHeapIdentityElides(bool isFarHeap, int expected) {
    var pointerType = isFarHeap ? IrType.FarPtr : IrType.Ptr;
    var fn = new IrFunction("probe", IrType.Void);
    var addressProvider = new IrFunction("address_provider", pointerType);
    var copy = new IrFunction(_MEMCPY, IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var address = b.Gep(b.Call(pointerType, addressProvider), IrBuilder.ConstI32(8));
    b.Call(IrType.Void, copy, address, address, IrBuilder.ConstI32(8), IrBuilder.ConstBool(false));
    b.Ret();

    AggregateBlockScalarization.Run(fn);
    Dce.Run(fn);

    Assert.Multiple(() => {
      Assert.That(Copies(fn), Is.EqualTo(expected));
      Assert.That(fn.AllInstructions.OfType<IrCall>().Count(c => ReferenceEquals(c.Callee, addressProvider)),
        Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  [Test]
  public void Pipeline_GivenPlainRecordAfterUnitRoundTrip_ThenElidesItsSelfCopy() {
    var module = Lower(_POINT + "DIM p AS Point\np = p\nPRINT p.X\nEND");
    module = IrUnitFile.Read(IrUnitFile.Write(module));
    var main = module.Functions.Single(f => f.Name == "main");
    Assert.That(Copies(main), Is.EqualTo(1));

    Optimize(module);

    Assert.That(Copies(main), Is.Zero);
  }

  [Test]
  public void Pipeline_GivenNestedDynamicStringField_ThenKeepsTheCopyAfterUnitRoundTrip() {
    var module = Lower("""
      TYPE Inner
        LabelText AS STRING
      END TYPE
      TYPE Outer
        Child AS Inner
      END TYPE
      SUB Probe(p AS Outer)
        p = p
      END SUB
      DIM a AS Outer
      CALL Probe(a)
      END
      """);
    module = IrUnitFile.Read(IrUnitFile.Write(module));
    var probe = module.Functions.Single(f => f.Name.Equals("Probe", StringComparison.OrdinalIgnoreCase));

    Optimize(module);

    Assert.That(Copies(probe), Is.EqualTo(1));
  }

  [TestCase(false, 0)]
  [TestCase(true, 1)]
  public void Scalarization_GivenSameAddressAndObservableIndex_ThenOnlyNonvolatileCopyElides(
      bool isVolatile, int expected) {
    var root = new IrArgument(IrType.Ptr, 0);
    var fn = new IrFunction("probe", IrType.Void, [root]);
    var index = new IrFunction("observable_index", IrType.I32);
    var copy = new IrFunction(_MEMCPY, IrType.Void, [
      new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1),
      new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3),
    ]);
    var b = new IrBuilder(fn.CreateBlock("entry"));
    var address = b.Gep(root, b.Call(IrType.I32, index));
    b.Call(IrType.Void, copy, address, address, IrBuilder.ConstI32(8), IrBuilder.ConstBool(isVolatile));
    b.Ret();

    AggregateBlockScalarization.Run(fn);
    Dce.Run(fn);

    Assert.Multiple(() => {
      Assert.That(Copies(fn), Is.EqualTo(expected));
      Assert.That(fn.AllInstructions.OfType<IrCall>().Count(c => ReferenceEquals(c.Callee, index)), Is.EqualTo(1));
      Assert.That(IrVerifier.Verify(fn), Is.Empty);
    });
  }

  private static IrModule Lower(string source) {
    var unit = Parser.Parse(Lexer.Tokenize(source, "T.BAS", Dialect.Pb35), "T.BAS", Dialect.Pb35);
    var model = Binder.Bind(unit, Dialect.Pb35);
    Assert.That(model.Errors, Is.Empty);
    var module = IrLowering.TryLowerModule(model, out var reason);
    Assert.That(module, Is.Not.Null, reason);
    Assert.That(IrVerifier.Verify(module!), Is.Empty);
    return module!;
  }

  private static void Optimize(IrModule module) {
    var pipeline = IrMiddleEndPipeline.Standard(includeModulePasses: false);
    pipeline.VerifyEachPass = true;
    pipeline.RunOnModule(module);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  private static int Copies(IrFunction fn)
    => fn.AllInstructions.OfType<IrCall>().Count(c => c.Callee is IrFunction { Name: _MEMCPY });
}
