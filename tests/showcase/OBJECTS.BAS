' PB 3.6 showcase: Object model
' @feature TYPE methods, an expression-bodied method, computed, auto-implemented and anonymous
'   properties with FIELD and VALUE, constructors, a READONLY type, and OPERATOR + and =
'   overloads.
' @lifting Each member becomes an ordinary SUB or FUNCTION named Type_Member that takes the instance as
'   BYREF THIS. Property reads and writes become get_ and set_ calls; only the properties that
'   need storage keep a backing field in the TYPE. A constructor is a call with the target as
'   THIS, and an operator is a call whose TYPE result goes through a BYREF buffer. READONLY is a
'   compile-time check and leaves nothing to lift.

TYPE Rect
  w AS INTEGER
  h AS INTEGER
  SUB Rect(BYVAL rw AS INTEGER, BYVAL rh AS INTEGER)
    THIS.w = rw
    THIS.h = rh
  END SUB
  FUNCTION Perimeter() AS INTEGER = 2 * (THIS.w + THIS.h)
  SUB Grow(BYVAL by AS INTEGER)
    THIS.w = THIS.w + by
    THIS.h = THIS.h + by
  END SUB
  PROPERTY GET Area AS LONG = CLNG(THIS.w) * THIS.h
  PROPERTY GET Label AS STRING
    Label = "rect" + LTRIM$(STR$(THIS.w)) + "x" + LTRIM$(STR$(THIS.h))
  END PROPERTY
  PROPERTY Count AS LONG
  PROPERTY GET Tag AS LONG
  PROPERTY SET Tag AS LONG
  PROPERTY GET Scale AS INTEGER
    Scale = FIELD
  END PROPERTY
  PROPERTY SET Scale AS INTEGER = 2 * VALUE
END TYPE
TYPE Vec2 READONLY
  x AS LONG
  y AS LONG
  SUB Vec2(BYVAL ax AS LONG, BYVAL ay AS LONG)
    THIS.x = ax
    THIS.y = ay
  END SUB
  OPERATOR + (o AS Vec2) AS Vec2
    FUNCTION = Vec2(THIS.x + o.x, THIS.y + o.y)
  END OPERATOR
  OPERATOR = (o AS Vec2) AS INTEGER
    FUNCTION = (THIS.x = o.x) AND (THIS.y = o.y)
  END OPERATOR
END TYPE
DIM r AS Rect
r = Rect(3, 4)
PRINT r.Perimeter(); r.Area; " "; r.Label
r.Grow(1)
PRINT r.Perimeter(); r.Area; " "; r.Label
r.Count = 7: r.Count = r.Count + 1
r.Scale = 5
r.Tag = 42
PRINT r.Count; r.Scale; r.Tag
DIM a AS Vec2, b AS Vec2, c AS Vec2
a = Vec2(1, 2)
b = Vec2(10, 20)
c = a + b
DIM d AS Vec2
d = Vec2(1, 2)
PRINT c.x; c.y; (c = a); (a = d)
