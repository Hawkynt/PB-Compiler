using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Tests.Asm;

[TestFixture]
public sealed class AssemblerAccessClusteringTests {

  [TestCase(false)]
  [TestCase(true)]
  public void RunSchedule_GivenIndependentLoads_WhenScheduled_ThenOrdersByAddress(bool laterCpu) {
    var asm = new Assembler { EnableSchedule = true, Allow386Jcc = laterCpu };
    asm.Mov(Reg.AX, Mem.Word(Reg.BP, 0));
    asm.Add(Reg.SI, Reg.DI);
    asm.Mov(Reg.BX, Mem.Word(Reg.BP, 4));
    asm.Mov(Reg.CX, Mem.Word(Reg.BP, 2));

    var expected = new Assembler();
    expected.Mov(Reg.AX, Mem.Word(Reg.BP, 0));
    expected.Mov(Reg.CX, Mem.Word(Reg.BP, 2));
    expected.Mov(Reg.BX, Mem.Word(Reg.BP, 4));
    expected.Add(Reg.SI, Reg.DI);
    Assert.That(asm.ToArray(), Is.EqualTo(expected.ToArray()));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void RunSchedule_GivenDescendingStores_WhenScheduled_ThenOrdersSignedOffsets(bool enabled) {
    var asm = new Assembler { EnableSchedule = enabled };
    asm.Mov(Mem.Word(Reg.BP, -2), Reg.AX);
    asm.Mov(Mem.Word(Reg.BP, -4), Reg.BX);

    var expected = new Assembler();
    if (enabled) {
      expected.Mov(Mem.Word(Reg.BP, -4), Reg.BX);
      expected.Mov(Mem.Word(Reg.BP, -2), Reg.AX);
    } else {
      expected.Mov(Mem.Word(Reg.BP, -2), Reg.AX);
      expected.Mov(Mem.Word(Reg.BP, -4), Reg.BX);
    }
    Assert.That(asm.ToArray(), Is.EqualTo(expected.ToArray()));
  }

  [Test]
  public void RunSchedule_GivenOutOfOrderByteStores_ThenClustersAdjacentBytes() {
    var asm = new Assembler { EnableSchedule = true };
    asm.Mov(Mem.Byte(Reg.BP, -4), (Imm)1);
    asm.Mov(Mem.Byte(Reg.BP, -2), (Imm)3);
    asm.Mov(Mem.Byte(Reg.BP, -3), (Imm)2);

    var expected = new Assembler();
    expected.Mov(Mem.Byte(Reg.BP, -4), (Imm)1);
    expected.Mov(Mem.Byte(Reg.BP, -3), (Imm)2);
    expected.Mov(Mem.Byte(Reg.BP, -2), (Imm)3);
    Assert.That(asm.ToArray(), Is.EqualTo(expected.ToArray()));
  }

  [Test]
  public void RunSchedule_GivenOverlappingStoreAndLoad_ThenPreservesDependency() =>
    _AssertUnchanged(asm => {
      asm.Mov(Mem.Word(Reg.BP, -3), Reg.AX);
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, -4));
      asm.Mov(Reg.CX, Mem.Word(Reg.BP, -4));
    });

  [Test]
  public void RunSchedule_GivenRegisterDependency_ThenPreservesDependency() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
      asm.Mov(Mem.Word(Reg.BP, 2), Reg.AX);
      asm.Mov(Mem.Word(Reg.BP, 2), Reg.BX);
    });

  [Test]
  public void RunSchedule_GivenEqualOffsets_ThenRetainsOriginalOrder() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 2));
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, 2));
      asm.Mov(Reg.CX, Mem.Word(Reg.BP, 2));
    });

  [Test]
  public void RunSchedule_GivenUnknownIndexedAccess_ThenDoesNotClusterAcrossIt() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, Reg.SI, 3));
      asm.Mov(Reg.CX, Mem.Word(Reg.BP, 2));
    });

  [Test]
  public void RunSchedule_GivenSegmentOverride_ThenDoesNotClusterAcrossIt() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, 3).Es());
      asm.Mov(Reg.CX, Mem.Word(Reg.BP, 2));
    });

  [Test]
  public void RunSchedule_GivenPotentiallyWrappingRange_ThenDoesNotClusterIt() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, short.MaxValue));
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, short.MinValue));
    });

  [Test]
  public void RunSchedule_GivenBoundLabel_ThenDoesNotClusterAcrossIt() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
      var target = asm.DefineLabel();
      asm.MarkLabel(target);
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, 2));
    });

  [Test]
  public void RunSchedule_GivenFixupBackedMemory_ThenDoesNotClusterAcrossIt() =>
    _AssertUnchanged(asm => {
      var cell = asm.DefineLabel();
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
      asm.Mov(Reg.BX, Mem.Word(cell));
      asm.Mov(Reg.CX, Mem.Word(Reg.BP, 2));
      asm.Ret();
      asm.MarkLabel(cell);
      asm.Dw(0x1234);
    });

  [Test]
  public void RunSchedule_GivenUnrecordedInstruction_ThenDoesNotClusterAcrossIt() =>
    _AssertUnchanged(asm => {
      asm.Mov(Reg.AX, Mem.Word(Reg.BP, 4));
      asm.Push(Reg.SI);
      asm.Mov(Reg.BX, Mem.Word(Reg.BP, 2));
    });

  private static void _AssertUnchanged(Action<Assembler> emit) {
    var faithful = new Assembler();
    var scheduled = new Assembler { EnableSchedule = true };
    emit(faithful);
    emit(scheduled);
    Assert.That(scheduled.ToArray(), Is.EqualTo(faithful.ToArray()));
  }
}
