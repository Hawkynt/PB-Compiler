' ===========================================================================
' Optimization battery - code generation (O1..O25 outside the range lattice)
' ===========================================================================
' Same contract as RANGES.BAS: one NOINLINE SUB per scenario, its header says
' what the optimizer should do, OptimizationBatteryTests checks the emitted
' bytes, and the whole file also runs (output must match CODEGEN.expected with
' the optimizer both on and off).
' ===========================================================================
$OPTIMIZE SPEED

DECLARE SUB ConstantExpressionFolded()
DECLARE SUB DeadStoreRemoved(BYVAL n%)
DECLARE SUB UnreachableCodeDropped(BYVAL n%)
DECLARE SUB CommonSubexpressionReused(BYVAL y%, BYVAL x%)
DECLARE SUB MultiplyByPowerOfTwoIsShifts(BYVAL n%)
DECLARE SUB MultiplyByFourBitConstIsShifts(BYVAL n%)
DECLARE SUB IntegerMaxFoldsWithoutFpu(BYVAL a%, BYVAL b%)
DECLARE SUB IntegerSignIsBranchless(BYVAL a%)
DECLARE SUB SwapIsInline(BYVAL a%, BYVAL b%)
DECLARE SUB LenZeroIsHandleTest(BYVAL n%)
DECLARE SUB OnGotoIsJumpTable(BYVAL n%)
DECLARE SUB PrintChrIsDirect(BYVAL n%)
DECLARE SUB BitTestUsesTest(BYVAL x%)
DECLARE SUB MinMaxDiamondFolds(BYVAL a%, BYVAL b%)
DECLARE SUB LongMaxFoldsWithoutFpu(BYVAL a&, BYVAL b&)
DECLARE SUB DivideByPowerOfTwoIsShifts(BYVAL n%)
DECLARE SUB DivideByConstantIsReciprocal(BYVAL n%)
DECLARE SUB TrivialFunctionInlined(BYVAL n%)
DECLARE SUB PureCallFoldedAtCompileTime()
DECLARE SUB ZeroUsesXorIdiom()
DECLARE SUB LoopInvariantHoisted(BYVAL k%)
DECLARE SUB SelfTailCallIsAJump(BYVAL n%, BYVAL acc%)
DECLARE SUB DenseSelectIsJumpTable(BYVAL n%)
DECLARE SUB FrameZeroingElided(BYVAL n%)
DECLARE SUB SmallLoopUnrolled()
DECLARE SUB ConstantArgumentPropagated(BYVAL n%)
DECLARE SUB StringChainSingleAllocation(BYVAL n%)
DECLARE SUB CopyPropagated(BYVAL n%)
DECLARE SUB TwoDimensionalIndexStrengthReduced()
DECLARE SUB LongArithmeticStaysOffTheFpu(BYVAL n%)
DECLARE SUB AccumulateOverArrayIsHandQuality(BYVAL n%)
DECLARE SUB ComparisonBranchesOnItsOwnFlags(BYVAL n%)
DECLARE SUB ConstantStoredAsImmediate(BYVAL n%)
DECLARE SUB MaxScanReadsEachElementOnce()
DECLARE SUB BoundedMultiplyStaysOffTheFpu(BYVAL n%)
DECLARE SUB HotAccumulatorWinsTheRegister(BYVAL n%)
DECLARE SUB AndOrConditionShortCircuits(BYVAL n%)
DECLARE SUB ParityTestIsAMask(BYVAL n%)
DECLARE SUB Callee(BYVAL fixed%, BYVAL varying%)
DECLARE FUNCTION Doubled%(BYVAL v%)
DECLARE FUNCTION PureSquare%(BYVAL v%)

ConstantExpressionFolded
DeadStoreRemoved 3
UnreachableCodeDropped 4
CommonSubexpressionReused 5, 6
MultiplyByPowerOfTwoIsShifts 7
MultiplyByFourBitConstIsShifts 3
IntegerMaxFoldsWithoutFpu 3, 8
IntegerMaxFoldsWithoutFpu -7, -3
IntegerSignIsBranchless 3
IntegerSignIsBranchless -4
SwapIsInline 3, 8
LenZeroIsHandleTest 2
OnGotoIsJumpTable 0
OnGotoIsJumpTable 1
OnGotoIsJumpTable 3
OnGotoIsJumpTable 5
PrintChrIsDirect 2
BitTestUsesTest 5
MinMaxDiamondFolds 3, 8
MinMaxDiamondFolds -12, 3
LongMaxFoldsWithoutFpu 100000, 70000
DivideByPowerOfTwoIsShifts 64
DivideByConstantIsReciprocal 250
DivideByConstantIsReciprocal -37
TrivialFunctionInlined 8
PureCallFoldedAtCompileTime
ZeroUsesXorIdiom
LoopInvariantHoisted 9
SelfTailCallIsAJump 5, 0
DenseSelectIsJumpTable 3
FrameZeroingElided 11
SmallLoopUnrolled
ConstantArgumentPropagated 2
StringChainSingleAllocation 4
CopyPropagated 12
TwoDimensionalIndexStrengthReduced
LongArithmeticStaysOffTheFpu 4
AccumulateOverArrayIsHandQuality 3
ComparisonBranchesOnItsOwnFlags 9
ConstantStoredAsImmediate 4
ConstantStoredAsImmediate 0
MaxScanReadsEachElementOnce
BoundedMultiplyStaysOffTheFpu 9
HotAccumulatorWinsTheRegister 7
AndOrConditionShortCircuits 42
ParityTestIsAMask -7
ParityTestIsAMask 12
END

' ---------------------------------------------------------------------------
' @scenario ConstantExpressionFolded
' @what     an expression over literals only
' @expect   O1 folds the whole thing at compile time - no arithmetic survives
' @assert   absent imul-bx
' @assert   absent-call rt_raise
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB ConstantExpressionFolded() NOINLINE
  x% = 2 * 3 + 4 * 5
  PRINT "const"; x%
END SUB

' ---------------------------------------------------------------------------
' @scenario DeadStoreRemoved
' @what     a local assigned twice with no read in between
' @expect   O2/SSA dead-store elimination drops the first store
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB DeadStoreRemoved(BYVAL n%) NOINLINE
  t% = n% + 111
  t% = n% + 222
  PRINT "deadstore"; t%
END SUB

' ---------------------------------------------------------------------------
' @scenario UnreachableCodeDropped
' @what     statements after an unconditional EXIT SUB
' @expect   the pruner never emits them
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB UnreachableCodeDropped(BYVAL n%) NOINLINE
  PRINT "unreach"; n%
  EXIT SUB
  PRINT "never"; n% * 3 + 7
  PRINT "never either"; n% * 5 + 9
END SUB

' ---------------------------------------------------------------------------
' @scenario CommonSubexpressionReused
' @what     y%*320+x% computed twice in a row
' @expect   O3 computes it once and reloads the slot
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB CommonSubexpressionReused(BYVAL y%, BYVAL x%) NOINLINE
  a% = y% * 320 + x%
  b% = y% * 320 + x%
  PRINT "cse"; a% + b%
END SUB

' ---------------------------------------------------------------------------
' @scenario MultiplyByPowerOfTwoIsShifts
' @what     n% * 8
' @expect   O4 lowers it to shifts - the 8086 IMUL is ~128 cycles
' @assert   absent imul-bx
' @status   done
' ---------------------------------------------------------------------------
SUB MultiplyByPowerOfTwoIsShifts(BYVAL n%) NOINLINE
  PRINT "mulshift"; n% * 8
END SUB

' ---------------------------------------------------------------------------
' @scenario MultiplyByFourBitConstIsShifts
' @what     n% * 85 - a four-set-bit multiplier (85 = 1010101b)
' @expect   O0078 threads x<<k through BX for one (shift, add) per term; the
'           O0174 cost model fires it only where the multiply is slow (the
'           default 8086 tier here), keeping the compact IMUL on a Pentium
' @assert   absent imul-bx
' @status   done
' ---------------------------------------------------------------------------
SUB MultiplyByFourBitConstIsShifts(BYVAL n%) NOINLINE
  PRINT "mul85"; n% * 85
END SUB

' ---------------------------------------------------------------------------
' @scenario IntegerMaxFoldsWithoutFpu
' @what     MAX% over two INTEGER arguments
' @expect   O0108/O0248 fold it with a signed integer compare - no x87 round-trip
' @note     TWO call sites, and that is load-bearing: from a single literal one
'           the routed back end propagates a% and b% in and folds MAX% to a
'           constant, leaving no compare to assert about. The second site makes
'           BOTH arguments genuinely unknown - varying only a% leaves b% a
'           literal and the compare becomes CMP AX,imm - and takes the other
'           arm of MIN%(-5, a%) as well.
' @assert   absent fild-dword
' @assert   present cmp-ax-bx|cmp-ax-frame|cmp-frame-ax
' @status   done
' ---------------------------------------------------------------------------
SUB IntegerMaxFoldsWithoutFpu(BYVAL a%, BYVAL b%) NOINLINE
  PRINT "imax"; MAX%(a%, b%)
  PRINT "imin"; MIN%(-5, a%)
  PRINT "itie"; MAX%(a%, a%)
END SUB

' ---------------------------------------------------------------------------
' @scenario IntegerSignIsBranchless
' @what     SGN over an INTEGER argument
' @expect   O0249 emits the branchless cwd/neg/adc sign - no x87 round-trip, no branch
' @note     TWO call sites, and that is load-bearing: from a single literal one
'           the routed back end folds every SGN here to a constant, so there is
'           no sign left to compute branchlessly. The second site is negative,
'           which also swaps which arm each SGN answers.
' @assert   absent fild-dword
' @assert   present cwd
' @status   done
' ---------------------------------------------------------------------------
SUB IntegerSignIsBranchless(BYVAL a%) NOINLINE
  DIM mn AS INTEGER
  mn = -32768
  PRINT "spos"; SGN(a%)
  PRINT "sneg"; SGN(-a%)
  PRINT "szero"; SGN(a% - a%)
  PRINT "smin"; SGN(mn)
END SUB

' ---------------------------------------------------------------------------
' @scenario SwapIsInline
' @what     SWAP of two direct scalar cells (INTEGER, LONG, dynamic string)
' @expect   O0020 exchanges them inline (mov/xchg/mov per word) - no rt_swap call
' @assert   absent-call rt_swap
' @status   done
' ---------------------------------------------------------------------------
' ---------------------------------------------------------------------------
' @scenario LenZeroIsHandleTest
' @what     LEN(s$) = 0 / <> 0 for a dynamic-string variable
' @expect   O0181 lowers it to the handle test (OR AX,AX) - no rt_len call
' @assert   absent-call rt_len
' @status   done
' ---------------------------------------------------------------------------
' ---------------------------------------------------------------------------
' @scenario PrintChrIsDirect
' @what     PRINT CHR$(n) for printable and computed byte values
' @expect   O0286 prints the byte through rt_print_str on a scratch cell - no
'           1-char string is allocated (rt_str_print, the handle path, is gone)
' @assert   absent-call rt_str_print
' @status   done
' ---------------------------------------------------------------------------
' ---------------------------------------------------------------------------
' @scenario BitTestUsesTest
' @what     IF x% AND mask - bit-flag conditions, bare and compared against 0
' @expect   O0081 emits TEST ax,mask instead of AND ax,mask + a separate test, so
'           no AND-with-immediate materializes the masked value; (x AND mask) = 0
'           and <> 0 take the same TEST, only the branch polarity differs. Every
'           mask here is distinct - a mask used twice would be CSE'd and would
'           legitimately have to materialize its value
' @assert   absent and-ax-imm8
' @status   done
' ---------------------------------------------------------------------------
SUB BitTestUsesTest(BYVAL x%) NOINLINE
  IF x% AND 4 THEN PRINT "b4 set" ELSE PRINT "b4 clr"
  IF x% AND 1 THEN PRINT "b0 set" ELSE PRINT "b0 clr"
  IF x% AND 2 THEN PRINT "b1 set" ELSE PRINT "b1 clr"
  IF (x% AND 8) = 0 THEN PRINT "e8 T" ELSE PRINT "e8 F"
  IF (x% AND 12) = 0 THEN PRINT "e4 T" ELSE PRINT "e4 F"
  IF (x% AND 3) <> 0 THEN PRINT "n1 T" ELSE PRINT "n1 F"
  IF (x% AND 16) <> 0 THEN PRINT "n2 T" ELSE PRINT "n2 F"
END SUB

SUB PrintChrIsDirect(BYVAL n%) NOINLINE
  PRINT CHR$(72); CHR$(105);
  PRINT CHR$(n% + 33)
END SUB

' ---------------------------------------------------------------------------
' @scenario OnGotoIsJumpTable
' @what     ON n% GOTO with four targets, in-range and out-of-range selectors
' @expect   O0029 dispatches through a jump table (present cmp-ax-imm bounds check)
'           instead of the linear dec/JNZ chain; out-of-range falls through
' @assert   present cmp-ax-imm
' @status   done
' ---------------------------------------------------------------------------
SUB OnGotoIsJumpTable(BYVAL n%) NOINLINE
  ON n% GOTO t1, t2, t3, t4
  PRINT "og0"
  EXIT SUB
  t1: PRINT "og1" : EXIT SUB
  t2: PRINT "og2" : EXIT SUB
  t3: PRINT "og3" : EXIT SUB
  t4: PRINT "og4" : EXIT SUB
END SUB

SUB LenZeroIsHandleTest(BYVAL n%) NOINLINE
  DIM s$, e$
  s$ = MID$("hi", 1, n%)
  e$ = MID$(s$, 9, 1)
  IF LEN(e$) = 0 THEN PRINT "lz1 ok" ELSE PRINT "lz1 FAIL"
  IF LEN(s$) <> 0 THEN PRINT "lz2 ok" ELSE PRINT "lz2 FAIL"
  IF LEN(s$) = 0 THEN PRINT "lz3 FAIL" ELSE PRINT "lz3 ok"
END SUB

SUB SwapIsInline(BYVAL a%, BYVAL b%) NOINLINE
  DIM x%, y%
  x% = a% : y% = b%
  SWAP x%, y%
  IF x% = 8 AND y% = 3 THEN PRINT "swi ok" ELSE PRINT "swi FAIL"
  DIM p AS LONG, q AS LONG
  p = 100000 : q = 200000
  SWAP p, q
  IF p = 200000 AND q = 100000 THEN PRINT "swl ok" ELSE PRINT "swl FAIL"
  DIM s$, t$
  s$ = "aa" : t$ = "bb"
  SWAP s$, t$
  IF s$ = "bb" AND t$ = "aa" THEN PRINT "sws ok" ELSE PRINT "sws FAIL"
END SUB

' ---------------------------------------------------------------------------
' @scenario MinMaxDiamondFolds
' @what     IF a% > b% THEN m% = a% ELSE m% = b% - the hand-written max diamond
' @expect   O0248 folds it to the integer CMP/keep the MAX% intrinsic emits
' @note     TWO call sites, and that is load-bearing: from a single literal one
'           the routed back end folds all six diamonds to constants, so nothing
'           compares anything. The second site takes the OPPOSITE arm of every
'           one of them, which is worth having on the direct path too.
' @assert   present cmp-ax-bx|cmp-ax-frame
' @status   done
' ---------------------------------------------------------------------------
SUB MinMaxDiamondFolds(BYVAL a%, BYVAL b%) NOINLINE
  DIM m%
  IF a% > b% THEN m% = a% ELSE m% = b%
  PRINT "dmax"; m%
  IF a% < b% THEN m% = a% ELSE m% = b%
  PRINT "dmin"; m%
  IF a% >= -9 THEN m% = a% ELSE m% = -9
  PRINT "dclamp"; m%
  m% = a%
  IF m% > 5 THEN m% = 5
  PRINT "chi"; m%
  m% = a%
  IF m% < 4 THEN m% = 4
  PRINT "clo"; m%
  m% = b%
  IF m% > 5 THEN m% = 5
  PRINT "chi2"; m%
END SUB

' ---------------------------------------------------------------------------
' @scenario LongMaxFoldsWithoutFpu
' @what     MAX/MIN over LONG arguments
' @expect   O0248 folds it with a signed 32-bit compare instead of the x87 min/max
'           round-trip. Correctness is proven by this file's DOSBox self-diff
'           (optimizer on and off both match the expected output); the emitted
'           cmp dx,cx / cmp ax,bx signature is pinned in isolation by the
'           Emit_GivenLongMinMax unit test, because the LONG PRINT's runtime
'           formatting makes the per-SUB byte extraction here unreliable
' @status   done
' ---------------------------------------------------------------------------
SUB LongMaxFoldsWithoutFpu(BYVAL a&, BYVAL b&) NOINLINE
  DIM m AS LONG
  PRINT "lmax"; MAX(a&, b&)
  PRINT "lmin"; MIN(a&, -100000)
  PRINT "llow"; MAX(a&, a& - 1)
  IF a& > b& THEN m = a& ELSE m = b&
  PRINT "ldia"; m
  m = a&
  IF m > 50000 THEN m = 50000
  PRINT "lclamp"; m
END SUB

' ---------------------------------------------------------------------------
' @scenario DivideByPowerOfTwoIsShifts
' @what     n% \ 8 with PB's truncate-toward-zero fix-up
' @expect   O4 lowers it to a bias + arithmetic shift, no divide instruction
' @assert   absent idiv-bx
' @status   done
' ---------------------------------------------------------------------------
SUB DivideByPowerOfTwoIsShifts(BYVAL n%) NOINLINE
  PRINT "divshift"; n% \ 8
END SUB

' ---------------------------------------------------------------------------
' @scenario DivideByConstantIsReciprocal
' @what     n% \ 10 - a non-power-of-two constant divisor
' @expect   the verified reciprocal multiply replaces IDIV entirely
' @note     TWO call sites, and that is load-bearing: from a single literal one
'           the routed back end divides at compile time and emits neither IDIV
'           nor the reciprocal. The second site is negative, which is the case
'           the signed correction after the multiply exists for.
' @assert   absent idiv-bx
' @assert   present imul-bx|imul-cx
' @status   done
' ---------------------------------------------------------------------------
SUB DivideByConstantIsReciprocal(BYVAL n%) NOINLINE
  PRINT "recip"; n% \ 10
END SUB

' ---------------------------------------------------------------------------
' @scenario TrivialFunctionInlined
' @what     a call to a one-expression FUNCTION
' @expect   O6 substitutes the body - no call survives in the caller
' @assert   absent-call Doubled
' @status   done
' ---------------------------------------------------------------------------
SUB TrivialFunctionInlined(BYVAL n%) NOINLINE
  PRINT "inline"; Doubled(n%)
END SUB

FUNCTION Doubled%(BYVAL v%)
  Doubled = v% + v%
END FUNCTION

' ---------------------------------------------------------------------------
' @scenario PureCallFoldedAtCompileTime
' @what     a pure FUNCTION called with a constant argument
' @expect   O25 interprets it at compile time and leaves only the literal
' @assert   absent-call PureSquare
' @status   done
' ---------------------------------------------------------------------------
SUB PureCallFoldedAtCompileTime() NOINLINE
  PRINT "purefold"; PureSquare(12)
END SUB

FUNCTION PureSquare%(BYVAL v%)
  PureSquare = v% * v%
END FUNCTION

' ---------------------------------------------------------------------------
' @scenario ZeroUsesXorIdiom
' @what     a constant zero handed to the runtime in a register
' @expect   O8 emits XOR AX,AX rather than MOV AX,0. The zero goes to OUT (port 80h, the POST
'           diagnostic port, harmless) because PRINT alone no longer needs a register: the
'           printed " 0 " is rendered at compile time.
' @assert   present xor-ax-ax
' @status   done
' ---------------------------------------------------------------------------
SUB ZeroUsesXorIdiom() NOINLINE
  z% = 0
  OUT &H80, z%
  PRINT "zero"; z%
END SUB

' ---------------------------------------------------------------------------
' @scenario LoopInvariantHoisted
' @what     k%*17 recomputed every iteration although nothing in the loop
'           writes k%
' @expect   O22 hoists it into the preheader
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB LoopInvariantHoisted(BYVAL k%) NOINLINE
  s% = 0
  FOR i% = 1 TO 10
    s% = s% + k% * 17
  NEXT i%
  PRINT "licm"; s%
END SUB

' ---------------------------------------------------------------------------
' @scenario SelfTailCallIsAJump
' @what     a self-call in tail position
' @expect   O14 turns the recursion into a jump back to frame entry, so the
'           SUB contains no call to itself and runs in constant stack space
' @assert   absent-call SelfTailCallIsAJump
' @status   done
' ---------------------------------------------------------------------------
SUB SelfTailCallIsAJump(BYVAL n%, BYVAL acc%) NOINLINE
  IF n% = 0 THEN
    PRINT "tailcall"; acc%
    EXIT SUB
  END IF
  SelfTailCallIsAJump n% - 1, acc% + n%
END SUB

' ---------------------------------------------------------------------------
' @scenario DenseSelectIsJumpTable
' @what     a SELECT CASE over a dense run of integer constants
' @expect   O23 dispatches through a word jump table instead of a compare chain,
'           so the arms cost one indexed jump rather than N comparisons
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB DenseSelectIsJumpTable(BYVAL n%) NOINLINE
  r% = 0
  SELECT CASE n%
    CASE 0 : r% = 10
    CASE 1 : r% = 20
    CASE 2 : r% = 30
    CASE 3 : r% = 40
    CASE 4 : r% = 50
    CASE 5 : r% = 60
    CASE ELSE : r% = 99
  END SELECT
  PRINT "jumptable"; r%
END SUB

' ---------------------------------------------------------------------------
' @scenario FrameZeroingElided
' @what     a SUB whose every local is assigned before it is read
' @expect   O19 drops the per-invocation frame zero fill (REP STOSW)
' @assert   absent rep-stosw
' @status   done
' ---------------------------------------------------------------------------
SUB FrameZeroingElided(BYVAL n%) NOINLINE
  a% = n% + 1
  b% = a% * 2
  PRINT "framezero"; b%
END SUB

' ---------------------------------------------------------------------------
' @scenario SmallLoopUnrolled
' @what     a constant-trip INTEGER FOR loop with a tiny body
' @expect   O7 unrolls it under $OPTIMIZE SPEED - no loop-back branch remains
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB SmallLoopUnrolled() NOINLINE
  s% = 0
  FOR i% = 1 TO 4
    s% = s% + i%
  NEXT i%
  PRINT "unroll"; s%
END SUB

' ---------------------------------------------------------------------------
' @scenario ConstantArgumentPropagated
' @what     the caller hands Callee the same constant 100 at every call site
' @expect   nothing here: the win lands in the callee (see ConstantParameterIsALiteral).
'           $OPTIMIZE SPEED may even grow this SUB - trading size for cycles is its contract
' @assert   present-call Callee
' @status   done
' ---------------------------------------------------------------------------
SUB ConstantArgumentPropagated(BYVAL n%) NOINLINE
  Callee 100, n%
  Callee 100, n% + 1
END SUB

' ---------------------------------------------------------------------------
' @scenario Callee
' @what     a parameter that is the same constant at every call site and never
'           written in the body
' @expect   O18 IPCP reads it as that literal, so the parameter slot is never
'           loaded - the body shrinks
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB Callee(BYVAL fixed%, BYVAL varying%) NOINLINE
  PRINT "ipcp"; fixed% + varying%
END SUB

' ---------------------------------------------------------------------------
' @scenario StringChainSingleAllocation
' @what     a three-operand concatenation chain
' @expect   O24 builds it in one allocation instead of one per node: the chain
'           goes through rt_strcatn (sum the lengths, allocate once, copy) rather
'           than a pairwise rt_strcat per operator
' @assert   present-call rt_strcatn
' @status   done
' ---------------------------------------------------------------------------
SUB StringChainSingleAllocation(BYVAL n%) NOINLINE
  a$ = "one"
  b$ = "two"
  c$ = a$ + b$ + "three"
  PRINT "concat"; c$; n%
END SUB

' ---------------------------------------------------------------------------
' @scenario CopyPropagated
' @what     y% = x% then only y% is read
' @expect   O21 redirects the reads to x% and drops the copy entirely
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB CopyPropagated(BYVAL n%) NOINLINE
  x% = n% * 3
  y% = x%
  PRINT "copyprop"; y% + y%
END SUB

' ---------------------------------------------------------------------------
' @scenario TwoDimensionalIndexStrengthReduced
' @what     a rank-2 array walked by two nested counters
' @expect   the per-element address math is reduced to pointer stepping rather
'           than a multiply per access
' @assert   absent imul-bx
' @status   done
' ---------------------------------------------------------------------------
SUB TwoDimensionalIndexStrengthReduced() NOINLINE
  DIM g%(0 TO 3, 0 TO 3)
  FOR r% = 0 TO 3
    FOR c% = 0 TO 3
      g%(r%, c%) = r% + c%
    NEXT c%
  NEXT r%
  PRINT "twodim"; g%(3, 3)
END SUB

' ---------------------------------------------------------------------------
' @scenario LongArithmeticStaysOffTheFpu
' @what     an accumulator loop over LONG values - PB promotes +,-,* over
'           integral operands to floating point, so the naive lowering pays
'           FILD / the x87 op / FISTP and a memory staging cell at each end
' @expect   O13's 32-bit form computes it on the integer ALU instead; the only
'           thing left of the promotion is the overflow guard that reproduces
'           the x87's out-of-range sentinel
' @assert   absent fild-dword
' @assert   absent fistp-dword
' @status   done
' ---------------------------------------------------------------------------
SUB LongArithmeticStaysOffTheFpu(BYVAL n%) NOINLINE
  DIM acc AS LONG, step AS LONG
  step = n% AND 7
  acc = 0
  FOR i% = 1 TO 20
    acc = acc + step
    acc = acc - 1
  NEXT i%
  PRINT "longacc"; acc
END SUB

' ---------------------------------------------------------------------------
' @scenario AccumulateOverArrayIsHandQuality
' @what     the commonest loop there is: accumulate over an array
' @expect   what a person writing this by hand would produce - the counter, the
'           accumulator and the element pointer all live in registers, so the
'           whole loop is ADD DI,[BX], ADD BX,2, INC AX, CMP/JLE (the pointer in
'           BX or SI, whichever the allocator has free). There is
'           no subscript arithmetic left at all: the address is not rebuilt from
'           the counter (no MOV BX,AX), it is stepped, and the element is read
'           straight into the ALU op rather than staged through a register with
'           a PUSH/POP pair around it
' @assert   absent imul-bx
' @assert   absent push-ax-pop-ax
' @assert   absent mov-bx-ax
' @assert   present add-di-mem-bx|add-di-mem-si
' @assert   present add-bx-2|add-si-2
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB AccumulateOverArrayIsHandQuality(BYVAL n%) NOINLINE
  DIM a%(0 TO 49)
  a%(7) = n%
  s% = 0
  FOR i% = 0 TO 49
    s% = s% + a%(i%)
  NEXT i%
  PRINT "accumulate"; s%
END SUB

' ---------------------------------------------------------------------------
' @scenario ComparisonBranchesOnItsOwnFlags
' @what     the shape almost every conditional has: IF <comparison> THEN
' @expect   the CMP's flags drive the branch. PB's truth value is -1/0, but when
'           the comparison IS the condition nothing ever reads that value, so
'           materializing it (MOV AX,-1 / Jcc / MOV AX,0) and then testing it
'           (TEST AX,AX) is five dead instructions per conditional - a person
'           writing this by hand would emit CMP / Jcc and nothing else. The
'           closing jump of a THEN arm with no ELSE is a jump to the next
'           instruction and disappears too
' @assert   absent mov-ax-minus1
' @assert   absent test-ax-ax
' @assert   absent jmp-to-next
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB ComparisonBranchesOnItsOwnFlags(BYVAL n%) NOINLINE
  DIM hits%, i%
  FOR i% = 1 TO 20
    IF i% > n% THEN
      hits% = hits% + 1
    END IF
  NEXT i%
  PRINT "cmpbranch"; hits%
END SUB

' ---------------------------------------------------------------------------
' @scenario ConstantStoredAsImmediate
' @what     assigning a compile-time constant to a local
' @expect   one store of an immediate (MOV WORD PTR [bp-x],imm), not a load into
'           the accumulator and a copy out of it. -32768 is the interesting one:
'           the literal is LONG and the negation is float-promoted, so the plain
'           path drives it through the x87 (FILD / FCHS / FISTP) to land two
'           bytes in a cell whose value is known at compile time
' @note     TWO call sites, and that is load-bearing: from a single literal one
'           the routed back end resolves the IF and prints a folded constant, so
'           nothing is ever stored. The second site takes the other branch.
' @assert   absent fild-dword
' @assert   present mov-mem-imm
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB ConstantStoredAsImmediate(BYVAL n%) NOINLINE
  DIM low%, high%
  low% = -32768
  high% = 32767
  IF n% > 0 THEN low% = low% + 1
  PRINT "constimm"; low%; high%
END SUB

' ---------------------------------------------------------------------------
' @scenario MaxScanReadsEachElementOnce
' @what     the max-scan idiom, where the condition and the arm name the same
'           array element
' @expect   the element is fetched once. Cross-block CSE keeps the value the
'           condition loaded available to the arm the condition dominates, and
'           redundant-load elimination then drops the reload of the slot as
'           well, because the register still holds it: one MOV r,[BX] per
'           iteration (through a displacement, or a stepped pointer) - the arm
'           reuses the register, not the slot
' @assert   count mov-ax-mem-bx|mov-dx-mem-bx 1
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB MaxScanReadsEachElementOnce() NOINLINE
  DIM a%(0 TO 19), m%, i%
  FOR i% = 0 TO 19
    a%(i%) = (i% * 7) MOD 23
  NEXT i%
  m% = -32768
  FOR i% = 0 TO 19
    IF a%(i%) > m% THEN m% = a%(i%)
  NEXT i%
  PRINT "maxscan"; m%
END SUB

' ---------------------------------------------------------------------------
' @scenario BoundedMultiplyStaysOffTheFpu
' @what     a LONG-typed product whose operands have provably small ranges
' @expect   the optimizer proves the product fits int32 from the operand ranges
'           (each masked to <= 255, so the product is <= 65025 << 2^31) and
'           computes it in the native 32-bit ALU. PB promotes an integer multiply
'           to floating point, so without the range proof this pays the full x87
'           round-trip - FILD each operand, FMUL, FISTP the result - for a value
'           that never needed the FPU at all. Range facts avoid the whole thing.
' @assert   absent fild-dword
' @assert   absent fistp-dword
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB BoundedMultiplyStaysOffTheFpu(BYVAL n%) NOINLINE
  DIM p AS LONG, acc AS LONG, i%
  acc = 0
  FOR i% = 0 TO 40
    p = (i% AND 255) * (n% AND 255)
    acc = acc + p
  NEXT i%
  PRINT "boundedmul"; acc
END SUB

' ---------------------------------------------------------------------------
' @scenario HotAccumulatorWinsTheRegister
' @what     a loop with both a throwaway scratch and a real accumulator
' @expect   the register (DI) goes to the value carried ACROSS iterations - the
'           self-referential accumulator acc = acc + x - not to the scratch that
'           is recomputed and dies each pass. The scratch reaches the ALU op from
'           memory (add di,[scratch]); parking the scratch in DI instead would
'           leave the hot accumulator in memory, load/store every iteration. So
'           the accumulate is an add straight into the resident register, and there
'           is no per-iteration load+store of the accumulator
' @note     what the accumulate READS is not part of the expectation. The direct
'           emitter takes the scratch from memory (ADD DI,[BP-4]); the routed one
'           keeps BOTH in registers (ADD SI,AX) and needs no frame at all, which
'           is this scenario's point carried further rather than missed. Naming
'           only the first would fail the emitter that does better.
' @assert   present add-di-mem-bp|add-si-ax
' @assert   absent push-ax-pop-ax
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB HotAccumulatorWinsTheRegister(BYVAL n%) NOINLINE
  DIM acc%, scratch%, i%
  acc% = 0
  FOR i% = 1 TO 100
    scratch% = i% AND n%
    acc% = acc% + scratch%
  NEXT i%
  PRINT "hotacc"; acc%
END SUB

' ---------------------------------------------------------------------------
' @scenario AndOrConditionShortCircuits
' @what     IF <cmp> AND <cmp> (and OR) as the whole condition
' @expect   the comparisons short-circuit into conditional branches, the way a
'           person writes IF x>0 AND x<100 by hand: CMP / JLE skip / CMP / JGE
'           skip. PB's AND/OR are bitwise, but over comparison results (-1/0)
'           they equal the logical operators, and pure operands have no side
'           effect to skip - so materializing each comparison as -1/0, bitwise-
'           ANDing them and testing the result (four instructions of truth-value
'           machinery per operand, plus a PUSH/POP to stage the two) is all dead
' @assert   absent mov-ax-minus1
' @assert   absent push-ax-pop-ax
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB AndOrConditionShortCircuits(BYVAL n%) NOINLINE
  DIM r%
  r% = 0
  IF n% > 0 AND n% < 100 THEN r% = r% + 1
  IF n% = 5 OR n% = 42 THEN r% = r% + 10
  PRINT "shortcircuit"; r%
END SUB

' ---------------------------------------------------------------------------
' @scenario ParityTestIsAMask
' @what     n MOD 2^j compared to zero (the even/odd test)
' @expect   n MOD 2 = 0 tests only whether the low bit is zero, which n AND 1
'           answers directly - the signed-modulo fixup (CWD then a five-op sign
'           correction for a negative dividend) never changes whether the result
'           is zero, so it is dead here. The condition becomes AND ax,1 driving
'           the branch on its own flags, not a full IDIV-style modulo followed by
'           a compare
' @note     TWO call sites with different arguments: from one, IPCP proves n and the SUB
'           computes nothing - every absent-assertion here would hold for no reason. The
'           byte bound is what separates the mask (63 bytes) from the sign-biased
'           remainder it replaces (95), which uses neither CWD nor IDIV either.
' @assert   absent cwd
' @assert   absent idiv-bx
' @assert   bytes<= 70
' @assert   smaller-than-unoptimized
' @status   done
' ---------------------------------------------------------------------------
SUB ParityTestIsAMask(BYVAL n%) NOINLINE
  DIM r%
  r% = 0
  IF n% MOD 2 = 0 THEN r% = r% + 1
  IF n% MOD 4 <> 0 THEN r% = r% + 10
  PRINT "parity"; r%
END SUB
