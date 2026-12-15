using PowerBasic.Compiler.CodeGen;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;
using PowerBasic.Compiler.Tests.Exec;
using PowerBasic.Compiler.Ir.Profiling;

namespace PowerBasic.Compiler.Tests.Ir;

[TestFixture]
public sealed class IrLoopTripCollectorTests {

  [Test]
  public void GivenNestedInvocations_WhenObserved_ThenRecordsCompletedCountsIndependently() {
    var condition = new IrArgument(IrType.I1, 0, "condition");
    var function = new IrFunction("nested", IrType.Void, [condition]);
    var entry = function.CreateBlock("entry");
    var outer = function.CreateBlock("outer");
    var inner = function.CreateBlock("inner");
    var body = function.CreateBlock("body");
    var latch = function.CreateBlock("latch");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(outer));
    outer.Append(new IrCondBr(condition, inner, exit));
    inner.Append(new IrCondBr(condition, body, latch));
    body.Append(new IrBr(inner));
    latch.Append(new IrBr(outer));
    exit.Append(new IrRet());
    var profile = new IrProfile();
    var collector = new IrLoopTripCollector(function, profile);

    // One outer activation, with inner trip counts two and zero.
    collector.ObserveEdge(entry, outer);
    collector.ObserveEdge(outer, inner);
    collector.ObserveEdge(inner, body);
    collector.ObserveEdge(body, inner);
    collector.ObserveEdge(inner, body);
    collector.ObserveEdge(body, inner);
    collector.ObserveEdge(inner, latch);
    collector.ObserveEdge(latch, outer);
    collector.ObserveEdge(outer, inner);
    collector.ObserveEdge(inner, latch);
    collector.ObserveEdge(latch, outer);
    collector.ObserveEdge(outer, exit);

    Assert.That(profile.TryGetLoopTrips(outer, out var outerTrips), Is.True);
    Assert.That(outerTrips.Histogram[2], Is.EqualTo(1));
    Assert.That(profile.TryGetLoopTrips(inner, out var innerTrips), Is.True);
    Assert.That(innerTrips.Histogram[2], Is.EqualTo(1));
    Assert.That(innerTrips.Histogram[0], Is.EqualTo(1));
  }

  [Test]
  public void GivenIncompleteInvocation_WhenTraceIsReset_ThenItIsNotRecorded() {
    var condition = new IrArgument(IrType.I1, 0);
    var function = new IrFunction("loop", IrType.Void, [condition]);
    var entry = function.CreateBlock("entry");
    var header = function.CreateBlock("header");
    var body = function.CreateBlock("body");
    var exit = function.CreateBlock("exit");
    entry.Append(new IrBr(header));
    header.Append(new IrCondBr(condition, body, exit));
    body.Append(new IrBr(header));
    exit.Append(new IrRet());
    var profile = new IrProfile();
    var collector = new IrLoopTripCollector(function, profile);
    collector.ObserveEdge(entry, header);
    collector.ObserveEdge(header, body);
    collector.ObserveEdge(body, header);
    collector.Reset();

    Assert.That(profile.TryGetLoopTrips(header, out _), Is.False);
    collector.ObserveEdge(entry, header);
    collector.ObserveEdge(header, exit);
    Assert.That(profile.TryGetLoopTrips(header, out var histogram), Is.True);
    Assert.That(histogram.TotalSamples, Is.EqualTo(1));
    Assert.That(histogram.Histogram[0], Is.EqualTo(1));
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(7)]
  public void Instrumentation_GivenAnExecutedLoop_ThenTheSinkReceivesTheActualCount(int bound) {
    var source = $$"""
      DIM i AS INTEGER
      DIM s AS INTEGER
      FOR i = 1 TO {{bound}}
        s = s + i
      NEXT i
      PRINT s
      END
      SUB RecordTrip(BYVAL functionId AS LONG, BYVAL headerId AS LONG, BYVAL trips AS LONG)
        PRINT "TRIP"; trips
      END SUB
      """;
    SemanticModel Bind(string program) {
      var model = Binder.Bind(Parser.Parse(Lexer.Tokenize(program, "T.BAS", Dialect.Pb36),
        "T.BAS", Dialect.Pb36), Dialect.Pb36);
      Assert.That(model.Errors, Is.Empty, string.Join("; ", model.Errors));
      return model;
    }
    var module = IrLowering.TryLowerModule(Bind(source), out var why);
    Assert.That(module, Is.Not.Null, why);
    var main = module!.FindFunction("main")!;
    var observer = module.Functions.Single(function => function.Name.Equals("RecordTrip", StringComparison.OrdinalIgnoreCase));
    Mem2Reg.Run(main);

    Assert.That(IrLoopTripInstrumentation.Insert(main, observer, 0, IrType.I32), Is.EqualTo(1));
    Assert.That(IrVerifier.Verify(module), Is.Empty);
    var codegen = new CodeGenerator(Bind(IrBasicWriter.Write(module))) { Optimize = false };
    var image = codegen.EmitExecutable();
    Assert.That(codegen.Errors, Is.Empty, string.Join("; ", codegen.Errors));
    var result = Cpu8086.Run(image);
    Assert.That(result.ExitCode, Is.Zero);
    var lines = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.Trim()).ToArray();
    Assert.That(lines, Has.Length.EqualTo(2));
    Assert.That(lines[0].StartsWith("TRIP", StringComparison.Ordinal), Is.True);
    Assert.That(long.Parse(lines[0][4..], System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(bound));
    Assert.That(int.Parse(lines[1], System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(bound * (bound + 1) / 2));
  }
}
