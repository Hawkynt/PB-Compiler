' PB 3.6 showcase: Procedures
' @feature An expression-bodied FUNCTION, a FUNCTION returning a TYPE and one returning a tuple, BYVAL
'   TYPE parameters, overloading, default and named arguments, a nested SUB sharing its parent's
'   locals, lambdas, a capturing closure, typed and named delegates, NOINLINE and FORCEINLINE.
' @lifting Calls the optimizer could evaluate are folded to constants (Square(12) prints 144 directly).
'   A TYPE or tuple result becomes a SUB with a trailing BYREF result buffer, and the tuple a
'   generated TYPE. Overloads get distinct names, default and named arguments are filled in at
'   each call, and the nested SUB becomes a top-level SUB that receives the parent's local
'   BYREF. Each lambda is a FUNCTION plus a thunk called through CALL DWORD; the closure's
'   captured local lives in a SHARED cell, so the second call sees offset = 2000.

TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
TYPE Combine AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
FUNCTION Square(BYVAL v AS LONG) AS LONG = v * v
FUNCTION MakePoint(BYVAL x AS INTEGER, BYVAL y AS INTEGER) AS Point
  MakePoint.x = x
  MakePoint.y = y
END FUNCTION
FUNCTION DivMod(BYVAL a AS LONG, BYVAL b AS LONG) AS (LONG, LONG)
  FUNCTION = (a \ b, a MOD b)
END FUNCTION
SUB Nudge(BYVAL p AS Point)
  p.x = p.x + 100
  PRINT "inside:"; p.x;
END SUB
FUNCTION Area(BYVAL side AS INTEGER) AS INTEGER
  Area = side * side
END FUNCTION
FUNCTION Area(BYVAL w AS INTEGER, BYVAL h AS INTEGER) AS INTEGER
  Area = w * h
END FUNCTION
SUB Box(BYVAL w AS INTEGER, BYVAL h AS INTEGER = 2, BYVAL d AS INTEGER = 3)
  PRINT w; h; d
END SUB
FUNCTION SumTo(BYVAL n AS INTEGER) AS INTEGER
  DIM total AS INTEGER
  SUB AddOne(BYVAL k AS INTEGER)
    total = total + k
  END SUB
  DIM i AS INTEGER
  FOR i = 1 TO n
    AddOne i
  NEXT
  SumTo = total
END FUNCTION
FUNCTION Apply(BYVAL f AS Combine, BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
  Apply = f(a, b)
END FUNCTION
FUNCTION Twice(BYVAL v AS LONG) AS LONG NOINLINE
  Twice = v + v
END FUNCTION
FUNCTION Half(BYVAL v AS LONG) AS LONG FORCEINLINE
  Half = v \ 2
END FUNCTION
SUB Demo
  DIM offset AS LONG
  DIM addOffset AS FUNCTION(LONG) AS LONG
  offset = 1000
  addOffset = FUNCTION(x) = x + offset
  PRINT addOffset(5);
  offset = 2000
  PRINT addOffset(5)
END SUB

DIM p AS Point, q AS LONG, r AS LONG
PRINT Square(12)
p = MakePoint(3, 4)
PRINT p.x; p.y
q, r = DivMod(17, 5)
PRINT q; r
Nudge p
PRINT " outside:"; p.x
PRINT Area(5); Area(3, 4)
Box 1
Box 1, d := 9
PRINT SumTo(4)
DIM cube AS FUNCTION(LONG) AS LONG
cube = FUNCTION(BYVAL v AS LONG) AS LONG = v * v * v
PRINT cube(3)
DIM add AS Combine
add = FUNCTION(a, b) = a + b
PRINT Apply(add, 20, 22); Apply(CODEPTR32(Square2), 6, 7)
PRINT Twice(21); Half(84)
Demo
FUNCTION Square2(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
  Square2 = a * b
END FUNCTION
