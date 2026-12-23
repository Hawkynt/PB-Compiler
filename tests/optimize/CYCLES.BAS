' O0177: compare cycle estimates, independently of code size, and still run the oracle.
$OPTIMIZE SPEED

DECLARE SUB MultiplyForSpeed(BYVAL n%)

MultiplyForSpeed 3
MultiplyForSpeed 5
END

' @scenario MultiplyForSpeed
' @what     n% * 85 converted to INTEGER, with two call sites so n% is not a propagated
'           constant (pb36 computes an unconverted INTEGER product exactly, as a LONG)
' @expect   on 8086, the shift/add chain costs less than the hardware multiply
' @target   8086-speed
' @assert   estimated-cycles-better-than-unoptimized
' @status   done
SUB MultiplyForSpeed(BYVAL n%) NOINLINE
  PRINT "mul85"; CINT(n% * 85)
END SUB
