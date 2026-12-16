using PowerBasic.Compiler.Asm;

namespace PowerBasic.Compiler.Runtime;

/// <summary>
/// Line drawing for SCREEN 13 (320x200x256, linear A000:y*320+x), built on the <c>rt_pset</c> pixel
/// primitive next door.
///
/// The parameters travel in memory rather than in registers, which is a departure from the rest of
/// this runtime. <c>LINE</c> takes up to six of them - two endpoints, a colour and a style mask - and
/// there are not six free registers on an 8086 once the drawing loop has claimed its own. The cells
/// are written by the caller immediately before the call, exactly as the ON ERROR triple is.
///
/// <c>rt_gx1</c>/<c>rt_gy1</c> double as PB's "last point referenced", which is what makes
/// <c>LINE -(x, y)</c> mean anything: with no start point the line begins wherever the previous
/// graphics statement left off. Every entry here updates it, and so does <c>PSET</c>.
/// </summary>
public sealed partial class DosRuntime {

  /// <summary>Bresenham line between the two points in the parameter cells.</summary>
  public Label Line { get; private set; } = null!;

  /// <summary>The four edges of the rectangle the two points span (LINE ... , B).</summary>
  public Label LineBox { get; private set; } = null!;

  /// <summary>The solid rectangle the two points span (LINE ... , BF).</summary>
  public Label LineFill { get; private set; } = null!;

  /// <summary>The full circle of radius rt_gr about (rt_gx1, rt_gy1) - the midpoint algorithm.</summary>
  public Label Circle { get; private set; } = null!;

  /// <summary>CIRCLE's arc and aspect forms: the parametric walk from rt_gastart to rt_gaend.</summary>
  public Label Arc { get; private set; } = null!;

  /// <summary>
  /// <c>rt_arc</c>: the angle stepped from start to end, plotting cosine and sine of it.
  ///
  /// The full circle next door is the integer midpoint walk and stays that way - it is exact and
  /// needs no x87. This is for the forms that one cannot express: a start and end angle, and an
  /// aspect ratio. Parametric rather than a midpoint ELLIPSE because aspect then costs nothing (it
  /// simply scales the sine) and no 32-bit arithmetic is needed, where the ellipse's radius squared
  /// leaves 16 bits at a radius of 181 on a screen 320 wide.
  ///
  /// The step is one over the radius, which is about a pixel of arc per plot - fine enough to leave
  /// no gaps and coarse enough not to plot the same pixel a dozen times.
  ///
  /// y is SUBTRACTED because the screen counts rows downward while the angle turns anticlockwise,
  /// which is what makes an arc from 0 to pi/2 the upper right quadrant rather than the lower.
  /// </summary>
  private void EmitArc(Assembler asm) {
    var loop = asm.DefineLabel();
    var done = asm.DefineLabel();
    var afterWalk = asm.DefineLabel();
    var plotArcPixel = asm.DefineLabel();
    var plotEllipseQuad = asm.DefineLabel();
    var arcCoordinates = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var returnFromArc = asm.DefineLabel();

    // Shared pixel plot for both the full-ellipse Bresenham walk and the parametric arc walk.
    // AX = x, BX = y; preserves SI and DI.
    asm.MarkLabel(plotArcPixel);
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_gcolor")));
    if (this.EnableTargetOptimizations) {
      var genericPixel = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_planar_arc_active")), (Imm)0);
      asm.Je(genericPixel);
      asm.Call(asm.Lbl("rt_planar_raster_plot"));
      asm.Ret();
      asm.MarkLabel(genericPixel);
    }
    asm.Call(this.Pset);
    asm.Ret();

    // Scale minor axis of (AX = px, BX = py) using QuickBASIC's rounded aspect scaling and plot
    // all four symmetric quadrant points around (rt_gcx, rt_gcy). Preserves SI and DI.
    asm.MarkLabel(plotEllipseQuad);
    asm.Mov(Mem.Word(asm.Lbl("rt_gax")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gay")), Reg.BX);
    {
      var scaleWide = asm.DefineLabel();
      var scaled = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_arc_tall")), (Imm)0);
      asm.Je(scaleWide);
      asm.Fild(Mem.Word(asm.Lbl("rt_gax")));
      asm.Fdiv(Mem.Qword(asm.Lbl("rt_gaspect")));
      asm.Fistp(Mem.Word(asm.Lbl("rt_gax")));
      asm.Jmp(scaled);
      asm.MarkLabel(scaleWide);
      asm.Fild(Mem.Word(asm.Lbl("rt_gay")));
      asm.Fmul(Mem.Qword(asm.Lbl("rt_gaspect")));
      asm.Fistp(Mem.Word(asm.Lbl("rt_gay")));
      asm.MarkLabel(scaled);
    }
    void PlotQuad(bool negX, bool negY) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcx")));
      if (negX)
        asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gax")));
      else
        asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_gax")));
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gcy")));
      if (negY)
        asm.Sub(Reg.BX, Mem.Word(asm.Lbl("rt_gay")));
      else
        asm.Add(Reg.BX, Mem.Word(asm.Lbl("rt_gay")));
      asm.Call(plotArcPixel);
    }
    PlotQuad(false, false);
    PlotQuad(true, false);
    PlotQuad(false, true);
    PlotQuad(true, true);
    asm.Ret();

    // ST0 holds the angle and is preserved; return the rounded endpoint in the shared cells.
    asm.MarkLabel(arcCoordinates);
    asm.Fld(St.St0);                                       // x = cx + r*cos t (or r*cos(t)/aspect)
    asm.Fcos();
    {
      var xScaled = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_arc_tall")), (Imm)0);
      asm.Je(xScaled);
      asm.Fdiv(Mem.Qword(asm.Lbl("rt_gaspect")));
      asm.MarkLabel(xScaled);
    }
    asm.Fimul(Mem.Word(asm.Lbl("rt_gr")));
    asm.Fiadd(Mem.Word(asm.Lbl("rt_gcx")));
    asm.Fistp(Mem.Word(asm.Lbl("rt_gax")));

    asm.Fld(St.St0);                                       // y = cy - r*sin(t)*min(aspect,1)
    asm.Fsin();
    {
      var yScaled = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_arc_tall")), (Imm)0);
      asm.Jne(yScaled);
      asm.Fmul(Mem.Qword(asm.Lbl("rt_gaspect")));
      asm.MarkLabel(yScaled);
    }
    asm.Fimul(Mem.Word(asm.Lbl("rt_gr")));
    asm.Fchs();
    asm.Fiadd(Mem.Word(asm.Lbl("rt_gcy")));
    asm.Fistp(Mem.Word(asm.Lbl("rt_gay")));
    asm.Ret();

    // Microsoft BASIC's omitted aspect compensates for nonsquare pixels
    // on a 4:3 monitor: 4 * height / (3 * width). Query the live mode,
    // since a SCREEN statement (or inline assembly) may have changed it.
    asm.MarkLabel("rt_arc_default");
    asm.Push(Reg.AX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    EmitGraphicsDimensions(asm);
    asm.Shl(Reg.DX, 2);
    asm.Mov(Reg.AX, Reg.CX);
    asm.Shl(Reg.CX, 1);
    asm.Add(Reg.CX, Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_arc_ratio_num")), Reg.DX);
    asm.Mov(Mem.Word(asm.Lbl("rt_arc_ratio_den")), Reg.CX);
    asm.Fild(Mem.Word(asm.Lbl("rt_arc_ratio_num")));
    asm.Fidiv(Mem.Word(asm.Lbl("rt_arc_ratio_den")));
    asm.Fstp(Mem.Qword(asm.Lbl("rt_gaspect")));
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.AX);

    this.Arc = asm.MarkLabel("rt_arc");
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);

    EmitValidateCircleRasterArguments(asm, invalid);
    foreach (var angle in new[] { "rt_gastart", "rt_gaend" }) {
      // Reject infinities and NaNs before the floating-point comparison.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(angle), 6));
      asm.And(Reg.AX, (Imm)0x7FF0);
      asm.Cmp(Reg.AX, (Imm)0x7FF0);
      asm.Je(invalid);
      asm.Fld(Mem.Qword(asm.Lbl(angle)));
      asm.Fabs();
      asm.Fcomp(Mem.Qword(asm.Lbl("rt_arc_angle_limit")));
      asm.FstswAx();
      asm.Sahf();
      asm.Ja(invalid);
    }
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gaspect"), 6));
    asm.Cmp(Reg.AX, (Imm)0x7FF0);
    asm.Jae(invalid); // negative, infinity or NaN
    for (var offset = 0; offset < 6; offset += 2)
      asm.Or(Reg.AX, Mem.Word(asm.Lbl("rt_gaspect"), offset));
    asm.Jz(invalid);
    asm.Mov(Mem.Word(asm.Lbl("rt_window_draw_pending")), (Imm)0);

    // A negative endpoint denotes a solid radius, not a clockwise angle.
    // Normalize its sign before unwrapping, but remember each request separately.
    foreach (var (angle, spoke) in new[] {
      ("rt_gastart", "rt_arc_start_spoke"), ("rt_gaend", "rt_arc_end_spoke"),
    }) {
      var nonnegative = asm.DefineLabel();
      asm.Mov(Mem.Byte(asm.Lbl(spoke)), (Imm)0);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(angle), 6));
      asm.Test(Reg.AX, (Imm)0x8000);
      asm.Jz(nonnegative);
      asm.And(Reg.AX, (Imm)0x7FFF);
      asm.Mov(Mem.Word(asm.Lbl(angle), 6), Reg.AX);
      for (var offset = 0; offset < 6; offset += 2)
        asm.Or(Reg.AX, Mem.Word(asm.Lbl(angle), offset));
      asm.Jz(nonnegative); // signed zero is still zero, not a radius
      asm.Mov(Mem.Byte(asm.Lbl(spoke)), (Imm)1);
      asm.MarkLabel(nonnegative);
    }

    if (this.EnableTargetOptimizations) {
      var begin = asm.DefineLabel();
      var planar = asm.DefineLabel();
      asm.Mov(Mem.Byte(asm.Lbl("rt_planar_arc_active")), (Imm)0);
      // The spoke uses the ordinary LINE entry, never a nested planar raster session.
      asm.Cmp(Mem.Byte(asm.Lbl("rt_arc_start_spoke")), (Imm)0);
      asm.Jne(begin);
      asm.Cmp(Mem.Byte(asm.Lbl("rt_arc_end_spoke")), (Imm)0);
      asm.Jne(begin);

      // Conservative, provably in-bounds ellipse/arc subset:
      // 0 <= aspect < 1, radius 1..230, and all possible rounded
      // coordinates at least two pixels inside the Mode 12 viewport.
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(begin);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gr")), (Imm)1);
      asm.Jl(begin);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gr")), (Imm)230);
      asm.Jg(begin);
      // Reject invalid centers before adding a radius, so signed 16-bit
      // coordinate arithmetic cannot wrap into an apparently valid bound.
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcx")), (Imm)0);
      asm.Jl(begin);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcx")), (Imm)639);
      asm.Jg(begin);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcy")), (Imm)0);
      asm.Jl(begin);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcy")), (Imm)479);
      asm.Jg(begin);
      // IEEE-754 DOUBLE high word: positive finite aspect < 1.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gaspect"), 6));
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(begin);
      asm.Cmp(Reg.AX, (Imm)0x3FF0);
      asm.Jge(begin);
      // For bounded trigonometric arguments, x87 FSIN/FCOS must return
      // values in [-1,1]. Exclude negative/NaN/huge angle encodings:
      // outside their range the x87 may leave the operand unchanged.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gastart"), 6));
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(begin);
      asm.Cmp(Reg.AX, (Imm)0x4020); // 8.0
      asm.Jae(begin);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gaend"), 6));
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(begin);
      asm.Cmp(Reg.AX, (Imm)0x4020);
      asm.Jae(begin);
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gr")));
      asm.Add(Reg.BX, 2);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcx")));
      asm.Sub(Reg.AX, Reg.BX);
      asm.Jl(begin);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcx")));
      asm.Add(Reg.AX, Reg.BX);
      asm.Cmp(Reg.AX, (Imm)639);
      asm.Jg(begin);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcy")));
      asm.Sub(Reg.AX, Reg.BX);
      asm.Jl(begin);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcy")));
      asm.Add(Reg.AX, Reg.BX);
      asm.Cmp(Reg.AX, (Imm)479);
      asm.Jg(begin);
      EmitCertifiedPlanarBranch(asm, planar);
      asm.Jmp(begin);
      asm.MarkLabel(planar);
      EmitPlanarRasterBegin(asm);
      asm.Mov(Mem.Byte(asm.Lbl("rt_planar_arc_active")), (Imm)1);
      asm.MarkLabel(begin);
    }

    // Angles lie on a circle, not an ordered interval. Unwrap an end
    // preceding the start for the nonnegative, bounded angle domain.
    {
      var ordered = asm.DefineLabel();
      asm.Fld(Mem.Qword(asm.Lbl("rt_gastart")));
      asm.Fcomp(Mem.Qword(asm.Lbl("rt_gaend")));
      asm.FstswAx();
      asm.Sahf();
      asm.Jbe(ordered);
      asm.Fld(Mem.Qword(asm.Lbl("rt_gaend")));
      asm.Fadd(Mem.Qword(asm.Lbl("rt_arc_turn")));
      asm.Fstp(Mem.Qword(asm.Lbl("rt_gaend")));
      asm.MarkLabel(ordered);
    }

    // QuickBASIC's CIRCLE aspect ratio specifies y-radius/x-radius:
    // for aspect > 1 the supplied radius is the Y radius, not the X
    // radius. Preserve the existing x=r, y=r*aspect interpretation for
    // smaller ratios, but use x=r/aspect, y=r for larger ratios.
    asm.Mov(Mem.Byte(asm.Lbl("rt_arc_tall")), (Imm)0);
    {
      var aspectReady = asm.DefineLabel();
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gaspect"), 6));
      asm.Cmp(Reg.AX, (Imm)0x3FF0);
      asm.Jl(aspectReady);
      asm.Cmp(Reg.AX, (Imm)0x8000);
      asm.Jae(aspectReady);
      asm.Mov(Mem.Byte(asm.Lbl("rt_arc_tall")), (Imm)1);
      asm.MarkLabel(aspectReady);
    }

    // Guard a non-positive radius before pushing anything onto the x87 stack.
    asm.Cmp(Mem.Word(asm.Lbl("rt_gr")), (Imm)0);
    asm.Jle(afterWalk);

    // Full ellipses (start = 0, end = 2*pi, finite positive aspect, bounded radius) use Microsoft
    // QuickBASIC / GW-BASIC's exact integer Bresenham circle walk with rounded minor-axis scaling:
    // symmetric across all four quadrants, gap-free, and pixel-identical to genuine QB 4.5.
    {
      var parametric = asm.DefineLabel();
      var ellipseLoop = asm.DefineLabel();
      var ellipseShrink = asm.DefineLabel();
      var ellipseNext = asm.DefineLabel();
      var twoPiBits = BitConverter.DoubleToInt64Bits(Math.PI * 2);

      asm.Cmp(Mem.Word(asm.Lbl("rt_gr")), 8192);
      asm.Jg(parametric);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gastart"), 0));
      asm.Or(Reg.AX, Mem.Word(asm.Lbl("rt_gastart"), 2));
      asm.Or(Reg.AX, Mem.Word(asm.Lbl("rt_gastart"), 4));
      asm.Or(Reg.AX, Mem.Word(asm.Lbl("rt_gastart"), 6));
      asm.Test(Reg.AX, Reg.AX);
      asm.Jnz(parametric);
      for (var word = 0; word < 4; ++word) {
        var expected = unchecked((short)((twoPiBits >> (word * 16)) & 0xFFFF));
        asm.Cmp(Mem.Word(asm.Lbl("rt_gaend"), word * 2), (Imm)expected);
        asm.Jne(parametric);
      }
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gaspect"), 6));
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jle(parametric);
      asm.Cmp(Reg.AX, (Imm)0x7FF0);
      asm.Jge(parametric);

      asm.Xor(Reg.SI, Reg.SI);                              // x = 0
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_gr")));          // y = r
      asm.Mov(Reg.AX, 1);
      asm.Sub(Reg.AX, Reg.DI);
      asm.Mov(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);        // d = 1 - r

      asm.MarkLabel(ellipseLoop);
      asm.Cmp(Reg.SI, Reg.DI);
      asm.Jg(afterWalk);

      asm.Mov(Reg.AX, Reg.SI);
      asm.Mov(Reg.BX, Reg.DI);
      asm.Call(plotEllipseQuad);
      asm.Mov(Reg.AX, Reg.DI);
      asm.Mov(Reg.BX, Reg.SI);
      asm.Call(plotEllipseQuad);

      asm.Cmp(Mem.Word(asm.Lbl("rt_gerr")), (Imm)0);
      asm.Jge(ellipseShrink);
      asm.Mov(Reg.AX, Reg.SI);
      asm.Add(Reg.AX, Reg.AX);
      asm.Add(Reg.AX, 3);
      asm.Add(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);
      asm.Jmp(ellipseNext);

      asm.MarkLabel(ellipseShrink);
      asm.Mov(Reg.AX, Reg.SI);
      asm.Sub(Reg.AX, Reg.DI);
      asm.Add(Reg.AX, Reg.AX);
      asm.Add(Reg.AX, 5);
      asm.Add(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);
      asm.Dec(Reg.DI);

      asm.MarkLabel(ellipseNext);
      asm.Inc(Reg.SI);
      asm.Jmp(ellipseLoop);

      asm.MarkLabel(parametric);
    }

    asm.Fld1();
    asm.Fidiv(Mem.Word(asm.Lbl("rt_gr")));
    asm.Fstp(Mem.Qword(asm.Lbl("rt_gastep")));

    asm.Fld(Mem.Qword(asm.Lbl("rt_gastart")));            // ST0 = t, kept for the whole walk
    asm.MarkLabel(loop);
    asm.Fcom(Mem.Qword(asm.Lbl("rt_gaend")));
    asm.Fstsw(Mem.Word(this._scratch, 16));
    asm.Mov(Reg.AX, Mem.Word(this._scratch, 16));
    asm.Sahf();
    asm.Ja(done);                                          // past the end angle

    asm.Call(arcCoordinates);

    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gax")));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gay")));
    asm.Call(plotArcPixel);

    // Clamp the final step to the endpoint instead of skipping its pixel.
    asm.Fcom(Mem.Qword(asm.Lbl("rt_gaend")));
    asm.FstswAx();
    asm.Sahf();
    asm.Jae(done);
    asm.Fadd(Mem.Qword(asm.Lbl("rt_gastep")));
    asm.Fcom(Mem.Qword(asm.Lbl("rt_gaend")));
    asm.FstswAx();
    asm.Sahf();
    asm.Jbe(loop);
    asm.Fstp(St.St0);
    asm.Fld(Mem.Qword(asm.Lbl("rt_gaend")));
    asm.Jmp(loop);

    asm.MarkLabel(done);
    asm.Fstp(St.St0);                                      // drop t
    asm.MarkLabel(afterWalk);

    var noSpokes = asm.DefineLabel();
    asm.Cmp(Mem.Word(asm.Lbl("rt_gr")), (Imm)0);
    asm.Jle(noSpokes);
    foreach (var (angle, spoke) in new[] {
      ("rt_gastart", "rt_arc_start_spoke"), ("rt_gaend", "rt_arc_end_spoke"),
    }) {
      var skip = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl(spoke)), (Imm)0);
      asm.Je(skip);
      asm.Fld(Mem.Qword(asm.Lbl(angle)));
      asm.Call(arcCoordinates);
      asm.Fstp(St.St0);
      foreach (var (source, target) in new[] {
        ("rt_gcx", "rt_gx1"), ("rt_gcy", "rt_gy1"), ("rt_gax", "rt_gx2"), ("rt_gay", "rt_gy2"),
      }) {
        asm.Mov(Reg.AX, Mem.Word(asm.Lbl(source)));
        asm.Mov(Mem.Word(asm.Lbl(target)), Reg.AX);
      }
      asm.Mov(Mem.Word(asm.Lbl("rt_gstyle")), (Imm)(-1));
      asm.Call(this.Line);
      asm.MarkLabel(skip);
    }
    asm.MarkLabel(noSpokes);

    // the last point referenced ends at the centre, as it does after a full CIRCLE
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcx")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcy")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);

    if (this.EnableTargetOptimizations) {
      var noPlanarEnd = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_planar_arc_active")), (Imm)0);
      asm.Je(noPlanarEnd);
      EmitPlanarRasterEnd(asm);
      asm.MarkLabel(noPlanarEnd);
    }
    asm.Jmp(returnFromArc);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Call(this.Raise);
    asm.MarkLabel(returnFromArc);

    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    if (this.EnableTargetOptimizations) {
      asm.MarkLabel("rt_planar_arc_active");
      asm.Db(0);
    }

    asm.MarkLabel("rt_arc_turn");
    asm.Dq(Math.PI * 2);
    asm.MarkLabel("rt_arc_angle_limit");
    asm.Dq((double)(float)6.283186); // documented approximate 2*pi
    foreach (var cell in new[] { "rt_arc_tall", "rt_arc_start_spoke", "rt_arc_end_spoke" }) {
      asm.MarkLabel(cell);
      asm.Db(0);
    }
    foreach (var cell in new[] { "rt_gax", "rt_gay", "rt_arc_ratio_num", "rt_arc_ratio_den" }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }
    foreach (var cell in new[] { "rt_gastart", "rt_gaend", "rt_gaspect", "rt_gastep" }) {
      asm.MarkLabel(cell);
      asm.Dq(0.0);
    }
  }

  /// <summary>The flood fill bounded by rt_gpbord, seeded at (rt_gx1, rt_gy1) - PAINT.</summary>
  public Label Paint { get; private set; } = null!;

  /// <summary>
  /// Spans the fill can have outstanding at once. A scanline fill pushes one seed per contiguous run
  /// on the row above and below the one it just filled, so the depth is the number of separate runs
  /// still to visit rather than the pixel count - a filled rectangle never needs more than two.
  /// Shapes with many disjoint fingers need more, and QuickBASIC answers those with "Out of memory"
  /// rather than a partial fill, so this does too.
  ///
  /// The size is a compromise the runtime trimmer only half solves. This stack is four bytes an entry
  /// of image, and the trimmer drops the whole PAINT section for a program that does not fill - but
  /// only with the optimizer on, so an unoptimized build carries it whatever it draws. 128 spans is
  /// half a kilobyte, comfortably more than any convex shape needs. Putting the stack on the machine
  /// stack instead (SUB SP at entry, SS:BP-relative addressing) would cost the image nothing at all
  /// and is the right answer; it is more assembly than this first cut wanted to be.
  /// </summary>
  private const int _paintSpans = 128;

  private void EmitGraphicsProcedures(Assembler asm) {
    this.EmitLine(asm);
    this.EmitLineBox(asm);
    this.EmitLineFill(asm);
    this.EmitCircle(asm);
    this.EmitArc(asm);
    if (this.EnableTargetOptimizations)
      EmitPlanarRasterHelpers(asm);
  }

  /// <summary>GET: the rectangle between the two points captured into an array.</summary>
  public Label GGet { get; private set; } = null!;

  /// <summary>PUT: the captured rectangle drawn back at a point, under one of the five actions.</summary>
  public Label GPut { get; private set; } = null!;

  /// <summary>
  /// <c>GET (x1,y1)-(x2,y2), a%(0)</c> and <c>PUT (x,y), a%(0)[, verb]</c> - sprite capture and blit.
  ///
  /// The array holds QuickBASIC's layout: a word of width in BITS, a word of height in pixels, then
  /// the bytes row by row. Width is in bits rather than pixels because the format predates 256-colour
  /// modes, where a pixel was a bit; at eight bits per pixel it is simply the pixel count times eight,
  /// and storing it that way is what lets an array DIMmed by the usual 4 + INT((x*bpp+7)/8)*y formula
  /// be the right size.
  ///
  /// PUT's five actions are the point of the statement: XOR is the default because drawing the same
  /// sprite twice erases it, which is how everything moved on screen before there were sprites in
  /// hardware. PRESET is PSET's complement, not "restore".
  ///
  /// The buffer segment and offset travel in cells rather than ES:DI, because rt_point and rt_pset
  /// both take ES for the frame buffer - they save and restore it, so the cursor survives the call,
  /// but only if it was not living in ES to begin with.
  /// </summary>
  // Single-plane sprite geometry is independent of the VGA acceleration.
  // Cache the bits per pixel, log2(bits per pixel) and palette mask.
  private static void EmitSinglePlaneSpriteLayout(Assembler asm, Label invalid) {
    var mono = asm.DefineLabel();
    var cga = asm.DefineLabel();
    var done = asm.DefineLabel();
    asm.Call(asm.Lbl("rt_graphics_mode"));
    asm.And(Reg.AL, (Imm)0x7F);
    asm.Cmp(Reg.AL, (Imm)4);
    asm.Je(cga);
    asm.Cmp(Reg.AL, (Imm)5);
    asm.Je(cga);
    asm.Cmp(Reg.AL, (Imm)6);
    asm.Je(mono);
    asm.Cmp(Reg.AL, (Imm)0x11);
    asm.Je(mono);
    asm.Cmp(Reg.AL, (Imm)0x13);
    asm.Jne(invalid);
    asm.Mov(Reg.AX, 8);
    asm.Mov(Reg.CX, 3);
    asm.Mov(Reg.DL, (Imm)255);
    asm.Jmp(done);
    asm.MarkLabel(cga);
    asm.Mov(Reg.AX, 2);
    asm.Mov(Reg.CX, 1);
    asm.Mov(Reg.DL, (Imm)3);
    asm.Jmp(done);
    asm.MarkLabel(mono);
    asm.Mov(Reg.AX, 1);
    asm.Xor(Reg.CX, Reg.CX);
    asm.Mov(Reg.DL, (Imm)1);
    asm.MarkLabel(done);
    asm.Mov(Mem.Word(asm.Lbl("rt_gp_bpp")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gp_shift")), Reg.CX);
    asm.Mov(Mem.Byte(asm.Lbl("rt_gp_mask")), Reg.DL);
  }

  private void EmitGetPutProcedures(Assembler asm) {
    var planarGet = asm.DefineLabel();
    var planarPut = asm.DefineLabel();
    this.GGet = asm.MarkLabel("rt_gget");
    EmitFourPlaneModeBranch(asm, planarGet);
    {
      var rowLoop = asm.DefineLabel();
      var colLoop = asm.DefineLabel();
      var nextRow = asm.DefineLabel();
      var rowsDone = asm.DefineLabel();
      var invalid = asm.DefineLabel();
      var partialByte = asm.DefineLabel();
      var byteReady = asm.DefineLabel();
      var xOrdered = asm.DefineLabel();
      var yOrdered = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Push(Reg.ES);
      asm.Cld();

      // either corner may be given first, exactly as LINE's box takes them
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gx2")));
      asm.Cmp(Reg.AX, Reg.BX);
      asm.Jle(xOrdered);
      asm.Xchg(Reg.AX, Reg.BX);
      asm.MarkLabel(xOrdered);
      asm.Mov(Mem.Word(asm.Lbl("rt_gbx1")), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_gbx2")), Reg.BX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gy2")));
      asm.Cmp(Reg.AX, Reg.BX);
      asm.Jle(yOrdered);
      asm.Xchg(Reg.AX, Reg.BX);
      asm.MarkLabel(yOrdered);
      asm.Mov(Mem.Word(asm.Lbl("rt_gby1")), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_gby2")), Reg.BX);

      EmitValidateGetBounds(asm, invalid);
      EmitSinglePlaneSpriteLayout(asm, invalid);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_gbufseg")));
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_gbufofs")));
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gbx2")));
      asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gbx1")));
      asm.Inc(Reg.AX);
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gp_shift")));
      asm.Shl(Reg.AX, Reg.CL);                          // width in bits
      asm.Mov(Mem.Word(asm.Lbl("rt_gp_width_bits")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gby2")));
      asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gby1")));
      asm.Inc(Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_gph")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gp_width_bits")));
      asm.Add(Reg.AX, (Imm)7);
      asm.Shr(Reg.AX, 3);
      EmitValidateSpriteRows(asm, invalid);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gp_width_bits")));
      asm.Stosw();
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gph")));
      asm.Stosw();

      asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_gby1")));
      asm.MarkLabel(rowLoop);
      asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_gby2")));
      asm.Jg(rowsDone);
      asm.Mov(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_gp_acc")), (Imm)0);
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gbx1")));
      asm.MarkLabel(colLoop);
      asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_gbx2")));
      asm.Jg(nextRow);
      asm.Mov(Reg.AX, Reg.CX);
      asm.Mov(Reg.BX, Reg.SI);
      asm.Push(Reg.CX);
      asm.Call(this.Point);                             // AL = the pixel; ES and DI survive it
      asm.And(Reg.AL, Mem.Byte(asm.Lbl("rt_gp_mask")));
      asm.Mov(Reg.DL, Reg.AL);
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gp_acc")));
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gp_bpp")));
      asm.Shl(Reg.AL, Reg.CL);
      asm.Or(Reg.AL, Reg.DL);
      asm.Mov(Mem.Byte(asm.Lbl("rt_gp_acc")), Reg.AL);
      asm.Add(Mem.Word(asm.Lbl("rt_gp_bits")), Reg.CX);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)8);
      asm.Jne(partialByte);
      asm.Stosb();
      asm.Mov(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_gp_acc")), (Imm)0);
      asm.MarkLabel(partialByte);
      asm.Pop(Reg.CX);
      asm.Inc(Reg.CX);
      asm.Jmp(colLoop);
      asm.MarkLabel(nextRow);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)0);
      asm.Je(byteReady);
      asm.Mov(Reg.CX, 8);
      asm.Sub(Reg.CX, Mem.Word(asm.Lbl("rt_gp_bits")));
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gp_acc")));
      asm.Shl(Reg.AL, Reg.CL);
      asm.Stosb();
      asm.MarkLabel(byteReady);
      asm.Inc(Reg.SI);
      asm.Jmp(rowLoop);
      asm.MarkLabel(rowsDone);

      asm.Pop(Reg.ES);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
      asm.MarkLabel(invalid);
      asm.Mov(Reg.AX, (Imm)5);
      asm.Call(this.Raise);
      asm.Jmp(rowsDone);
    }
    this.EmitPlanarGet(asm, planarGet);

    this.GPut = asm.MarkLabel("rt_gput");
    EmitFourPlaneModeBranch(asm, planarPut);
    {
      var rowLoop = asm.DefineLabel();
      var colLoop = asm.DefineLabel();
      var nextRow = asm.DefineLabel();
      var rowsDone = asm.DefineLabel();
      var invalid = asm.DefineLabel();
      var combined = asm.DefineLabel();
      var doPreset = asm.DefineLabel();
      var doAnd = asm.DefineLabel();
      var doOr = asm.DefineLabel();
      var doXor = asm.DefineLabel();
      var haveByte = asm.DefineLabel();
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Push(Reg.ES);
      asm.Cld();

      EmitSinglePlaneSpriteLayout(asm, invalid);
      asm.Mov(Reg.ES, Mem.Word(asm.Lbl("rt_gbufseg")));
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_gbufofs")));
      EmitValidateSpriteHeader(asm, invalid);
      asm.Mov(Reg.AX, Mem.Word(Reg.DI).Seg(Reg.ES));
      asm.Mov(Mem.Word(asm.Lbl("rt_gp_width_bits")), Reg.AX);
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gp_bpp")));
      asm.Dec(Reg.CX);
      asm.Test(Reg.AX, Reg.CX);
      asm.Jnz(invalid);
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gp_shift")));
      asm.Shr(Reg.AX, Reg.CL);                               // bits back to pixels
      asm.Mov(Mem.Word(asm.Lbl("rt_gpw")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(Reg.DI, 2).Seg(Reg.ES));
      asm.Mov(Mem.Word(asm.Lbl("rt_gph")), Reg.AX);
      EmitValidatePutBounds(asm, invalid);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gp_width_bits")));
      asm.Add(Reg.AX, (Imm)7);
      asm.Shr(Reg.AX, 3);
      EmitValidateSpriteRows(asm, invalid);
      asm.Add(Reg.DI, (Imm)4);

      asm.Xor(Reg.SI, Reg.SI);                          // SI = row within the sprite
      asm.MarkLabel(rowLoop);
      asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_gph")));
      asm.Jge(rowsDone);
      asm.Mov(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)0);
      asm.Xor(Reg.CX, Reg.CX);                          // CX = column within the sprite
      asm.MarkLabel(colLoop);
      asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_gpw")));
      asm.Jge(nextRow);

      asm.Push(Reg.CX);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)0);
      asm.Jne(haveByte);
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Inc(Reg.DI);
      asm.Mov(Mem.Byte(asm.Lbl("rt_gp_acc")), Reg.AL);
      asm.Mov(Mem.Word(asm.Lbl("rt_gp_bits")), (Imm)8);
      asm.MarkLabel(haveByte);
      asm.Mov(Reg.CX, 8);
      asm.Sub(Reg.CX, Mem.Word(asm.Lbl("rt_gp_bpp")));
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gp_acc")));
      asm.Shr(Reg.AL, Reg.CL);
      asm.And(Reg.AL, Mem.Byte(asm.Lbl("rt_gp_mask")));
      asm.Mov(Reg.DL, Reg.AL);
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gp_acc")));
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gp_bpp")));
      asm.Shl(Reg.AL, Reg.CL);
      asm.Mov(Mem.Byte(asm.Lbl("rt_gp_acc")), Reg.AL);
      asm.Sub(Mem.Word(asm.Lbl("rt_gp_bits")), Reg.CX);
      asm.Pop(Reg.CX);
      asm.Mov(Reg.AX, Reg.CX);
      asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));     // target x
      asm.Mov(Reg.BX, Reg.SI);
      asm.Add(Reg.BX, Mem.Word(asm.Lbl("rt_gy1")));     // target y

      // PSET writes the byte through; the other four need what is already on screen
      asm.Cmp(Mem.Word(asm.Lbl("rt_gverb")), (Imm)0);
      asm.Je(combined);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gverb")), (Imm)1);
      asm.Je(doPreset);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Call(this.Point);                             // AL = the screen pixel
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gverb")), (Imm)2);
      asm.Je(doAnd);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gverb")), (Imm)3);
      asm.Je(doOr);
      asm.MarkLabel(doXor);
      asm.Xor(Reg.DL, Reg.AL);
      asm.Jmp(combined);
      asm.MarkLabel(doAnd);
      asm.And(Reg.DL, Reg.AL);
      asm.Jmp(combined);
      asm.MarkLabel(doOr);
      asm.Or(Reg.DL, Reg.AL);
      asm.Jmp(combined);
      asm.MarkLabel(doPreset);
      asm.Not(Reg.DL);                                  // PRESET is PSET's complement
      asm.And(Reg.DL, Mem.Byte(asm.Lbl("rt_gp_mask")));
      asm.MarkLabel(combined);

      asm.Mov(Reg.AX, Reg.CX);
      asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
      asm.Mov(Reg.BX, Reg.SI);
      asm.Add(Reg.BX, Mem.Word(asm.Lbl("rt_gy1")));
      asm.Push(Reg.CX);
      asm.Call(this.Pset);
      asm.Pop(Reg.CX);
      asm.Inc(Reg.CX);
      asm.Jmp(colLoop);
      asm.MarkLabel(nextRow);
      asm.Inc(Reg.SI);
      asm.Jmp(rowLoop);
      asm.MarkLabel(rowsDone);

      asm.Pop(Reg.ES);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
      asm.MarkLabel(invalid);
      asm.Mov(Reg.AX, (Imm)5);
      asm.Call(this.Raise);
      asm.Jmp(rowsDone);
    }
    this.EmitPlanarPut(asm, planarPut);

    foreach (var cell in new[] {
      "rt_gbufseg", "rt_gbufofs", "rt_gverb", "rt_gpw", "rt_gph", "rt_gp_bpp", "rt_gp_shift", "rt_gp_bits",
      "rt_gp_width_bits",
    }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }
    asm.MarkLabel("rt_gbufcap");
    asm.Dd(0u);
    asm.MarkLabel("rt_gp_mask");
    asm.Db(0);
    asm.MarkLabel("rt_gp_acc");
    asm.Db(0);
  }

  /// <summary>
  /// <c>rt_paint</c>: the scanline flood fill behind <c>PAINT (x, y), paint, border</c>.
  ///
  /// A pixel belongs to the region when it is neither the border colour nor already the paint colour.
  /// The second half of that is what makes the fill terminate - without it a filled pixel is still
  /// fillable and the seeds never run out.
  ///
  /// Scanline rather than four-way: pop a seed, walk left and right to the ends of its run, fill the
  /// whole run at once, then push ONE seed for each contiguous run on the row above and the row
  /// below. Four-way pushes a seed per pixel and would need thousands of them for a shape this one
  /// crosses in a few dozen; the stack below is sized for spans because of it.
  ///
  /// The state lives in memory cells like the rest of this file - a fill needs x, the two run ends,
  /// the row, the row being scanned and a cursor along it, which is more than the 8086 has registers
  /// to spare once the pixel primitives have taken theirs.
  /// </summary>
  internal void EmitPaint(Assembler asm) {
    var fillable = asm.DefineLabel("rt_paint_ok");
    var notFillable = asm.DefineLabel();
    var okDone = asm.DefineLabel();
    var popLoop = asm.DefineLabel();
    var done = asm.DefineLabel();
    var scanLeft = asm.DefineLabel();
    var scanLeftDone = asm.DefineLabel();
    var scanRight = asm.DefineLabel();
    var scanRightDone = asm.DefineLabel();
    var fillRun = asm.DefineLabel();
    var fillDone = asm.DefineLabel();
    var packedFill = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarFill = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarCheck = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var neighbourRow = asm.DefineLabel();
    var scanRow = asm.DefineLabel();
    var scanRowDone = asm.DefineLabel();
    var inRun = asm.DefineLabel();
    var skipRun = asm.DefineLabel();
    var overflow = asm.DefineLabel();
    var illegalColor = asm.DefineLabel();
    var paletteReady = asm.DefineLabel();
    var adaptivePrefetch = this.EnableTargetOptimizations && this.EnableAdaptivePaintPrefetch
      ? asm.DefineLabel("rt_paint_prefetch") : null;

    this.Paint = asm.MarkLabel("rt_paint");
    var status = asm.Lbl("rt_paint_status");
    var returned = asm.DefineLabel();
    asm.Call(status);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Je(returned);
    asm.Call(this.Raise);
    asm.MarkLabel(returned);
    asm.Ret();

    // A DRAW parser owns a string while painting. Return a status so it can release that string
    // (and unwind nested X commands) before raising; ordinary PAINT keeps its raising wrapper.
    asm.MarkLabel(status);
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    // The seed stack comes off the MACHINE stack. As static data it was half a kilobyte of zeros in
    // every image, because the trimmer that drops this whole section only runs with the optimizer on
    // - an unoptimized build carried it whatever it drew. Here it costs nothing until PAINT is
    // called. [BP+DI] is one of the four base+index modes the 8086 has and addresses through SS,
    // which is where BP already points.
    asm.Push(Reg.BP);
    asm.Mov(Reg.BP, Reg.SP);
    asm.Sub(Reg.SP, (Imm)(_paintSpans * 4));
    asm.Mov(Mem.Word(Reg.BP, 12), (Imm)0); // Saved AX becomes the status result.
    EmitPaintPaletteLimit(asm);
    asm.Cmp(Reg.CX, (Imm)0xFFFF);
    asm.Je(illegalColor);
    asm.Cmp(Mem.Word(asm.Lbl("rt_gpbord")), Reg.CX);
    asm.Ja(illegalColor);
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
    asm.Jne(paletteReady);
    asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), Reg.CX);
    asm.Ja(illegalColor);
    asm.MarkLabel(paletteReady);
    // Cache the physical dimensions once per flood fill, including BIOS fallback modes.
    EmitGraphicsDimensions(asm);
    asm.Mov(Mem.Word(asm.Lbl("rt_paint_width")), Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_paint_height")), Reg.DX);
    asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mode12")), (Imm)0);
    if (this.EnableTargetOptimizations) {
      // PAINT performs no user callbacks that could change the video mode.
      // Cache packed-screen eligibility once: the fallback previously
      // performed BIOS INT 10h/0Fh for every tested seed and neighbor pixel.
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mode13")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mode12_certified")), (Imm)0);
      var packed = asm.DefineLabel();
      var afterPacked = asm.DefineLabel();
      asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
      asm.Jne(afterPacked);
      EmitPackedModeBranch(asm, packed);
      asm.Jmp(afterPacked);
      asm.MarkLabel(packed);
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mode13")), (Imm)1);
      asm.MarkLabel(afterPacked);
    }
    {
      var mode12 = asm.DefineLabel();
      var modeReady = asm.DefineLabel();
      asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
      asm.Jne(modeReady);
      EmitPlanarModeBranch(asm, mode12);
      asm.Jmp(modeReady);
      asm.MarkLabel(mode12);
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mode12")), (Imm)1);
      if (this.EnableTargetOptimizations) {
        // PAINT only invokes runtime VGA helpers, which restore their
        // controller registers. Since no BASIC callback or user OUT can
        // occur during this call, one positive certification also covers
        // subsequent read-only scanline neighbor probes.
        var certified = asm.DefineLabel();
        var certifiedDone = asm.DefineLabel();
        EmitCertifiedPlanarBranch(asm, certified);
        asm.Jmp(certifiedDone);
        asm.MarkLabel(certified);
        asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mode12_certified")), (Imm)1);
        asm.MarkLabel(certifiedDone);
      }
      asm.MarkLabel(modeReady);
    }

    // The cache stores only the two equality masks for the last eight
    // pixels touched by the scanline walk. Never allocate a framebuffer.
    if (this.EnableTargetOptimizations)
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mask_valid")), (Imm)0);

    // seed the stack with the point PAINT was given
    asm.Mov(Mem.Word(asm.Lbl("rt_psp")), (Imm)0);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_psp")));
    asm.Mov(Mem.Word(Reg.BP, Reg.DI, -_paintSpans * 4), Reg.AX);
    asm.Mov(Mem.Word(Reg.BP, Reg.DI, -_paintSpans * 4 + 2), Reg.BX);
    asm.Add(Mem.Word(asm.Lbl("rt_psp")), (Imm)4);

    asm.MarkLabel(popLoop);
    if (adaptivePrefetch is not null)
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_size")), (Imm)0);
    asm.Cmp(Mem.Word(asm.Lbl("rt_psp")), (Imm)0);
    asm.Je(done);
    asm.Sub(Mem.Word(asm.Lbl("rt_psp")), (Imm)4);
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_psp")));
    asm.Mov(Reg.AX, Mem.Word(Reg.BP, Reg.DI, -_paintSpans * 4));
    asm.Mov(Reg.BX, Mem.Word(Reg.BP, Reg.DI, -_paintSpans * 4 + 2));
    asm.Mov(Mem.Word(asm.Lbl("rt_px1")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_px2")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_py")), Reg.BX);
    // the run may already have been filled by another seed reaching it first
    asm.Call(fillable);
    asm.Cmp(Reg.AL, (Imm)0);
    asm.Je(popLoop);

    asm.MarkLabel(scanLeft);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_px1")));
    asm.Dec(Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_py")));
    asm.Call(fillable);
    asm.Cmp(Reg.AL, (Imm)0);
    asm.Je(scanLeftDone);
    asm.Dec(Mem.Word(asm.Lbl("rt_px1")));
    asm.Jmp(scanLeft);
    asm.MarkLabel(scanLeftDone);

    asm.MarkLabel(scanRight);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_px2")));
    asm.Inc(Reg.AX);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_py")));
    asm.Call(fillable);
    asm.Cmp(Reg.AL, (Imm)0);
    asm.Je(scanRightDone);
    asm.Inc(Mem.Word(asm.Lbl("rt_px2")));
    asm.Jmp(scanRight);
    asm.MarkLabel(scanRightDone);

    // fill the run before scanning the neighbours, so their fillable tests see it as done
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_px1")));
    var solidRun = asm.DefineLabel();
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
    asm.Je(solidRun);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_py")));
    asm.Call(asm.Lbl("rt_pt_begin_run"));
    asm.Jmp(fillRun);
    asm.MarkLabel(solidRun);
    if (packedFill is not null) {
      // The scanline search normally proves this region is on-screen. Check
      // again here because a batchable A000h store must never wrap 64 KiB.
      asm.Cmp(Mem.Word(asm.Lbl("rt_px1")), (Imm)0);
      asm.Jl(planarCheck!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_px2")), (Imm)319);
      asm.Jg(planarCheck!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_py")), (Imm)0);
      asm.Jl(planarCheck!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_py")), (Imm)199);
      asm.Jg(planarCheck!);
      EmitPackedModeBranch(asm, packedFill);
    }
    if (planarCheck is not null)
      asm.MarkLabel(planarCheck);
    if (planarFill is not null) {
      asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_mode12")), (Imm)1);
      asm.Jne(fillRun);
      asm.Cmp(Mem.Word(asm.Lbl("rt_px1")), (Imm)0);
      asm.Jl(fillRun);
      asm.Cmp(Mem.Word(asm.Lbl("rt_px2")), (Imm)639);
      asm.Jg(fillRun);
      asm.Cmp(Mem.Word(asm.Lbl("rt_py")), (Imm)0);
      asm.Jl(fillRun);
      asm.Cmp(Mem.Word(asm.Lbl("rt_py")), (Imm)479);
      asm.Jg(fillRun);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(fillRun);
      asm.Jmp(planarFill);
    }
    asm.MarkLabel(fillRun);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_px2")));
    asm.Jg(fillDone);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_py")));
    var solidPixel = asm.DefineLabel();
    var plotted = asm.DefineLabel();
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
    asm.Je(solidPixel);
    asm.Call(asm.Lbl("rt_pt_plot"));
    asm.Jmp(plotted);
    asm.MarkLabel(solidPixel);
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_gcolor")));
    asm.Call(this.Pset);
    asm.MarkLabel(plotted);
    asm.Inc(Reg.SI);
    asm.Jmp(fillRun);

    if (packedFill is not null) {
      var noWordTail = asm.DefineLabel();
      var noByteTail = asm.DefineLabel();
      asm.MarkLabel(packedFill);
      asm.Push(Reg.ES);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_py")));
      asm.Mov(Reg.CX, 320);
      asm.Mul(Reg.CX);
      asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_px1")));
      asm.Mov(Reg.DI, Reg.AX);
      asm.Mov(Reg.AX, 0xA000);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_px2")));
      asm.Sub(Reg.BX, Mem.Word(asm.Lbl("rt_px1")));
      asm.Inc(Reg.BX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcolor")));
      asm.Mov(Reg.AH, Reg.AL);
      if (this.Use32BitFastPath) {
        asm.Mov(Reg.DX, Reg.AX);
        asm.Shl(Reg.EAX, 16);
        asm.Mov(Reg.AX, Reg.DX);
      }
      asm.Cld();
      asm.Mov(Reg.CX, Reg.BX);
      if (this.Use32BitFastPath) {
        asm.Shr(Reg.CX, 2);
        asm.Rep();
        asm.Stosd();
        asm.Test(Reg.BX, (Imm)2);
        asm.Jz(noWordTail);
        asm.Stosw();
        asm.MarkLabel(noWordTail);
      } else {
        asm.Shr(Reg.CX, 1);
        asm.Rep();
        asm.Stosw();
      }
      asm.Test(Reg.BX, (Imm)1);
      asm.Jz(noByteTail);
      asm.Stosb();
      asm.MarkLabel(noByteTail);
      asm.Pop(Reg.ES);
    }
    if (planarFill is not null) {
      asm.MarkLabel(planarFill);
      // Reuse the already certified 640x480 Mode-12 rectangle kernel for a
      // one-row run. Keep PAINT's seed/cursor state unchanged so following
      // neighbour reads and any subsequent LINE use the exact same points.
      asm.Push(Reg.DI);
      foreach (var cell in new[] { "rt_gx1", "rt_gx2", "rt_gy1", "rt_gy2" }) {
        asm.Mov(Reg.AX, Mem.Word(asm.Lbl(cell)));
        asm.Push(Reg.AX);
      }
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_px1")));
      asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_px2")));
      asm.Mov(Mem.Word(asm.Lbl("rt_gx2")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_py")));
      asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_gy2")), Reg.AX);
      asm.Call(this.LineFill);
      foreach (var cell in new[] { "rt_gy2", "rt_gy1", "rt_gx2", "rt_gx1" }) {
        asm.Pop(Reg.AX);
        asm.Mov(Mem.Word(asm.Lbl(cell)), Reg.AX);
      }
      asm.Pop(Reg.DI);
    }
    asm.MarkLabel(fillDone);
    if (this.EnableTargetOptimizations) {
      // PAINT has just written a horizontal span. Even when we revisit
      // the very same VGA byte, the old color-comparison mask is stale.
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mask_valid")), (Imm)0);
    }

    // Patterned PAINT stops at an unchanged span, but the explicit/default
    // background slice is traversable even when every pixel matched.
    var scanNeighbours = asm.DefineLabel();
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
    asm.Je(scanNeighbours);
    asm.Cmp(Mem.Byte(asm.Lbl("rt_pt_run_continue")), (Imm)0);
    asm.Je(popLoop);
    asm.MarkLabel(scanNeighbours);

    // the row above, then the row below
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_py")));
    asm.Dec(Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pny")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pside")), (Imm)0);

    asm.MarkLabel(neighbourRow);
    if (adaptivePrefetch is not null) {
      var shortSpan = asm.DefineLabel();
      var spanReady = asm.DefineLabel();
      var wideSpan = asm.DefineLabel();
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_prefetch_valid")), (Imm)0);
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_size")), (Imm)0);
      asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_mode12_certified")), (Imm)1);
      asm.Jne(spanReady);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gpbord")), (Imm)15);
      asm.Ja(spanReady);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(spanReady);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_px2")));
      asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_px1")));
      asm.Inc(Reg.AX); // The proven, contiguous filled span width.
      asm.Cmp(Reg.AX, (Imm)128);
      asm.Jl(shortSpan);
      asm.Cmp(Reg.AX, (Imm)512);
      asm.Jge(wideSpan);
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_size")), (Imm)32);
      asm.Jmp(spanReady);
      asm.MarkLabel(wideSpan);
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_size")), (Imm)80);
      asm.MarkLabel(shortSpan);
      asm.MarkLabel(spanReady);
    }
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_px1")));
    asm.MarkLabel(scanRow);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_px2")));
    asm.Jg(scanRowDone);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_pny")));
    asm.Call(fillable);
    asm.Cmp(Reg.AL, (Imm)0);
    asm.Jne(inRun);
    asm.Inc(Reg.SI);
    asm.Jmp(scanRow);

    // the start of a run: push it once, then step over the rest of the run so the same run is not
    // seeded again for every pixel it contains
    asm.MarkLabel(inRun);
    asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_psp")));
    asm.Cmp(Reg.DI, (Imm)(_paintSpans * 4));
    asm.Jae(overflow);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mov(Mem.Word(Reg.BP, Reg.DI, -_paintSpans * 4), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_pny")));
    asm.Mov(Mem.Word(Reg.BP, Reg.DI, -_paintSpans * 4 + 2), Reg.AX);
    asm.Add(Mem.Word(asm.Lbl("rt_psp")), (Imm)4);

    asm.MarkLabel(skipRun);
    asm.Inc(Reg.SI);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_px2")));
    asm.Jg(scanRowDone);
    asm.Mov(Reg.AX, Reg.SI);
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_pny")));
    asm.Call(fillable);
    asm.Cmp(Reg.AL, (Imm)0);
    asm.Jne(skipRun);
    asm.Jmp(scanRow);

    asm.MarkLabel(scanRowDone);
    asm.Cmp(Mem.Word(asm.Lbl("rt_pside")), (Imm)0);
    asm.Jne(popLoop);
    asm.Mov(Mem.Word(asm.Lbl("rt_pside")), (Imm)1);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_py")));
    asm.Inc(Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_pny")), Reg.AX);
    asm.Jmp(neighbourRow);

    asm.MarkLabel(illegalColor);
    asm.Mov(Mem.Word(Reg.BP, 12), (Imm)5);
    asm.Jmp(done);
    asm.MarkLabel(overflow);
    asm.Mov(Mem.Word(Reg.BP, 12), (Imm)7); // Out of memory; restore the stack before returning.

    asm.MarkLabel(done);
    asm.Mov(Reg.SP, Reg.BP);
    asm.Pop(Reg.BP);
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    // AX = x, BX = y -> AL = 1 when the pixel is part of the region still to be filled. Off-screen
    // is not fillable, which is what keeps the walk inside the frame buffer without every caller
    // having to clip.
    asm.MarkLabel(fillable);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Jl(notFillable);
    asm.Cmp(Reg.BX, (Imm)0);
    asm.Jl(notFillable);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_paint_width")));
    asm.Jge(notFillable);
    asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_paint_height")));
    asm.Jge(notFillable);
    EmitViewportBoundsCheck(asm, notFillable);
    var solidProbe = asm.DefineLabel();
    asm.Cmp(Mem.Word(asm.Lbl("rt_pt_segment")), (Imm)0);
    asm.Je(solidProbe);
    asm.Call(asm.Lbl("rt_pt_seen")); // ZF is set for a new pixel.
    asm.Jnz(notFillable);
    asm.Call(this.Point);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gpbord")));
    asm.Je(notFillable);
    asm.Mov(Reg.AL, (Imm)1);
    asm.Jmp(okDone);
    asm.MarkLabel(solidProbe);
    if (this.EnableTargetOptimizations) {
      var normalRead = asm.DefineLabel();
      var recompute = asm.DefineLabel();
      var haveMasks = asm.DefineLabel();
      var colorCheck = asm.DefineLabel();

      // Read Mode 1 compares all eight planar pixels with a palette
      // color in a single VGA read. Two cached eight-bit equality masks
      // answer both exclusion predicates: border and already painted.
      // No extra image plane or per-pixel controller reconfiguration.
      asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_mode12_certified")), (Imm)1);
      asm.Jne(normalRead);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gpbord")), (Imm)15);
      asm.Ja(normalRead);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(normalRead);

      asm.Push(Reg.ES);
      asm.Push(Reg.DI);
      asm.Push(Reg.SI);
      asm.Mov(Reg.SI, Reg.AX);
      asm.Mov(Reg.AX, Reg.BX);
      asm.Mov(Reg.DI, (Imm)80);
      asm.Mul(Reg.DI);
      asm.Mov(Reg.DI, Reg.SI);
      asm.Mov(Reg.CL, (Imm)3);
      asm.Shr(Reg.DI, Reg.CL);
      asm.Add(Reg.DI, Reg.AX); // y*80 + floor(x/8), <= 38399.
      asm.Mov(Reg.AX, Reg.SI);
      asm.And(Reg.AX, (Imm)7);
      asm.Mov(Reg.CX, Reg.AX);
      asm.Mov(Reg.AL, (Imm)0x80);
      asm.Shr(Reg.AL, Reg.CL);
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_probe_mask")), Reg.AL);

      if (adaptivePrefetch is not null) {
        // Adaptive scanline cache is used only while scanning neighbors of
        // a proven >=128-pixel filled run. Narrow regions preserve the
        // original six-byte one-VGA-byte cache.
        var ordinaryMask = asm.DefineLabel();
        asm.Cmp(Mem.Word(asm.Lbl("rt_paint_prefetch_size")), (Imm)0);
        asm.Je(ordinaryMask);
        asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_probe")), Reg.DI);
        asm.Mov(Reg.BX, Reg.SI);
        asm.Mov(Reg.CL, (Imm)3);
        asm.Shr(Reg.BX, Reg.CL);
        asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_xbyte")), Reg.BX);
        var refill = asm.DefineLabel();
        var cached = asm.DefineLabel();
        asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_prefetch_valid")), (Imm)0);
        asm.Je(refill);
        asm.Cmp(Reg.DI, Mem.Word(asm.Lbl("rt_paint_prefetch_base")));
        asm.Jb(refill);
        asm.Mov(Reg.BX, Reg.DI);
        asm.Sub(Reg.BX, Mem.Word(asm.Lbl("rt_paint_prefetch_base")));
        asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_paint_prefetch_length")));
        asm.Jb(cached);
        asm.MarkLabel(refill);
        asm.Call(adaptivePrefetch!);
        asm.Mov(Reg.BX, Reg.DI);
        asm.Sub(Reg.BX, Mem.Word(asm.Lbl("rt_paint_prefetch_base")));
        asm.MarkLabel(cached);
        asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_paint_prefetch_buffer")));
        asm.Add(Reg.SI, Reg.BX);
        asm.Mov(Reg.AL, Mem.Byte(Reg.SI));
        asm.And(Reg.AL, Mem.Byte(asm.Lbl("rt_paint_probe_mask")));
        asm.Pop(Reg.SI);
        asm.Pop(Reg.DI);
        asm.Pop(Reg.ES);
        asm.Jz(colorCheck);
        asm.Jmp(notFillable);

        asm.MarkLabel(ordinaryMask);
      }
      asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_mask_valid")), (Imm)0);
      asm.Je(recompute);
      asm.Cmp(Reg.DI, Mem.Word(asm.Lbl("rt_paint_mask_offset")));
      asm.Je(haveMasks);
      asm.MarkLabel(recompute);

      // Save the GC selector and every controller register we touch;
      // even non-default user VGA registers must be restored verbatim.
      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.In(Reg.AL, Reg.DX);
      asm.Push(Reg.AX);
      SaveAndSet(asm, 0x3CE, 5, -8); // Compare read mode, write mode unchanged.
      SaveAndSet(asm, 0x3CE, 7, 15); // All four planes participate.
      SaveAndSet(asm, 0x3CE, 2, 0);  // Preserve original compare value.

      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.Mov(Reg.AL, (Imm)2);
      asm.Mov(Reg.AH, Mem.Byte(asm.Lbl("rt_gpbord")));
      asm.Out(Reg.DX, Reg.AX);
      asm.Mov(Reg.AX, (Imm)0xA000);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_border_mask")), Reg.AL);

      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.Mov(Reg.AL, (Imm)2);
      asm.Mov(Reg.AH, Mem.Byte(asm.Lbl("rt_gcolor")));
      asm.Out(Reg.DX, Reg.AX);
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_color_mask")), Reg.AL);

      Restore(asm, 0x3CE, 2);
      Restore(asm, 0x3CE, 7);
      Restore(asm, 0x3CE, 5);
      asm.Pop(Reg.BX);
      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.Mov(Reg.AL, Reg.BL);
      asm.Out(Reg.DX, Reg.AL);
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_mask_offset")), Reg.DI);
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_mask_valid")), (Imm)1);

      asm.MarkLabel(haveMasks);
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_paint_border_mask")));
      asm.Or(Reg.AL, Mem.Byte(asm.Lbl("rt_paint_color_mask")));
      asm.And(Reg.AL, Mem.Byte(asm.Lbl("rt_paint_probe_mask")));
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.ES);
      asm.Jz(colorCheck);
      asm.Jmp(notFillable);
      asm.MarkLabel(colorCheck);
      asm.Mov(Reg.AL, (Imm)1);
      asm.Jmp(okDone);
      asm.MarkLabel(normalRead);
    }
    if (this.EnableTargetOptimizations) {
      var genericPoint = asm.DefineLabel();
      var pointRead = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_mode13")), (Imm)1);
      asm.Jne(genericPoint);
      // Bounds above prove x in [0,319] and y in [0,199].
      // Read the packed framebuffer exactly as rt_point does, without
      // per-pixel BIOS mode queries and without allocating an image copy.
      asm.Push(Reg.ES);
      asm.Push(Reg.DI);
      asm.Push(Reg.CX);
      asm.Push(Reg.BX);
      asm.Mov(Reg.DI, Reg.BX);
      asm.Mov(Reg.CL, (Imm)8);
      asm.Shl(Reg.DI, Reg.CL);
      asm.Mov(Reg.CL, (Imm)6);
      asm.Shl(Reg.BX, Reg.CL);
      asm.Add(Reg.DI, Reg.BX);
      asm.Add(Reg.DI, Reg.AX);
      asm.Mov(Reg.BX, (Imm)0xA000);
      asm.Mov(Reg.ES, Reg.BX);
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Pop(Reg.BX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.ES);
      asm.Xor(Reg.AH, Reg.AH);
      asm.Xor(Reg.DX, Reg.DX);
      asm.Jmp(pointRead);
      asm.MarkLabel(genericPoint);
      var normalPoint = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_paint_mode12_certified")), (Imm)1);
      asm.Jne(normalPoint);
      asm.Call(asm.Lbl("rt_point_planar_certified"));
      asm.Jmp(pointRead);
      asm.MarkLabel(normalPoint);
      asm.Call(this.Point);
      asm.MarkLabel(pointRead);
    } else
      asm.Call(this.Point);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gpbord")));
    asm.Je(notFillable);
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gcolor")));
    asm.Je(notFillable);
    asm.Mov(Reg.AL, (Imm)1);
    asm.Jmp(okDone);
    asm.MarkLabel(notFillable);
    asm.Mov(Reg.AL, (Imm)0);
    asm.MarkLabel(okDone);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Ret();

    if (adaptivePrefetch is not null) {
      // Refill exactly one adaptive block. GC02 is switched twice while
      // Read Mode 1 and GC07 stay configured. Every original indexed VGA
      // register and selector is restored before returning. An extra read
      // of the *requested* byte after restoring preserves the last latch
      // address that the old six-byte cache would have left behind.
      var rowKnown = asm.DefineLabel();
      var baseReady = asm.DefineLabel();
      var firstLoop = asm.DefineLabel();
      var secondLoop = asm.DefineLabel();
      asm.MarkLabel(adaptivePrefetch!);
      asm.Push(Reg.AX);
      asm.Push(Reg.BX);
      asm.Push(Reg.CX);
      asm.Push(Reg.DX);
      asm.Push(Reg.SI);
      asm.Push(Reg.DI);
      asm.Push(Reg.ES);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_paint_prefetch_probe")));
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_paint_prefetch_xbyte")));
      asm.Sub(Reg.AX, Reg.BX); // First VGA byte of this 80-byte row.
      asm.Cmp(Mem.Word(asm.Lbl("rt_paint_prefetch_size")), (Imm)80);
      asm.Je(rowKnown);
      asm.And(Reg.BX, (Imm)0xFFE0);
      asm.Add(Reg.AX, Reg.BX);
      asm.Mov(Reg.CX, (Imm)32);
      asm.Cmp(Reg.BX, (Imm)64);
      asm.Jne(baseReady);
      asm.Mov(Reg.CX, (Imm)16); // Last partial 32-byte block in a row.
      asm.Jmp(baseReady);
      asm.MarkLabel(rowKnown);
      asm.Mov(Reg.CX, (Imm)80);
      asm.MarkLabel(baseReady);
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_base")), Reg.AX);
      asm.Mov(Mem.Word(asm.Lbl("rt_paint_prefetch_length")), Reg.CX);
      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.In(Reg.AL, Reg.DX);
      asm.Push(Reg.AX); // GC index
      SaveAndSet(asm, 0x3CE, 5, -8);
      SaveAndSet(asm, 0x3CE, 7, 15);
      SaveAndSet(asm, 0x3CE, 2, 0);
      asm.Mov(Reg.AX, (Imm)0xA000);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.Mov(Reg.AL, (Imm)2);
      asm.Mov(Reg.AH, Mem.Byte(asm.Lbl("rt_gpbord")));
      asm.Out(Reg.DX, Reg.AX);
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_paint_prefetch_base")));
      asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_paint_prefetch_buffer")));
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_paint_prefetch_length")));
      asm.MarkLabel(firstLoop);
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Mov(Mem.Byte(Reg.SI), Reg.AL);
      asm.Inc(Reg.SI);
      asm.Inc(Reg.DI);
      asm.Dec(Reg.CX);
      asm.Jnz(firstLoop);
      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.Mov(Reg.AL, (Imm)2);
      asm.Mov(Reg.AH, Mem.Byte(asm.Lbl("rt_gcolor")));
      asm.Out(Reg.DX, Reg.AX);
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_paint_prefetch_base")));
      asm.Mov(Reg.SI, Imm.OffsetOf(asm.Lbl("rt_paint_prefetch_buffer")));
      asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_paint_prefetch_length")));
      asm.MarkLabel(secondLoop);
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Or(Mem.Byte(Reg.SI), Reg.AL);
      asm.Inc(Reg.SI);
      asm.Inc(Reg.DI);
      asm.Dec(Reg.CX);
      asm.Jnz(secondLoop);
      Restore(asm, 0x3CE, 2);
      Restore(asm, 0x3CE, 7);
      Restore(asm, 0x3CE, 5);
      asm.Pop(Reg.BX);
      asm.Mov(Reg.DX, (Imm)0x3CE);
      asm.Mov(Reg.AL, Reg.BL);
      asm.Out(Reg.DX, Reg.AL);
      // The other cache loads the latches from its requested pixel byte.
      // A read in the restored mode recreates that observable latch state.
      asm.Mov(Reg.DI, Mem.Word(asm.Lbl("rt_paint_prefetch_probe")));
      asm.Mov(Reg.AL, Mem.Byte(Reg.DI).Seg(Reg.ES));
      asm.Mov(Mem.Byte(asm.Lbl("rt_paint_prefetch_valid")), (Imm)1);
      asm.Pop(Reg.ES);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.SI);
      asm.Pop(Reg.DX);
      asm.Pop(Reg.CX);
      asm.Pop(Reg.BX);
      asm.Pop(Reg.AX);
      asm.Ret();
    }

    this.EmitPaintTilePixels(asm);

    // The seed stack and the fill's scratch, placed here rather than in the common data block so the
    // runtime trimmer drops all of it with the graphics section when a program draws nothing.
    asm.MarkLabel("rt_paint_width");
    asm.Dw(0);
    asm.MarkLabel("rt_paint_height");
    asm.Dw(0);
    asm.MarkLabel("rt_paint_mode12");
    asm.Db(0);
    if (this.EnableTargetOptimizations) {
      asm.MarkLabel("rt_paint_mode13");
      asm.Db(0);
      asm.MarkLabel("rt_paint_mode12_certified");
      asm.Db(0);
      asm.MarkLabel("rt_paint_mask_valid");
      asm.Db(0);
      asm.MarkLabel("rt_paint_border_mask");
      asm.Db(0);
      asm.MarkLabel("rt_paint_color_mask");
      asm.Db(0);
      asm.MarkLabel("rt_paint_probe_mask");
      asm.Db(0);
      asm.MarkLabel("rt_paint_mask_offset");
      asm.Dw(0);
      if (adaptivePrefetch is not null) {
      asm.MarkLabel("rt_paint_prefetch_size");
      asm.Dw(0);
      asm.MarkLabel("rt_paint_prefetch_probe");
      asm.Dw(0);
      asm.MarkLabel("rt_paint_prefetch_xbyte");
      asm.Dw(0);
      asm.MarkLabel("rt_paint_prefetch_base");
      asm.Dw(0);
      asm.MarkLabel("rt_paint_prefetch_length");
      asm.Dw(0);
      asm.MarkLabel("rt_paint_prefetch_valid");
      asm.Db(0);
      asm.MarkLabel("rt_paint_prefetch_buffer");
      for (var slot = 0; slot < 80; ++slot)
        asm.Db(0);
      }
    }
    foreach (var cell in new[] { "rt_gpbord", "rt_psp", "rt_px1", "rt_px2", "rt_py", "rt_pny", "rt_pside" }) {
      asm.MarkLabel(cell);
      asm.Dw(0);
    }

  }

  /// <summary>
  /// <c>rt_circle</c>: the midpoint circle algorithm, which needs no trigonometry and no division -
  /// one decision variable and a walk of the first octant, mirrored into the other seven.
  ///
  /// Unlike <c>rt_pset</c>, which trusts its caller, this one CLIPS. A circle is the first graphics
  /// primitive whose plotted points are computed rather than given, so a centre near an edge produces
  /// coordinates the caller never wrote and could not have checked; without the clip those wrap round
  /// the frame buffer and scribble on the opposite side of the screen, or outside it.
  /// </summary>
  private static void EmitValidateCircleRasterArguments(Assembler asm, Label invalid) {
    asm.Cmp(Mem.Word(asm.Lbl("rt_gr")), (Imm)0);
    asm.Jl(invalid);
    EmitPaintPaletteLimit(asm);
    asm.Cmp(Reg.CX, (Imm)0xFFFF);
    asm.Je(invalid);
    asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), Reg.CX);
    asm.Ja(invalid);
  }

  private void EmitCircle(Assembler asm) {
    // rt_gcx / rt_gcy hold the centre, rt_gr the radius, rt_gx1/rt_gy1 the point being plotted
    var plot = asm.DefineLabel("rt_circle_plot");
    var clipped = asm.DefineLabel();
    {
      // plot: AX = x, BX = y, drawn only when both are on screen
      asm.MarkLabel(plot);
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(clipped);
      asm.Cmp(Reg.BX, (Imm)0);
      asm.Jl(clipped);
      if (this.EnableTargetOptimizations) {
        var biosPixel = asm.DefineLabel();
        asm.Cmp(Mem.Byte(asm.Lbl("rt_planar_circle_active")), (Imm)0);
        asm.Je(biosPixel);
        asm.Cmp(Reg.AX, 640);
        asm.Jge(clipped);
        asm.Cmp(Reg.BX, 480);
        asm.Jge(clipped);
        asm.Call(asm.Lbl("rt_planar_raster_plot"));
        asm.Ret();
        asm.MarkLabel(biosPixel);
      }
      asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_gcolor")));
      asm.Call(this.Pset);
      asm.MarkLabel(clipped);
      asm.Ret();
    }

    this.Circle = asm.MarkLabel("rt_circle");
    var loop = asm.DefineLabel();
    var done = asm.DefineLabel();
    var noShrink = asm.DefineLabel();
    var invalid = asm.DefineLabel();
    var returnFromCircle = asm.DefineLabel();

    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);

    EmitValidateCircleRasterArguments(asm, invalid);
    asm.Mov(Mem.Word(asm.Lbl("rt_window_draw_pending")), (Imm)0);
    {
      var start = asm.DefineLabel();
      var mode12 = asm.DefineLabel();
      asm.Mov(Mem.Byte(asm.Lbl("rt_circle_mode12")), (Imm)0);
      if (this.EnableTargetOptimizations)
        asm.Mov(Mem.Byte(asm.Lbl("rt_planar_circle_active")), (Imm)0);
      EmitPlanarModeBranch(asm, mode12);
      asm.Jmp(start);
      asm.MarkLabel(mode12);
      asm.Mov(Mem.Byte(asm.Lbl("rt_circle_mode12")), (Imm)1);
      if (this.EnableTargetOptimizations) {
        var beginPlanar = asm.DefineLabel();
        var skipPlanar = asm.DefineLabel();
        asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
        asm.Ja(skipPlanar);
        EmitCertifiedPlanarBranch(asm, beginPlanar);
        asm.Jmp(skipPlanar);
        asm.MarkLabel(beginPlanar);
        EmitPlanarRasterBegin(asm);
        asm.Mov(Mem.Byte(asm.Lbl("rt_planar_circle_active")), (Imm)1);
        asm.MarkLabel(skipPlanar);
      }
      asm.MarkLabel(start);
    }

    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_gr")));     // SI = x, starts at the radius
    asm.Xor(Reg.DI, Reg.DI);                          // DI = y, starts at zero
    asm.Mov(Reg.AX, 1);
    asm.Sub(Reg.AX, Reg.SI);
    asm.Mov(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);    // err = 1 - r

    asm.MarkLabel(loop);
    asm.Cmp(Reg.SI, Reg.DI);
    asm.Jl(done);                                     // the octant is walked while x >= y

    // the eight mirror points of (x, y) about the centre
    void Point(bool negateFirst, bool negateSecond, bool swap) {
      asm.Mov(Reg.AX, swap ? Reg.DI : Reg.SI);
      if (negateFirst)
        asm.Neg(Reg.AX);
      asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_gcx")));
      asm.Mov(Reg.BX, swap ? Reg.SI : Reg.DI);
      if (negateSecond)
        asm.Neg(Reg.BX);
      asm.Add(Reg.BX, Mem.Word(asm.Lbl("rt_gcy")));
      asm.Call(plot);
    }

    Point(false, false, false);   // ( x,  y)
    Point(true, false, false);    // (-x,  y)
    Point(false, true, false);    // ( x, -y)
    Point(true, true, false);     // (-x, -y)
    Point(false, false, true);    // ( y,  x)
    Point(true, false, true);     // (-y,  x)
    Point(false, true, true);     // ( y, -x)
    Point(true, true, true);      // (-y, -x)

    // y++; err += 2y + 1; and when the decision variable turns positive, x--
    asm.Inc(Reg.DI);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gerr")));
    asm.Mov(Reg.CX, Reg.DI);
    asm.Add(Reg.CX, Reg.CX);
    asm.Add(Reg.AX, Reg.CX);
    asm.Inc(Reg.AX);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Jle(noShrink);
    asm.Dec(Reg.SI);
    asm.Mov(Reg.CX, Reg.SI);
    asm.Add(Reg.CX, Reg.CX);
    asm.Sub(Reg.AX, Reg.CX);
    asm.MarkLabel(noShrink);
    asm.Mov(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);
    asm.Jmp(loop);

    asm.MarkLabel(done);
    // PB leaves the last point referenced at the centre after a CIRCLE
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcx")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcy")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);

    if (this.EnableTargetOptimizations) {
      var noPlanarEnd = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_planar_circle_active")), (Imm)0);
      asm.Je(noPlanarEnd);
      EmitPlanarRasterEnd(asm);
      asm.MarkLabel(noPlanarEnd);
    }
    asm.Jmp(returnFromCircle);
    asm.MarkLabel(invalid);
    asm.Mov(Reg.AX, 5);
    asm.Call(this.Raise);
    asm.MarkLabel(returnFromCircle);

    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    asm.MarkLabel("rt_circle_mode12");
    asm.Db(0);
    if (this.EnableTargetOptimizations) {
      asm.MarkLabel("rt_planar_circle_active");
      asm.Db(0);
    }
  }

  /// <summary>
  /// <c>rt_line</c>: the segment from (rt_gx1, rt_gy1) to (rt_gx2, rt_gy2) in rt_gcolor, masked by
  /// rt_gstyle. Bresenham's integer form - no division, no multiplication, one error accumulator.
  ///
  /// The style mask is PB's dotted-line control: bit 15 is consulted for each pixel and the mask
  /// rotates left, so a solid line is &amp;HFFFF (every bit set) and &amp;HF0F0 alternates four on, four
  /// off. Rotating rather than indexing is what makes the pattern continue across a polyline.
  /// </summary>
  private void EmitLine(Assembler asm) {
    this.Line = asm.MarkLabel("rt_line");
    var loop = asm.DefineLabel();
    var noStep = asm.DefineLabel();
    var skipPixel = asm.DefineLabel();
    var done = asm.DefineLabel();
    var xPositive = asm.DefineLabel();
    var yPositive = asm.DefineLabel();
    var fastHorizontal = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var fastPackedPattern = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var fastPlanarPattern = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarPatternGuard = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarGeneral = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarGeneralGuard = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var packedGeneral = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var packedGeneralGuard = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var bresenhamStart = asm.DefineLabel();
    var slowHorizontal = asm.DefineLabel();

    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);
    asm.Push(Reg.DI);
    if (planarGeneral is not null) {
      asm.Mov(Mem.Byte(asm.Lbl("rt_planar_general_active")), (Imm)0);
      asm.Mov(Mem.Byte(asm.Lbl("rt_packed_general_active")), (Imm)0);
    }

    if (fastHorizontal is not null) {
      // Solid-styled lines rotate FFFFh back to FFFFh at every pixel; a
      // patterned line must use Bresenham to preserve mask phase and skips.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
      asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
      asm.Jne(planarPatternGuard!);
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(planarPatternGuard!);
      asm.Cmp(Reg.AX, (Imm)199);
      asm.Jg(planarPatternGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)0);
      asm.Jl(planarPatternGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)319);
      asm.Jg(planarPatternGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)0);
      asm.Jl(planarPatternGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)319);
      asm.Jg(planarPatternGuard!);
      var packedStyle = asm.DefineLabel();
      var packedChecked = asm.DefineLabel();
      asm.Cmp(Mem.Word(asm.Lbl("rt_gstyle")), (Imm)0xFFFF);
      asm.Jne(packedStyle);
      EmitPackedModeBranch(asm, fastHorizontal);
      asm.Jmp(packedChecked);
      asm.MarkLabel(packedStyle);
      EmitPackedModeBranch(asm, fastPackedPattern!);
      asm.MarkLabel(packedChecked);
    }
    if (planarPatternGuard is not null)
      asm.MarkLabel(planarPatternGuard);
    if (fastPlanarPattern is not null) {
      // Unlike the Mode 13h solid-word path, Mode 12h can batch patterned
      // horizontal lines as one masked write per eight-pixel VGA byte.
      // Retain the exact step order for style rotation and reverse strokes.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
      asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
      asm.Jne(planarGeneralGuard!);
      asm.Cmp(Reg.AX, (Imm)0);
      asm.Jl(planarGeneralGuard!);
      asm.Cmp(Reg.AX, (Imm)479);
      asm.Jg(planarGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)0);
      asm.Jl(planarGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)639);
      asm.Jg(planarGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)0);
      asm.Jl(planarGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)639);
      asm.Jg(planarGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(planarGeneralGuard!);
      EmitCertifiedPlanarBranch(asm, fastPlanarPattern);
    }
    if (planarGeneralGuard is not null)
      asm.MarkLabel(planarGeneralGuard);
    if (planarGeneral is not null) {
      // Every Bresenham step stays in-bounds when both endpoints do.
      // Transparent/XOR-like legacy color encodings keep the BIOS path.
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)0);
      asm.Jl(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)639);
      asm.Jg(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)0);
      asm.Jl(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)639);
      asm.Jg(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy1")), (Imm)0);
      asm.Jl(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy1")), (Imm)479);
      asm.Jg(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy2")), (Imm)0);
      asm.Jl(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy2")), (Imm)479);
      asm.Jg(packedGeneralGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(packedGeneralGuard!);
      EmitCertifiedPlanarBranch(asm, planarGeneral);
    }
    if (packedGeneralGuard is not null)
      asm.MarkLabel(packedGeneralGuard);
    if (packedGeneral is not null) {
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)0);
      asm.Jl(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx1")), (Imm)319);
      asm.Jg(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)0);
      asm.Jl(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gx2")), (Imm)319);
      asm.Jg(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy1")), (Imm)0);
      asm.Jl(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy1")), (Imm)199);
      asm.Jg(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy2")), (Imm)0);
      asm.Jl(slowHorizontal);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gy2")), (Imm)199);
      asm.Jg(slowHorizontal);
      EmitPackedModeBranch(asm, packedGeneral);
    }
    asm.MarkLabel(slowHorizontal);
    asm.Jmp(bresenhamStart);
    if (planarGeneral is not null) {
      asm.MarkLabel(planarGeneral);
      EmitPlanarRasterBegin(asm);
      asm.Mov(Mem.Byte(asm.Lbl("rt_planar_general_active")), (Imm)1);
      asm.Jmp(bresenhamStart);
    }
    if (packedGeneral is not null) {
      asm.MarkLabel(packedGeneral);
      asm.Push(Reg.ES);
      asm.Mov(Reg.AX, 0xA000);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Mem.Byte(asm.Lbl("rt_packed_general_active")), (Imm)1);
    }
    asm.MarkLabel(bresenhamStart);

    // dx = |x2-x1|, sx = sign; the same for y. SI and DI carry the two step directions.
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Mov(Reg.SI, 1);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Jge(xPositive);
    asm.Neg(Reg.AX);
    asm.Mov(Reg.SI, 0xFFFF);                       // -1
    asm.MarkLabel(xPositive);
    asm.Mov(Reg.CX, Reg.AX);                       // CX = dx

    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
    asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Mov(Reg.DI, 1);
    asm.Cmp(Reg.AX, (Imm)0);
    asm.Jge(yPositive);
    asm.Neg(Reg.AX);
    asm.Mov(Reg.DI, 0xFFFF);
    asm.MarkLabel(yPositive);
    asm.Mov(Reg.DX, Reg.AX);                       // DX = dy

    // err = dx - dy, kept in a cell so the loop can use every register for the walk
    asm.Mov(Reg.AX, Reg.CX);
    asm.Sub(Reg.AX, Reg.DX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gsx")), Reg.SI);
    asm.Mov(Mem.Word(asm.Lbl("rt_gsy")), Reg.DI);
    asm.Mov(Mem.Word(asm.Lbl("rt_gdx")), Reg.CX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gdy")), Reg.DX);

    asm.MarkLabel(loop);
    // plot the current point when the style mask's top bit is set, then rotate the mask
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gstyle")));
    asm.Rol(Reg.AX, 1);
    asm.Mov(Mem.Word(asm.Lbl("rt_gstyle")), Reg.AX);
    asm.Test(Reg.AX, (Imm)1);                      // after ROL, bit 0 holds what bit 15 was
    asm.Jz(skipPixel);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_gcolor")));
    if (planarGeneral is not null) {
      var pixelFallback = asm.DefineLabel();
      var pixelDone = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_planar_general_active")), (Imm)0);
      asm.Je(pixelFallback);
      asm.Call(asm.Lbl("rt_planar_raster_plot"));
      asm.Jmp(pixelDone);
      asm.MarkLabel(pixelFallback);
      var packedFallback = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_packed_general_active")), (Imm)0);
      asm.Je(packedFallback);

      // Direct SCREEN 13 byte store. The loop has already applied the
      // original Bresenham step and 16-bit style rotation; ES=A000
      // was selected once at primitive entry.
      asm.Mov(Reg.DI, Reg.BX);
      asm.Mov(Reg.CL, (Imm)8);
      asm.Shl(Reg.DI, Reg.CL);
      asm.Mov(Reg.CL, (Imm)6);
      asm.Shl(Reg.BX, Reg.CL);
      asm.Add(Reg.DI, Reg.BX);
      asm.Add(Reg.DI, Reg.AX);
      asm.Mov(Reg.AL, Mem.Byte(asm.Lbl("rt_gcolor")));
      asm.Mov(Mem.Byte(Reg.DI).Seg(Reg.ES), Reg.AL);
      asm.Jmp(pixelDone);

      asm.MarkLabel(packedFallback);
      asm.Call(this.Pset);
      asm.MarkLabel(pixelDone);
    } else
      asm.Call(this.Pset);
    asm.MarkLabel(skipPixel);

    // reached the far end?
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Jne(noStep);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Cmp(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
    asm.Je(done);
    asm.MarkLabel(noStep);

    // e2 = 2*err; step x when e2 > -dy, step y when e2 < dx
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gerr")));
    asm.Mov(Reg.BX, Reg.AX);
    asm.Add(Reg.BX, Reg.AX);                       // BX = e2
    var noX = asm.DefineLabel();
    var noY = asm.DefineLabel();
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gdy")));
    asm.Neg(Reg.CX);
    asm.Cmp(Reg.BX, Reg.CX);
    asm.Jle(noX);
    asm.Sub(Reg.AX, Mem.Word(asm.Lbl("rt_gdy")));
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Add(Reg.CX, Mem.Word(asm.Lbl("rt_gsx")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.CX);
    asm.MarkLabel(noX);
    asm.Cmp(Reg.BX, Mem.Word(asm.Lbl("rt_gdx")));
    asm.Jge(noY);
    asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_gdx")));
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Add(Reg.CX, Mem.Word(asm.Lbl("rt_gsy")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.CX);
    asm.MarkLabel(noY);
    asm.Mov(Mem.Word(asm.Lbl("rt_gerr")), Reg.AX);
    asm.Jmp(loop);

    asm.MarkLabel(done);
    if (planarGeneral is not null) {
      var noPlanarEnd = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_planar_general_active")), (Imm)0);
      asm.Je(noPlanarEnd);
      EmitPlanarRasterEnd(asm);
      asm.MarkLabel(noPlanarEnd);
      var noPackedEnd = asm.DefineLabel();
      asm.Cmp(Mem.Byte(asm.Lbl("rt_packed_general_active")), (Imm)0);
      asm.Je(noPackedEnd);
      asm.Pop(Reg.ES);
      asm.MarkLabel(noPackedEnd);
    }
    asm.Pop(Reg.DI);
    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    if (fastHorizontal is not null) {
      var xOrdered = asm.DefineLabel();
      var noWordTail = asm.DefineLabel();
      var noByteTail = asm.DefineLabel();
      asm.MarkLabel(fastHorizontal);
      asm.Push(Reg.ES);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gx2")));
      asm.Cmp(Reg.AX, Reg.BX);
      asm.Jle(xOrdered);
      asm.Xchg(Reg.AX, Reg.BX);
      asm.MarkLabel(xOrdered);
      asm.Mov(Reg.SI, Reg.AX);
      asm.Sub(Reg.BX, Reg.AX);
      asm.Inc(Reg.BX); // Inclusive span length, 1..320.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
      asm.Mov(Reg.CX, 320);
      asm.Mul(Reg.CX);
      asm.Add(Reg.AX, Reg.SI);
      asm.Mov(Reg.DI, Reg.AX);
      asm.Mov(Reg.AX, 0xA000);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcolor")));
      asm.Mov(Reg.AH, Reg.AL);
      if (this.Use32BitFastPath) {
        asm.Mov(Reg.DX, Reg.AX);
        asm.Shl(Reg.EAX, 16);
        asm.Mov(Reg.AX, Reg.DX);
      }
      asm.Cld();
      asm.Mov(Reg.CX, Reg.BX);
      if (this.Use32BitFastPath) {
        asm.Shr(Reg.CX, 2);
        asm.Rep();
        asm.Stosd();
        asm.Test(Reg.BX, (Imm)2);
        asm.Jz(noWordTail);
        asm.Stosw();
        asm.MarkLabel(noWordTail);
      } else {
        asm.Shr(Reg.CX, 1);
        asm.Rep();
        asm.Stosw();
      }
      asm.Test(Reg.BX, (Imm)1);
      asm.Jz(noByteTail);
      asm.Stosb();
      asm.MarkLabel(noByteTail);
      // The classic Bresenham walk advances the graphics cursor to x2/y2.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx2")));
      asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
      asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);
      asm.Pop(Reg.ES);
      asm.Jmp(done);
    }
    if (fastPlanarPattern is not null)
      this.EmitPlanarPatternedLine(asm, fastPlanarPattern, done);
    if (fastPackedPattern is not null)
      EmitMode13StyledHorizontalLine(asm, fastPackedPattern, done);
    if (planarGeneral is not null) {
      asm.MarkLabel("rt_planar_general_active");
      asm.Db(0);
      asm.MarkLabel("rt_packed_general_active");
      asm.Db(0);
    }
  }

  /// <summary>
  /// <c>rt_linebox</c>: the four edges of the rectangle spanned by the two points. Each edge is a
  /// call to rt_line, which consumes the start cell as it walks - so every edge restores the corner
  /// it starts from first.
  /// </summary>
  private void EmitLineBox(Assembler asm) {
    this.LineBox = asm.MarkLabel("rt_linebox");
    asm.Push(Reg.AX);
    asm.Push(Reg.BX);

    // the corners have to be latched: rt_line advances rt_gx1/rt_gy1 to the far end as it draws
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gbx1")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gby1")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gbx2")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gby2")), Reg.AX);

    void Edge(string x1, string y1, string x2, string y2) {
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(x1)));
      asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(y1)));
      asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(x2)));
      asm.Mov(Mem.Word(asm.Lbl("rt_gx2")), Reg.AX);
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl(y2)));
      asm.Mov(Mem.Word(asm.Lbl("rt_gy2")), Reg.AX);
      asm.Call(this.Line);
    }

    Edge("rt_gbx1", "rt_gby1", "rt_gbx2", "rt_gby1");   // top
    Edge("rt_gbx2", "rt_gby1", "rt_gbx2", "rt_gby2");   // right
    Edge("rt_gbx2", "rt_gby2", "rt_gbx1", "rt_gby2");   // bottom
    Edge("rt_gbx1", "rt_gby2", "rt_gbx1", "rt_gby1");   // left

    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();
  }

  /// <summary>
  /// <c>rt_linefill</c>: the solid rectangle spanned by the two points, drawn as horizontal spans so
  /// the style mask never applies - a filled box is filled whatever the mask says, which is what the
  /// genuine BF does.
  /// </summary>
  private void EmitLineFill(Assembler asm) {
    this.LineFill = asm.MarkLabel("rt_linefill");
    var rowLoop = asm.DefineLabel();
    var colLoop = asm.DefineLabel();
    var rowDone = asm.DefineLabel();
    var packedRows = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarRows = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var planarGuard = this.EnableTargetOptimizations ? asm.DefineLabel() : null;
    var slowRows = asm.DefineLabel();
    var yOrdered = asm.DefineLabel();
    var xOrdered = asm.DefineLabel();

    asm.Push(Reg.AX);
    asm.Push(Reg.BX);
    asm.Push(Reg.CX);
    asm.Push(Reg.DX);
    asm.Push(Reg.SI);

    // normalize the corners, so a rectangle given right-to-left or bottom-to-top still fills
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx1")));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Cmp(Reg.AX, Reg.BX);
    asm.Jle(xOrdered);
    asm.Xchg(Reg.AX, Reg.BX);
    asm.MarkLabel(xOrdered);
    asm.Mov(Mem.Word(asm.Lbl("rt_gbx1")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gbx2")), Reg.BX);

    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy1")));
    asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gy2")));
    asm.Cmp(Reg.AX, Reg.BX);
    asm.Jle(yOrdered);
    asm.Xchg(Reg.AX, Reg.BX);
    asm.MarkLabel(yOrdered);
    asm.Mov(Mem.Word(asm.Lbl("rt_gby1")), Reg.AX);
    asm.Mov(Mem.Word(asm.Lbl("rt_gby2")), Reg.BX);

    // A packed VGA span is a known byte-addressed framebuffer operation, not a generic POKE.
    // Retain the pixel-by-pixel path for other modes and for any off-screen rectangle:
    // the existing runtime semantics (including out-of-range behavior) then remain unchanged.
    if (packedRows is not null) {
      asm.Cmp(Mem.Word(asm.Lbl("rt_gbx1")), (Imm)0);
      asm.Jl(planarGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gbx2")), (Imm)319);
      asm.Jg(planarGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gby1")), (Imm)0);
      asm.Jl(planarGuard!);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gby2")), (Imm)199);
      asm.Jg(planarGuard!);
      EmitPackedModeBranch(asm, packedRows);
    }

    if (planarGuard is not null)
      asm.MarkLabel(planarGuard);

    // Only in-bounds 640x480 solid-color rectangles have a certified planar
    // byte-span layout; all other modes and shapes retain per-pixel fallback.
    if (planarRows is not null) {
      asm.Cmp(Mem.Word(asm.Lbl("rt_gbx1")), (Imm)0);
      asm.Jl(slowRows);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gbx2")), (Imm)639);
      asm.Jg(slowRows);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gby1")), (Imm)0);
      asm.Jl(slowRows);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gby2")), (Imm)479);
      asm.Jg(slowRows);
      asm.Cmp(Mem.Word(asm.Lbl("rt_gcolor")), (Imm)15);
      asm.Ja(slowRows);
      EmitCertifiedPlanarBranch(asm, planarRows);
    }

    asm.MarkLabel(slowRows);
    var nextRow = asm.DefineLabel();
    asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_gby1")));   // SI = current row
    asm.MarkLabel(rowLoop);
    asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_gby2")));
    asm.Jg(rowDone);
    asm.Mov(Reg.CX, Mem.Word(asm.Lbl("rt_gbx1")));   // CX = current column
    asm.MarkLabel(colLoop);
    asm.Cmp(Reg.CX, Mem.Word(asm.Lbl("rt_gbx2")));
    asm.Jg(nextRow);
    asm.Mov(Reg.AX, Reg.CX);
    asm.Mov(Reg.BX, Reg.SI);
    asm.Mov(Reg.DX, Mem.Word(asm.Lbl("rt_gcolor")));
    asm.Call(this.Pset);
    asm.Inc(Reg.CX);
    asm.Jmp(colLoop);
    asm.MarkLabel(nextRow);
    asm.Inc(Reg.SI);
    asm.Jmp(rowLoop);
    asm.MarkLabel(rowDone);

    // the last point referenced ends at the far corner, as it does after any LINE
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gx2")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gx1")), Reg.AX);
    asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gy2")));
    asm.Mov(Mem.Word(asm.Lbl("rt_gy1")), Reg.AX);

    asm.Pop(Reg.SI);
    asm.Pop(Reg.DX);
    asm.Pop(Reg.CX);
    asm.Pop(Reg.BX);
    asm.Pop(Reg.AX);
    asm.Ret();

    if (packedRows is not null) {
      // Full rows are contiguous on SCREEN 13. Set ES and calculate the first
      // address once, then advance by the scanline stride after each fill.
      var packedLoop = asm.DefineLabel();
      var noWordTail = asm.DefineLabel();
      var noByteTail = asm.DefineLabel();
      asm.MarkLabel(packedRows);
      asm.Push(Reg.ES);
      asm.Push(Reg.DI);
      asm.Mov(Reg.SI, Mem.Word(asm.Lbl("rt_gby1")));
      asm.Mov(Reg.AX, Reg.SI);
      asm.Mov(Reg.CX, 320);
      asm.Mul(Reg.CX);
      asm.Add(Reg.AX, Mem.Word(asm.Lbl("rt_gbx1")));
      asm.Mov(Reg.DI, Reg.AX);
      asm.Mov(Reg.AX, 0xA000);
      asm.Mov(Reg.ES, Reg.AX);
      asm.Mov(Reg.BX, Mem.Word(asm.Lbl("rt_gbx2")));
      asm.Sub(Reg.BX, Mem.Word(asm.Lbl("rt_gbx1")));
      asm.Inc(Reg.BX); // Inclusive width: 1..320, so CX cannot wrap.
      asm.Mov(Reg.AX, Mem.Word(asm.Lbl("rt_gcolor")));
      asm.Mov(Reg.AH, Reg.AL);
      if (this.Use32BitFastPath) {
        // Expand the repeated colour from AX into both halves of EAX.
        asm.Mov(Reg.DX, Reg.AX);
        asm.Shl(Reg.EAX, 16);
        asm.Mov(Reg.AX, Reg.DX);
      }
      asm.Cld();
      asm.MarkLabel(packedLoop);
      asm.Mov(Reg.CX, Reg.BX);
      if (this.Use32BitFastPath) {
        asm.Shr(Reg.CX, 2);
        asm.Rep();
        asm.Stosd();
        asm.Test(Reg.BX, (Imm)2);
        asm.Jz(noWordTail);
        asm.Stosw();
        asm.MarkLabel(noWordTail);
      } else {
        asm.Shr(Reg.CX, 1);
        asm.Rep();
        asm.Stosw();
      }
      asm.Test(Reg.BX, (Imm)1);
      asm.Jz(noByteTail);
      asm.Stosb();
      asm.MarkLabel(noByteTail);
      asm.Add(Reg.DI, 320);
      asm.Sub(Reg.DI, Reg.BX);
      asm.Inc(Reg.SI);
      asm.Cmp(Reg.SI, Mem.Word(asm.Lbl("rt_gby2")));
      asm.Jle(packedLoop);
      asm.Pop(Reg.DI);
      asm.Pop(Reg.ES);
      asm.Jmp(rowDone); // One shared final graphics-cursor update.
    }
    if (planarRows is not null)
      this.EmitPlanarLineFill(asm, planarRows, rowDone);
  }
}
