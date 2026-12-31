using System.Text;
using PowerBasic.Compiler.Emit;
using PowerBasic.Compiler.Ir;
using PowerBasic.Compiler.Ir.Passes;
using PowerBasic.Compiler.Semantics;
using PowerBasic.Compiler.Syntax;

namespace PowerBasic.Compiler.Tests.Emit;

/// <summary>
/// How much of the real corpus <see cref="IrBasicWriter"/> can render, and - for everything it
/// cannot - which IR construct stopped it.
///
/// The writer is meant to replace <see cref="BasicWriter"/> eventually, and "eventually" needs a
/// number attached. This is that number, plus the ranked list of what to build next, measured the
/// same way the back end's own coverage is: run the production pipeline, try every function, tally
/// the refusals.
/// </summary>
[TestFixture]
public sealed class IrBasicWriterCensusTests {

  private static readonly string _repoRoot =
    Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

  [Category("Slow")]
  [Test]
  public void Write_GivenTheCorpus_ThenReportsWhatItCannotRenderYet() {
    var declines = new Dictionary<string, int>(StringComparer.Ordinal);
    int rendered = 0, functions = 0;
    var dir = Path.Combine(_repoRoot, "tests");
    Assume.That(Directory.Exists(dir), "no tests/*.BAS corpus present");

    // the census names upper-case .BAS programs only: Windows matches "*.BAS" case-insensitively,
    // so without the ordinal check a lower-case oracle such as tests/oracles/trace-formation.bas
    // would join the census there and nowhere else
    foreach (var file in Directory.EnumerateFiles(dir, "*.BAS", SearchOption.AllDirectories)
               .Where(f => Path.GetExtension(f).Equals(".BAS", StringComparison.Ordinal))
               .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) {
      var name = Path.GetFileName(file);
      IrModule? module;
      try {
        // the preprocessor, not the lexer - see BackendCoverageTests for what tokenizing directly costs
        var model = Binder.Bind(Parser.Parse(Preprocessor.Expand(file, new FileSourceProvider(), Dialect.Pb36), name, Dialect.Pb36), Dialect.Pb36);
        if (model.Errors.Count > 0)
          continue;
        module = IrLowering.TryLowerModule(model, out _);
        if (module is null)
          continue;
        IrMiddleEndPipeline.Standard().RunOnModule(module);
      } catch (Exception) {
        continue;
      }

      foreach (var fn in module.Functions) {
        if (fn.IsDeclaration)
          continue;
        ++functions;
        try {
          IrBasicWriter.Write(fn);
          ++rendered;
        } catch (IrBasicWriterException e) {
          declines[e.What] = declines.GetValueOrDefault(e.What) + 1;
        } catch (Exception e) {
          var key = e.GetType().Name;
          declines[key] = declines.GetValueOrDefault(key) + 1;
        }
      }
    }

    var report = new StringBuilder().AppendLine($"IR functions rendered back to BASIC: {rendered}/{functions}");
    foreach (var (reason, count) in declines.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal))
      report.AppendLine($"  {count,5}  {reason}");
    TestContext.Out.Write(report.ToString());

    // A floor: the writer may only get better at this. Replacing BasicWriter means driving the
    // denominator to the numerator, and every refusal above names one step of that.
    Assert.That(rendered, Is.GreaterThanOrEqualTo(_floor), "fewer IR functions render than used to:\n" + report);
  }

  /// <summary>
  /// The contract <see cref="BasicWriter"/> is held to, applied to the IR writer: the rendered text
  /// must be a program the <b>pb35 front end accepts</b>, not merely plausible source. That is the
  /// actual bar for replacing it - the back-emitter's job is down-translation to a dialect, and
  /// output that does not re-bind is not a translation of anything.
  ///
  /// Rendering and re-binding are counted separately on purpose. A module the writer refuses is a
  /// known gap; one it renders into text pb35 rejects is a BUG, and pinning them at one number would
  /// let the second hide behind the first.
  /// </summary>
  [Category("Slow")]
  [Test]
  public void Write_GivenTheCorpus_ThenWhatItRendersRebindsUnderPb35() {
    var dir = Path.Combine(_repoRoot, "tests");
    Assume.That(Directory.Exists(dir), "no tests/*.BAS corpus present");
    var rejected = new List<string>();
    var skipped = new List<string>();
    var reboundNames = new List<string>();

    // every dialect, each program lowered in the one it was WRITTEN in - a GW-BASIC or QuickBASIC
    // program goes in and pb35 comes out, which is the point of rendering from the IR rather than
    // from the tree the front end happened to parse
    // the census names upper-case .BAS programs only: Windows matches "*.BAS" case-insensitively,
    // so without the ordinal check a lower-case oracle such as tests/oracles/trace-formation.bas
    // would join the census there and nowhere else
    foreach (var file in Directory.EnumerateFiles(dir, "*.BAS", SearchOption.AllDirectories)
               .Where(f => Path.GetExtension(f).Equals(".BAS", StringComparison.Ordinal))
               .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) {
      var name = Path.GetFileName(file);
      var folder = Path.GetFileName(Path.GetDirectoryName(file)) ?? "";
      var dialect = DialectFacts.TryParse(folder, out var parsed) ? parsed : Dialect.Pb36;
      string rendered;
      try {
        var model = Binder.Bind(Parser.Parse(Preprocessor.Expand(file, new FileSourceProvider(), dialect), name, dialect), dialect);
        if (model.Errors.Count > 0) {
          skipped.Add($"{dialect.CanonicalName()}/{name}: does not bind - {model.Errors[0].Message}");
          continue;
        }
        var module = IrLowering.TryLowerModule(model, out var why);
        if (module is null) {
          skipped.Add($"{dialect.CanonicalName()}/{name}: not lowered - {why}");
          continue;
        }
        IrMiddleEndPipeline.Standard().RunOnModule(module);
        rendered = IrBasicWriter.Write(module);
      } catch (Exception e) {
        // a module the writer declines is measured above, but WHICH module stopped counting is not,
        // and a count that only ever moves by one is exactly the kind of drop nobody can diagnose
        skipped.Add($"{dialect.CanonicalName()}/{name}: {e.GetType().Name} - {e.Message}");
        continue;
      }

      try {
        var back = Binder.Bind(Parser.Parse(Lexer.Tokenize(rendered, "RT.BAS", Dialect.Pb35), "RT.BAS", Dialect.Pb35), Dialect.Pb35);
        if (back.Errors.Count > 0)
          rejected.Add($"{dialect.CanonicalName()}/{name}: {back.Errors[0].Message}");
        else
          reboundNames.Add($"{dialect.CanonicalName()}/{name}");
      } catch (Exception e) {
        rejected.Add($"{dialect.CanonicalName()}/{name}: {e.Message}");
      }
    }

    TestContext.Out.WriteLine($"modules rendered and re-bound under pb35: {reboundNames.Count}, "
      + $"rejected: {rejected.Count}, never reached the writer: {skipped.Count}");
    foreach (var r in rejected.Take(20))
      TestContext.Out.WriteLine("  REJECTED " + r);
    foreach (var s in skipped)
      TestContext.Out.WriteLine("  skipped  " + s);

    Assert.That(rejected, Is.Empty,
      "the IR writer produced text the pb35 front end rejects:" + Environment.NewLine
      + string.Join(Environment.NewLine, rejected));
    // Pinned by NAME rather than by count, because a count over a corpus cannot tell "the compiler
    // got worse" from "the corpus got harder". Both happened here: the floor of 95 was real when it
    // was set, and adding one optimization-battery scenario - a MIN%/MAX% fold, in a file that
    // accumulates every scenario there is - took it to 94 without a line of the compiler changing.
    // A count says only that the number moved. A set says which program stopped, and adding a
    // program the writer cannot yet render leaves it alone instead of quietly lowering the bar.
    Assert.That(reboundNames, Is.EquivalentTo(_reboundUnderPb35),
      "the set of modules that render and re-bind has changed - the skip list above says why each one did not reach the writer");
  }

  /// <summary>
  /// Every corpus program the IR writer renders into text the pb35 front end accepts. 79 at the
  /// first measurement, 80 with SHARED globals, 94 once each program was lowered in the dialect it
  /// was written in, 95 with the TYPE-variable render fixed - and then back to 94 when an
  /// optimization-battery scenario using MIN%/MAX% was added, which is why this is a set now.
  /// O0303 adds PRTUSING once constant USING fields become ordinary literal prints.
  /// O0037 adds 15 fractional FOR fixtures confirmed to render and re-bind.
  /// O0111 adds 15 affine-loop oracle fixtures, all of which render and re-bind under pb35.
  /// O0394 adds LITHOT, its hot-loop literal placement oracle fixture.
  /// The PB 3.6 showcase adds DECLS; its other programs do not reach the writer yet.
  ///
  /// Add a name when a program starts re-binding. Removing one is a regression and needs a reason.
  /// </summary>
  private static readonly string[] _reboundUnderPb35 = [
    // basica/DEADTEXT.BAS and gw/DEADTEXT.BAS were here and are deliberately not any more. They used
    // to spell the dead text as `IF 0 THEN <garbage>`, which is wrong for these dialects: BASICA and
    // GW-BASIC parse a whole LINE at a time, so the false condition stops the garbage EXECUTING, not
    // its being parsed. The programs now jump OVER a line (`IF -1 GOTO 50`), which is the only text a
    // deferred interpreter genuinely never reads - and that line survives into the IR as a call the
    // writer renders and pb35 then rejects. The material is right now and the round trip is the gap.
    "basica/DIFF01.BAS",
    "basica/O0286.BAS", // O0286 scalar-observation fixture, confirmed by smoke census
    "basica/LOADHOIS.BAS",
    "basica/SLIDEWIN.BAS",
    "basica/O0135.BAS",
    "basica/WORDFILL.BAS",
    "basica/O0126.BAS",
    "basica/LOOPDIST.BAS",
    "basica/O0111.BAS",
    "basica/SKEW125.BAS",
    "basica/PATHPROP.BAS",
    "basica/RSQRT.BAS",
    "basica/SHUTDOWN.BAS",
    "gw/DIFF01.BAS",
    "gw/LOOPDIST.BAS",
    "gw/MBFSGN.BAS",
    "gw/O0286.BAS",
    "gw/LOADHOIS.BAS",
    "gw/SLIDEWIN.BAS",
    "gw/O0135.BAS",
    "gw/WORDFILL.BAS",
    "gw/O0126.BAS",
    "gw/O0111.BAS",
    "gw/SKEW125.BAS",
    "gw/PATHPROP.BAS",
    "gw/RSQRT.BAS",
    "gw/SHUTDOWN.BAS",
    "pb21/DIFF01.BAS",
    "pb21/DIFF02.BAS",
    "pb21/LOADHOIS.BAS",
    "pb21/SLIDEWIN.BAS",
    "pb21/O0135.BAS",
    "pb21/WORDFILL.BAS",
    "pb21/O0126.BAS",
    "pb21/LOOPDIST.BAS",
    "pb30/LOOPDIST.BAS",
    "pb21/O0111.BAS",
    "pb21/O0037.BAS",
    "pb21/SKEW125.BAS",
    "pb21/PATHPROP.BAS",
    "pb21/RSQRT.BAS",
    "pb21/SHUTDOWN.BAS",
    "pb30/QUIRK30.BAS",
    "pb30/LOADHOIS.BAS",
    "pb30/SLIDEWIN.BAS",
    "pb30/O0135.BAS",
    "pb30/WORDFILL.BAS",
    "pb30/O0126.BAS",
    "pb36/DLITSNG.BAS",  // #899: D-exponent literals
    "qb10/LONGNAME.BAS", // #900: CLNG/CVL/MKL$ as variable names before QB 4.0
    "qb20/LONGNAME.BAS",
    "qb30/LONGNAME.BAS",
    "pb36/AFFINE.BAS",  // O0110: runtime affine loops render and re-bind under pb35
    "pb36/DECLS.BAS",   // tests/showcase: PB 3.6 declarations and initializers
    "pb30/O0111.BAS",
    "pb30/O0037.BAS",
    "pb30/SKEW125.BAS",
    "pb30/PATHPROP.BAS",
    "pb30/RSQRT.BAS",
    "pb30/SHUTDOWN.BAS",
    "pb36/ARITH.BAS",
    "pb36/COLDDED.BAS", // O0391 cleanup paths round-trip through the IR writer
    "pb36/CTRL.BAS",
    "pb36/CYCLES.BAS",   // O0177 cycle comparison fixture renders and re-binds
    "pb36/COUNTDOWN.BAS",
    "pb36/DIFF01.BAS",
    "pb36/DIFF03.BAS",
    "pb36/DIFF04.BAS",
    "pb36/DIFF06.BAS",
    "pb36/DIFF09.BAS",   // data pointers: @p reads and writes render as the loads and stores they are
    "pb36/DIFF10.BAS",   // optimizer now leaves a writer-supported scalar form
    "pb36/DIFF100.BAS",
    "pb36/DIFF101.BAS",
    "pb36/DIFF102.BAS",
    "pb36/DIFF103.BAS",
    "pb36/DIFF104.BAS",
    "pb36/DIFF106.BAS",
    "pb36/DIFF107.BAS",
    "pb36/DIFF108.BAS",
    "pb36/DIFF109.BAS",
    "pb36/DIFF110.BAS",
    "pb36/DIFF112.BAS",
    "pb36/DIFF113.BAS",
    "pb36/DIFF115.BAS",
    // #621: DIFF116's oversized decimals are exact wide integers in pb36, not FLOATs.
    // The writer cannot yet down-translate their word-buffer helpers to pb35.
    "pb36/DIFF15.BAS",
    "pb36/DIFF18.BAS",
    "pb36/DIFF22.BAS",
    "pb36/DIFF23.BAS",   // unsigned BYTE constants retain their positive value when written back
    "pb36/DIFF24.BAS",
    "pb36/DIFF25.BAS",
    "pb36/DIFF26.BAS",
    "pb36/DIFF31.BAS",
    "pb36/DIFF33.BAS",
    "pb36/DIFF35.BAS",
    "pb36/DIFF36.BAS",
    "pb36/DIFF38.BAS",
    "pb36/DIFF39.BAS",
    "pb36/DIFF42.BAS",
    "pb36/DIFF43.BAS",
    "pb36/DIFF44.BAS",
    "pb36/DIFF47.BAS",
    "pb36/DIFF48.BAS",
    "pb36/DIFF49.BAS",
    "pb36/DIFF50.BAS",
    "pb36/DIFF51.BAS",
    "pb36/DIFF52.BAS",
    "pb36/DIFF53.BAS",
    "pb36/DIFF55.BAS",
    "pb36/DIFF59.BAS",
    "pb36/DIFF62.BAS",
    "pb36/DIFF63.BAS",
    "pb36/DIFF64.BAS",
    "pb36/DIFF65.BAS",
    "pb36/DIFF66.BAS",
    "pb36/DIFF67.BAS",
    "pb36/DIFF68.BAS",
    "pb36/DIFF69.BAS",
    "pb36/DIFF70.BAS",
    "pb36/DIFF71.BAS",
    "pb36/DIFF72.BAS",
    "pb36/DIFF73.BAS",
    "pb36/DIFF75.BAS",
    "pb36/DIFF76.BAS",
    "pb36/DIFF77.BAS",
    "pb36/DIFF78.BAS",
    "pb36/DIFF79.BAS",
    "pb36/DIFF80.BAS",
    "pb36/DIFF81.BAS",
    "pb36/DIFF82.BAS",
    "pb36/DIFF83.BAS",
    "pb36/DIFF85.BAS",
    "pb36/DIFF87.BAS",
    "pb36/DIFF88.BAS",
    "pb36/DIFF89.BAS",
    "pb36/DIFF90.BAS",
    "pb36/DIFF91.BAS",
    "pb36/DIFF92.BAS",
    "pb36/DIFF93.BAS",
    "pb36/DIFF94.BAS",
    "pb36/DIFF95.BAS",
    "pb36/DIFF96.BAS",
    "pb36/DIFF97.BAS",
    "pb36/DIFF99.BAS",
    "pb36/DIFF128.BAS", // O0059 resolves nested constant aggregate addresses
    "pb36/DIFF134.BAS",
    "pb36/DIFF138.BAS",
    "pb36/DIFF139.BAS", // O0228 arithmetic-series differential fixture
    "pb36/DIFFO368.BAS", // O0368 terminal CASE arm differential fixture
    "pb36/FAMCONV.BAS", // #601: number and string conversions every dialect battery shares
    "pb36/FLOATDEM.BAS", // O0012 shared differential fixture renders and re-binds
    "pb36/DIFF140.BAS", // O0080 shared division battery renders and rebinds under PB35
    "pb36/FIXPOINT.BAS", // O0075 fixed-point oracle fixture renders and re-binds
    "pb36/HELLO.BAS",
    "pb36/INCRLV.BAS",
    "pb36/INSTRC.BAS",
    "pb36/LITHOT.BAS",  // O0394 hot-loop literal placement oracle fixture
    "pb36/LITPOOL.BAS", // O0011 literal overlap oracle fixture rebinds under pb35
    "pb36/MULCONST.BAS", // O0078 portable constant-multiply oracle fixture
    "pb36/LOOPDIST.BAS",
    "pb36/LOOPPEEL.BAS",
    "pb36/MIXPREC.BAS",
    "pb36/LOOPDEP.BAS", // O0172 affine-dependence oracle fixture renders and re-binds
    "pb36/LOOPINT.BAS", // O0122 nested-loop fixture renders and re-binds under pb35
    "pb36/NARROW.BAS",
    "pb36/O0090.BAS",
    "pb36/PARTIAL.BAS",  // O0164 mixed static and dynamic argument differential fixture
    "pb36/PACKABS.BAS", // O0258 packed absolute-value differential fixture
    "pb36/O0390.BAS",   // side-entry fixture renders and rebinds under pb35
    "pb36/O0094.BAS",   // conditional-arm inversion differential fixture
    "pb36/O0091.BAS",    // byte-widening oracle renders and re-binds under PB35
    "pb36/NEGIDIOM.BAS", // O0077 portable negation fixture rebinds under pb35
    "pb36/O0099.BAS",   // bit-test dispatch fixture renders and re-binds under pb35
    "pb36/O0105.BAS",   // cold-block splitting oracle fixture successfully renders and re-binds
    "pb36/O0111.BAS",
    "pb36/O0107.BAS",
    "pb36/O0020.BAS",   // finite computation-loop oracle fixture also renders and re-binds
    "pb36/O0073.BAS",   // shared idiom oracle fixture renders and re-binds under pb35
    "pb36/O0222.BAS",
    "pb36/O0218.BAS",   // range-invariant comparison folding oracle fixture
    "pb36/O0158.BAS",
    "pb36/PRTUSING.BAS", // O0303 removes the otherwise unsupported constant rt_using_field call
    "pb36/RANGES.BAS",
    "pb36/REG386.BAS",   // O0058 fixture rebinds under pb35 (smoke run 4079)
    "pb36/REASSOC.BAS",
    "pb36/RELRANGE.BAS", // O0157 relational range differential fixture
    "pb36/RSQRT.BAS",
    "pb36/SHAREDG.BAS",
    "pb36/SROA.BAS",    // O0059 snapshot and field-liveness differential fixture
    "pb36/SLIDEWIN.BAS",
    "pb36/SPNARROW.BAS", // O0309 differential fixture renders and re-binds under pb35
    "pb36/STRBLDR.BAS", // O0294 shared builder fixture renders and re-binds
    "pb36/STRHEAP.BAS",
    "pb36/VECSEL.BAS",  // O0256 conditional word selection fixture successfully rebinds
    "pb36/STRSELF.BAS", // O0179 shared portable fixture, lowered under the default census dialect
    "pb36/LOADBND.BAS", // O0173: checked conditional array read
    "pb36/LOADHOIS.BAS",
    "pb36/O0135.BAS",
    "pb36/WORDFILL.BAS",
    "pb36/O0126.BAS",
    "pb36/O0037.BAS",
    "pb36/TILING.BAS",
    "pb36/SKEW125.BAS",
    "pb36/PATHPROP.BAS",
    "pb36/SHUTDOWN.BAS",
    // pb36's exact 64-bit text (rt_fprint_i64x) lets these reach the writer; with a DWORD constant
    // spelled with its own suffix (IrBasicWriter.Literal) each prints what its original prints
    "pb36/DIFF05.BAS",
    "pb36/DIFF58.BAS",
    "pb36/DIFF61.BAS",
    "pb36/FNCALLDW.BAS",
    "pb36/O0243.BAS",
    "pb36/O0286.BAS",
    "pds70/DIFF02.BAS",
    "pds70/O0286.BAS",
    "pds70/LOADHOIS.BAS",
    "pds70/SLIDEWIN.BAS",
    "pds70/O0135.BAS",
    "pds70/WORDFILL.BAS",
    "pds70/O0126.BAS",
    "pds70/LOOPDIST.BAS",
    "pds70/O0111.BAS",
    "pds70/O0037.BAS",
    "pds70/SKEW125.BAS",
    "pds70/PATHPROP.BAS",
    "pds70/RSQRT.BAS",
    "pds70/SHUTDOWN.BAS",
    "pds71/DIFF02.BAS",
    "pds71/O0286.BAS",
    "pds71/LOADHOIS.BAS",
    "pds71/SLIDEWIN.BAS",
    "pds71/O0135.BAS",
    "pds71/WORDFILL.BAS",
    "pds71/O0126.BAS",
    "pds71/LOOPDIST.BAS",
    "pds71/O0111.BAS",
    "pds71/O0037.BAS",
    "pds71/SKEW125.BAS",
    "pds71/PATHPROP.BAS",
    "pds71/RSQRT.BAS",
    "pds71/SHUTDOWN.BAS",
    "qb10/DIFF02.BAS",
    "qb10/O0286.BAS",
    "qb10/LOADHOIS.BAS",
    "qb10/SLIDEWIN.BAS",
    "qb10/O0135.BAS",
    "qb10/WORDFILL.BAS",
    "qb10/O0126.BAS",
    "qb10/LOOPDIST.BAS",
    "qb10/O0111.BAS",
    "qb10/O0037.BAS",
    "qb10/SKEW125.BAS",
    "qb10/PATHPROP.BAS",
    "qb10/RSQRT.BAS",
    "qb10/SHUTDOWN.BAS",
    "qb20/DIFF02.BAS",
    "qb20/O0286.BAS",
    "qb20/LOADHOIS.BAS",
    "qb20/SLIDEWIN.BAS",
    "qb20/O0135.BAS",
    "qb20/WORDFILL.BAS",
    "qb20/O0126.BAS",
    "qb20/LOOPDIST.BAS",
    "qb20/O0111.BAS",
    "qb20/O0037.BAS",
    "qb20/SKEW125.BAS",
    "qb20/PATHPROP.BAS",
    "qb20/RSQRT.BAS",
    "qb20/SHUTDOWN.BAS",
    "qb30/DIFF02.BAS",
    "qb30/O0286.BAS",
    "qb30/LOADHOIS.BAS",
    "qb30/SLIDEWIN.BAS",
    "qb30/O0135.BAS",
    "qb30/WORDFILL.BAS",
    "qb30/O0126.BAS",
    "qb30/LOOPDIST.BAS",
    "qb30/O0111.BAS",
    "qb30/O0037.BAS",
    "qb30/SKEW125.BAS",
    "qb30/PATHPROP.BAS",
    "qb30/RSQRT.BAS",
    "qb30/SHUTDOWN.BAS",
    "qb40/DIFF02.BAS",
    "qb40/O0286.BAS",
    "qb40/LOADHOIS.BAS",
    "qb40/SLIDEWIN.BAS",
    "qb40/O0135.BAS",
    "qb40/WORDFILL.BAS",
    "qb40/O0126.BAS",
    "qb40/LOOPDIST.BAS",
    "qb40/O0111.BAS",
    "qb40/O0037.BAS",
    "qb40/SKEW125.BAS",
    "qb40/PATHPROP.BAS",
    "qb40/RSQRT.BAS",
    "qb40/SHUTDOWN.BAS",
    "qb45/DIFF02.BAS",
    "qb45/O0286.BAS",
    "qb45/LOADHOIS.BAS",
    "qb45/SLIDEWIN.BAS",
    "qb45/O0135.BAS",
    "qb45/WORDFILL.BAS",
    "qb45/O0126.BAS",
    "qb45/LOOPDIST.BAS",
    "qb45/O0111.BAS",
    "qb45/O0037.BAS",
    "qb45/SKEW125.BAS",
    "qb45/PATHPROP.BAS",
    "qb45/RSQRT.BAS",
    "qb45/SHUTDOWN.BAS",
    "qbasic/DIFF01.BAS",
    "qbasic/O0286.BAS",
    "qbasic/LOADHOIS.BAS",
    "qbasic/SLIDEWIN.BAS",
    "qbasic/O0135.BAS",
    "qbasic/WORDFILL.BAS",
    "qbasic/O0126.BAS",
    "qbasic/LOOPDIST.BAS",
    "qbasic/O0111.BAS",
    "qbasic/O0037.BAS",
    "qbasic/SKEW125.BAS",
    "qbasic/PATHPROP.BAS",
    "qbasic/RSQRT.BAS",
    "qbasic/SHUTDOWN.BAS",
    "tb10/DIFF01.BAS",
    "tb10/O0286.BAS",
    "tb10/LOADHOIS.BAS",
    "tb10/SLIDEWIN.BAS",
    "tb10/O0135.BAS",
    "tb10/WORDFILL.BAS",
    "tb10/O0126.BAS",
    "tb10/LOOPDIST.BAS",
    "tb10/O0111.BAS",
    "tb10/O0037.BAS",
    "tb10/SKEW125.BAS",
    "tb10/PATHPROP.BAS",
    "tb10/RSQRT.BAS",
    "tb10/SHUTDOWN.BAS",
    "tb11/DIFF01.BAS",
    "tb11/O0286.BAS",
    "tb11/LOADHOIS.BAS",
    "tb11/SLIDEWIN.BAS",
    "tb11/O0135.BAS",
    "tb11/WORDFILL.BAS",
    "tb11/O0126.BAS",
    "tb11/LOOPDIST.BAS",
    "tb11/O0111.BAS",
    "tb11/O0037.BAS",
    "tb11/SKEW125.BAS",
    // The smoke census confirmed all fifteen new O0290 oracle fixtures render and rebind.
    "basica/O0290.BAS",
    "gw/O0290.BAS",
    "pb21/O0290.BAS",
    "pb30/O0290.BAS",
    "pb36/O0290.BAS",
    "pds70/O0290.BAS",
    "pds71/O0290.BAS",
    "qb10/O0290.BAS",
    "qb20/O0290.BAS",
    "qb30/O0290.BAS",
    "qb40/O0290.BAS",
    "qb45/O0290.BAS",
    "qbasic/O0290.BAS",
    "tb10/O0290.BAS",
    "tb11/O0290.BAS",
    // O0150: every new portable word-conditional fixture rendered and rebound in CI.
    "basica/VECWORD.BAS",
    "gw/VECWORD.BAS",
    "pb21/VECWORD.BAS",
    "pb30/VECWORD.BAS",
    "pb36/VECWORD.BAS",
    "pds70/VECWORD.BAS",
    "pds71/VECWORD.BAS",
    "qb10/VECWORD.BAS",
    "qb20/VECWORD.BAS",
    "qb30/VECWORD.BAS",
    "qb40/VECWORD.BAS",
    "qb45/VECWORD.BAS",
    "qbasic/VECWORD.BAS",
    "tb10/VECWORD.BAS",
    "tb11/VECWORD.BAS",
    "tb11/PATHPROP.BAS",
    "tb11/RSQRT.BAS",
    "tb11/SHUTDOWN.BAS",
    // #602: the intrinsic-name oracle program of the releases that predate the later built-ins
    "basica/INTRNAMA.BAS",
    "gw/INTRNAMA.BAS",
    "qb10/INTRNAMA.BAS",
    "qb20/INTRNAMA.BAS",
    "qb30/INTRNAMA.BAS",
  ];

  private const int _floor = 173;   // 13 at the first measurement; +scalar slots, +PRINT, +file I/O, +arrays,
                                   // +globals, +string and math intrinsics, +exact truncation
}
