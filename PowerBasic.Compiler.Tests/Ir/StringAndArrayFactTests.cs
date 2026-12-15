using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Analysis;
using PowerBasic.Compiler.Ir.Passes;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class StringAndArrayFactTests {

  [Test]
  public void Length_GivenFilledString_ThenFoldsWithoutDroppingItsConsumption() {
    var module = new IrModule("test");
    var space = module.AddFunction(new IrFunction("rt_str_space", IrType.Ptr,
      [new IrArgument(IrType.I32, 0)]));
    var len = module.AddFunction(new IrFunction("rt_str_len", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var filled = entry.Append(new IrCall(IrType.Ptr, space, [new IrConstantInt(IrType.I32, 7)]));
    var length = entry.Append(new IrCall(IrType.I32, len, [filled]));
    entry.Append(new IrRet(length));

    StringConstantFold.Run(module);

    Assert.Multiple(() => {
      Assert.That(((IrRet)entry.Terminator!).Value, Is.TypeOf<IrConstantInt>());
      Assert.That(((IrRet)entry.Terminator!).Value is IrConstantInt { Value: 7 }, Is.True);
      Assert.That(entry.Instructions.OfType<IrCall>().Any(c =>
        c.Callee is IrFunction { Name: "rt_str_free" } && ReferenceEquals(c.GetOperand(1), filled)), Is.True);
      Assert.That(IrVerifier.Verify(module), Is.Empty);
    });
  }

  [Test]
  public void FirstByte_GivenLiteralContainingHighByte_ThenFoldsUnsignedByte() {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var asc = module.AddFunction(new IrFunction("rt_str_asc", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var handle = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant([255, 0]), new IrConstantInt(IrType.I32, 2)]));
    var code = entry.Append(new IrCall(IrType.I32, asc, [handle]));
    entry.Append(new IrRet(code));

    StringConstantFold.Run(module);

    Assert.That(((IrRet)entry.Terminator!).Value is IrConstantInt { Value: 255 }, Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Length_GivenEitherOfTwoNonEmptyStrings_ThenRangeCheckFolds() {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var len = module.AddFunction(new IrFunction("rt_str_len", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]));
    var flag = new IrArgument(IrType.I1, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.I1, [flag]));
    var entry = function.CreateBlock("entry");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var join = function.CreateBlock("join");
    entry.Append(new IrCondBr(flag, left, right));
    var a = left.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("AbZ"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    left.Append(new IrBr(join));
    var b = right.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("AcdeZ"u8.ToArray()), new IrConstantInt(IrType.I32, 5)]));
    right.Append(new IrBr(join));
    var phi = join.Append(new IrPhi(IrType.Ptr));
    phi.AddIncoming(a, left);
    phi.AddIncoming(b, right);
    var length = join.Append(new IrCall(IrType.I32, len, [phi]));
    var comparison = join.Append(new IrCmp(IrCmpPred.Slt, length, new IrConstantInt(IrType.I32, 3)));
    join.Append(new IrRet(comparison));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Strings).For(phi);

    Assert.Multiple(() => {
      Assert.That(facts.Length, Is.EqualTo(new ValueRange(3, 5)));
      Assert.That(facts.KnownPrefix, Is.EqualTo("A"));
      Assert.That(facts.KnownSuffix, Is.EqualTo("Z"));
      Assert.That(facts.IsNonEmpty, Is.True);
      Assert.That(facts.ExactLength, Is.Null);
    });

    RangeCheckElim.Run(function);

    Assert.That(((IrRet)join.Terminator!).Value is IrConstantInt { Value: 0 }, Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Byte_GivenAlternativesAgreeOnlyAtInteriorPosition_ThenMidFolds() {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var mid = module.AddFunction(new IrFunction("rt_str_mid", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1), new IrArgument(IrType.I32, 2)]));
    var flag = new IrArgument(IrType.I1, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.Ptr, [flag]));
    var entry = function.CreateBlock("entry");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var join = function.CreateBlock("join");
    entry.Append(new IrCondBr(flag, left, right));
    var a = left.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("AxQz"u8.ToArray()), new IrConstantInt(IrType.I32, 4)]));
    left.Append(new IrBr(join));
    var b = right.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("AyQw"u8.ToArray()), new IrConstantInt(IrType.I32, 4)]));
    right.Append(new IrBr(join));
    var phi = join.Append(new IrPhi(IrType.Ptr));
    phi.AddIncoming(a, left);
    phi.AddIncoming(b, right);
    var slice = join.Append(new IrCall(IrType.Ptr, mid,
      [phi, new IrConstantInt(IrType.I32, 3), new IrConstantInt(IrType.I32, 1)]));
    join.Append(new IrRet(slice));

    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Strings);
    Assert.Multiple(() => {
      Assert.That(facts.For(phi).KnownByteAt(1), Is.Null);
      Assert.That(facts.For(phi).KnownByteAt(2), Is.EqualTo((byte)'Q'));
      Assert.That(facts.For(phi).KnownByteAt(3), Is.Null);
      Assert.That(facts.For(slice).ExactBytes, Is.EqualTo("Q"));
    });

    StringConstantFold.Run(module);

    var result = ((IrRet)join.Terminator!).Value as IrCall;
    Assert.That(result?.Callee is IrFunction { Name: "rt_str_const" }, Is.True);
    Assert.That((result!.GetOperand(1) as IrGlobalVariable)?.Bytes, Is.EqualTo("Q"u8.ToArray()));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Slice_GivenKnownPrefixAndUnknownTail_ThenLeftFoldsWithoutGuessingTail() {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var concat = module.AddFunction(new IrFunction("rt_str_concat", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]));
    var left = module.AddFunction(new IrFunction("rt_str_left", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var tail = new IrArgument(IrType.Ptr, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.Ptr, [tail]));
    var entry = function.CreateBlock("entry");
    var prefix = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    var joined = entry.Append(new IrCall(IrType.Ptr, concat, [prefix, tail]));
    var slice = entry.Append(new IrCall(IrType.Ptr, left, [joined, new IrConstantInt(IrType.I32, 2)]));
    entry.Append(new IrRet(slice));

    StringConstantFold.Run(module);

    var result = ((IrRet)entry.Terminator!).Value;
    Assert.That(result, Is.TypeOf<IrCall>());
    Assert.That(((IrCall)result!).GetOperand(1), Is.TypeOf<IrGlobalVariable>());
    Assert.That(((IrGlobalVariable)((IrCall)result!).GetOperand(1)).Bytes, Is.EqualTo("ab"u8.ToArray()));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void FirstByte_GivenEditedHandleInSlot_ThenOnlyUnclobberedLoadFolds(bool clobber) {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var assign = module.AddFunction(new IrFunction("rt_str_mid_assign", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1), new IrArgument(IrType.I32, 2),
        new IrArgument(IrType.Ptr, 3)]));
    var dup = module.AddFunction(new IrFunction("rt_str_dup", IrType.Ptr, [new IrArgument(IrType.Ptr, 0)]));
    var asc = module.AddFunction(new IrFunction("rt_str_asc", IrType.I32, [new IrArgument(IrType.Ptr, 0)]));
    var opaque = module.AddFunction(new IrFunction("opaque", IrType.Void));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var slot = entry.Append(new IrAlloca(IrType.Ptr));
    var target = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("xyz"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    var source = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("A"u8.ToArray()), new IrConstantInt(IrType.I32, 1)]));
    var edited = entry.Append(new IrCall(IrType.Ptr, assign,
      [target, new IrConstantInt(IrType.I32, 1), new IrConstantInt(IrType.I32, 1), source]));
    entry.Append(new IrStore(edited, slot));
    var load = entry.Append(new IrLoad(IrType.Ptr, slot));
    if (clobber)
      entry.Append(new IrCall(IrType.Void, opaque, []));
    var copy = entry.Append(new IrCall(IrType.Ptr, dup, [load]));
    var code = entry.Append(new IrCall(IrType.I32, asc, [copy]));
    entry.Append(new IrRet(code));

    StringConstantFold.Run(module);

    Assert.That(((IrRet)entry.Terminator!).Value is IrConstantInt { Value: 65 }, Is.EqualTo(!clobber));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase("rt_str_instr", 2)]
  [TestCase("rt_str_compare_eq", 1)]
  [TestCase("rt_str_compare", -1)]
  public void Observation_GivenKnownPrefix_ThenFoldsOnlyProvableAnswer(string name, int expected) {
    var module = new IrModule("test");
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var concat = module.AddFunction(new IrFunction("rt_str_concat", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]));
    var observe = module.AddFunction(new IrFunction(name, IrType.I32,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]));
    var tail = new IrArgument(IrType.Ptr, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.I32, [tail]));
    var entry = function.CreateBlock("entry");
    var prefix = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("abc"u8.ToArray()), new IrConstantInt(IrType.I32, 3)]));
    var joined = entry.Append(new IrCall(IrType.Ptr, concat, [prefix, tail]));
    var needle = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("bc"u8.ToArray()), new IrConstantInt(IrType.I32, 2)]));
    var answer = entry.Append(new IrCall(IrType.I32, observe, [joined, needle]));
    entry.Append(new IrRet(answer));

    StringConstantFold.Run(module);

    Assert.That(((IrRet)entry.Terminator!).Value is IrConstantInt c && c.Value == expected, Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Length_GivenDominatingBorrowedGuard_ThenOnlyUnclobberedSliceHasExactLength(bool clobber) {
    var module = new IrModule("test");
    var len = module.AddFunction(new IrFunction("rt_str_len_borrow", IrType.I32,
      [new IrArgument(IrType.Ptr, 0)]));
    var dup = module.AddFunction(new IrFunction("rt_str_dup", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0)]));
    var left = module.AddFunction(new IrFunction("rt_str_left", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var opaque = module.AddFunction(new IrFunction("opaque", IrType.Void));
    var handle = new IrArgument(IrType.Ptr, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.Ptr, [handle]));
    var entry = function.CreateBlock("entry");
    var yes = function.CreateBlock("yes");
    var no = function.CreateBlock("no");
    var measured = entry.Append(new IrCall(IrType.I32, len, [handle]));
    var condition = entry.Append(new IrCmp(IrCmpPred.Sge, measured, new IrConstantInt(IrType.I32, 3)));
    entry.Append(new IrCondBr(condition, yes, no));
    if (clobber)
      yes.Append(new IrCall(IrType.Void, opaque, []));
    var copy = yes.Append(new IrCall(IrType.Ptr, dup, [handle]));
    var slice = yes.Append(new IrCall(IrType.Ptr, left, [copy, new IrConstantInt(IrType.I32, 3)]));
    yes.Append(new IrRet(slice));
    no.Append(new IrRet(new IrNullPtr()));

    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Strings);
    Assert.That(facts.For(slice).ExactLength, Is.EqualTo(clobber ? (long?)null : 3L));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(0, "")]
  [TestCase(1, "A")]
  [TestCase(3, "Axx")]
  public void MidAssignment_GivenKnownTargetAndReplacement_ThenClipsWithoutGrowing(int size, string expected) {
    var module = new IrModule("test");
    var space = module.AddFunction(new IrFunction("rt_str_string", IrType.Ptr,
      [new IrArgument(IrType.I32, 0), new IrArgument(IrType.I32, 1)]));
    var literal = module.AddFunction(new IrFunction("rt_str_const", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1)]));
    var assign = module.AddFunction(new IrFunction("rt_str_mid_assign", IrType.Ptr,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I32, 1), new IrArgument(IrType.I32, 2),
        new IrArgument(IrType.Ptr, 3)]));
    var function = module.AddFunction(new IrFunction("main", IrType.Ptr));
    var entry = function.CreateBlock("entry");
    var target = entry.Append(new IrCall(IrType.Ptr, space,
      [new IrConstantInt(IrType.I32, size), new IrConstantInt(IrType.I32, 'x')]));
    var source = entry.Append(new IrCall(IrType.Ptr, literal,
      [module.AddStringConstant("AB"u8.ToArray()), new IrConstantInt(IrType.I32, 2)]));
    var edited = entry.Append(new IrCall(IrType.Ptr, assign,
      [target, new IrConstantInt(IrType.I32, 1), new IrConstantInt(IrType.I32, 1), source]));
    entry.Append(new IrRet(edited));

    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Strings).For(edited);
    Assert.That(facts.ExactLength, Is.EqualTo(size));
    Assert.That(facts.ExactBytes, Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Element_GivenAlternativeStores_ThenJoinsOnlyProvenValues(bool clobber) {
    var module = new IrModule("test");
    var flag = new IrArgument(IrType.I1, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.I32, [flag]));
    var opaque = module.AddFunction(new IrFunction("opaque", IrType.Void));
    var entry = function.CreateBlock("entry");
    var left = function.CreateBlock("left");
    var right = function.CreateBlock("right");
    var join = function.CreateBlock("join");
    var array = entry.Append(new IrAlloca(IrType.I32) { Count = 4 });
    var element = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 1), IrType.I32));
    entry.Append(new IrCondBr(flag, left, right));
    left.Append(new IrStore(new IrConstantInt(IrType.I32, 5), element));
    left.Append(new IrBr(join));
    right.Append(new IrStore(new IrConstantInt(IrType.I32, 9), element));
    if (clobber)
      right.Append(new IrCall(IrType.Void, opaque, []));
    right.Append(new IrBr(join));
    var load = join.Append(new IrLoad(IrType.I32, element));
    join.Append(new IrRet(load));

    var analyses = new IrAnalysisManager(function);
    var expected = clobber ? ValueRange.OfType(IrType.I32) : new ValueRange(5, 9);
    Assert.That(analyses.Get(IrAnalyses.Arrays).ElementRange(load), Is.EqualTo(expected));
    Assert.That(analyses.Get(IrAnalyses.Ranges)!.RangeOf(load), Is.EqualTo(expected));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Search_GivenKnownNeedleFromFill_ThenSelectsExistingSpecialisedSearch() {
    var module = new IrModule("test");
    var space = module.AddFunction(new IrFunction("rt_str_space", IrType.Ptr,
      [new IrArgument(IrType.I32, 0)]));
    var instr = module.AddFunction(new IrFunction("rt_str_instr", IrType.I32,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.Ptr, 1)]));
    var haystack = new IrArgument(IrType.Ptr, 0);
    var function = module.AddFunction(new IrFunction("main", IrType.I32, [haystack]));
    var entry = function.CreateBlock("entry");
    var needle = entry.Append(new IrCall(IrType.Ptr, space, [new IrConstantInt(IrType.I32, 5)]));
    var search = entry.Append(new IrCall(IrType.I32, instr, [haystack, needle]));
    entry.Append(new IrRet(search));

    Assert.That(ConstantInstrSpecialization.Run(module), Is.EqualTo(1));
    Assert.That(((IrRet)entry.Terminator!).Value is IrCall { Callee: IrFunction { Name: "rt_instr_horspool" } },
      Is.True);
    Assert.That(entry.Instructions.OfType<IrCall>().Any(c =>
      c.Callee is IrFunction { Name: "rt_str_free" } && ReferenceEquals(c.GetOperand(1), needle)), Is.True);
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Bounds_GivenRedimensionedDescriptor_ThenReportsLatestBounds() {
    var function = new IrFunction("test", IrType.Void);
    var entry = function.CreateBlock("entry");
    var lower = entry.Append(new IrAlloca(IrType.I32));
    var extent = entry.Append(new IrAlloca(IrType.I32));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, -2), lower));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 5), extent));
    var oldLower = entry.Append(new IrLoad(IrType.I32, lower));
    var oldExtent = entry.Append(new IrLoad(IrType.I32, extent));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 3), lower));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 9), extent));
    var newLower = entry.Append(new IrLoad(IrType.I32, lower));
    var newExtent = entry.Append(new IrLoad(IrType.I32, extent));
    entry.Append(new IrRet());
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Arrays);

    Assert.Multiple(() => {
      Assert.That(facts.DimensionBounds(oldLower, oldExtent), Is.EqualTo(new ValueRange(-2, 2)));
      Assert.That(facts.DimensionBounds(newLower, newExtent), Is.EqualTo(new ValueRange(3, 11)));
    });
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Element_GivenErasedStaticArray_ThenOnlyCoveredBytesAreZero(bool partial) {
    var module = new IrModule("test");
    var memset = module.AddFunction(new IrFunction("llvm.memset.p0.i32", IrType.Void,
      [new IrArgument(IrType.Ptr, 0), new IrArgument(IrType.I8, 1),
        new IrArgument(IrType.I32, 2), new IrArgument(IrType.I1, 3)]));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var array = entry.Append(new IrAlloca(IrType.I32) { Count = 4 });
    var element = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 2), IrType.I32));
    entry.Append(new IrCall(IrType.Void, memset, [array, new IrConstantInt(IrType.I8, 0),
      new IrConstantInt(IrType.I32, partial ? 9 : 16), new IrConstantInt(IrType.I1, 0)]));
    var load = entry.Append(new IrLoad(IrType.I32, element));
    entry.Append(new IrRet(load));

    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Arrays);
    Assert.That(facts.ElementRange(load), Is.EqualTo(partial ? ValueRange.OfType(IrType.I32) : ValueRange.Of(0)));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }

  [Test]
  public void Bounds_GivenAllocationAfterDescriptorStores_ThenPrivateBoundsSurviveAllocation() {
    var module = new IrModule("test");
    var allocator = module.AddFunction(new IrFunction("rt_arr_alloc", IrType.FarPtr, [new IrArgument(IrType.I32, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.Void));
    var entry = function.CreateBlock("entry");
    var lower = entry.Append(new IrAlloca(IrType.I32));
    var extent = entry.Append(new IrAlloca(IrType.I32));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, -2), lower));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 5), extent));
    entry.Append(new IrCall(IrType.FarPtr, allocator, [new IrConstantInt(IrType.I32, 20)]));
    var lo = entry.Append(new IrLoad(IrType.I32, lower));
    var size = entry.Append(new IrLoad(IrType.I32, extent));
    entry.Append(new IrRet());

    Assert.That(new IrAnalysisManager(function).Get(IrAnalyses.Arrays).DimensionBounds(lo, size),
      Is.EqualTo(new ValueRange(-2, 2)));
  }

  [TestCase("rt_arr_alloc", true)]
  [TestCase("rt_arr_alloc_nz", false)]
  public void Element_GivenFreshAllocation_ThenOnlyZeroingAllocatorProvesZero(string name, bool zeroed) {
    var module = new IrModule("test");
    var allocator = module.AddFunction(new IrFunction(name, IrType.FarPtr, [new IrArgument(IrType.I32, 0)]));
    var function = module.AddFunction(new IrFunction("main", IrType.I32));
    var entry = function.CreateBlock("entry");
    var data = entry.Append(new IrCall(IrType.FarPtr, allocator, [new IrConstantInt(IrType.I32, 16)]));
    var element = entry.Append(new IrGep(data, new IrConstantInt(IrType.I32, 3), IrType.I32));
    var load = entry.Append(new IrLoad(IrType.I32, element));
    entry.Append(new IrRet(load));
    var facts = new IrAnalysisManager(function).Get(IrAnalyses.Arrays);

    Assert.That(facts.ElementRange(load), Is.EqualTo(zeroed ? ValueRange.Of(0) : ValueRange.OfType(IrType.I32)));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void Element_GivenReachingStore_ThenOnlyUnclobberedLoadHasExactValue(bool clobber) {
    var module = new IrModule("test");
    var opaque = module.AddFunction(new IrFunction("opaque", IrType.Void));
    var function = module.AddFunction(new IrFunction("main", IrType.I1));
    var entry = function.CreateBlock("entry");
    var next = function.CreateBlock("next");
    var array = entry.Append(new IrAlloca(IrType.I32) { Count = 4 });
    var element = entry.Append(new IrGep(array, new IrConstantInt(IrType.I32, 2), IrType.I32));
    entry.Append(new IrStore(new IrConstantInt(IrType.I32, 17), element));
    entry.Append(new IrBr(next));
    if (clobber)
      next.Append(new IrCall(IrType.Void, opaque, []));
    var load = next.Append(new IrLoad(IrType.I32, element));
    var comparison = next.Append(new IrCmp(IrCmpPred.Eq, load, new IrConstantInt(IrType.I32, 17)));
    next.Append(new IrRet(comparison));

    RangeCheckElim.Run(function);

    Assert.That(((IrRet)next.Terminator!).Value is IrConstantInt { Value: 1 }, Is.EqualTo(!clobber));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
  }
}
