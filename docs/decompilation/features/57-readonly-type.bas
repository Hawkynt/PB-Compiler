' @title: READONLY TYPE
' @desc:  Fields of a READONLY TYPE are set only by its constructor; the check is compile-time, so the decompilation is the plain TYPE.
TYPE Vec2 READONLY
  x AS LONG
  y AS LONG
  SUB Vec2(BYVAL ax AS LONG, BYVAL ay AS LONG)
    THIS.x = ax
    THIS.y = ay
  END SUB
END TYPE
DIM v = Vec2(1, 2)
PRINT v.x; v.y
