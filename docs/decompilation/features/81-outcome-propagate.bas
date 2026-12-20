' @title: Outcome and PROPAGATE
' @desc:  Outcome OF T is a TYPE with Value and ErrorCode; PROPAGATE(expr) reads the Value or copies the ErrorCode into the caller's result and returns.
FUNCTION Fetch(BYVAL k AS LONG) AS Outcome OF LONG
  IF k < 0 THEN
    Fetch.ErrorCode = 5
  ELSE
    Fetch.Value = k * 2
  END IF
END FUNCTION
FUNCTION Twice(BYVAL k AS LONG) AS Outcome OF LONG
  Twice.Value = PROPAGATE(Fetch(k)) + 1
END FUNCTION
DIM o AS Outcome OF LONG
o = Twice(4)
PRINT o.Value; o.ErrorCode
o = Twice(-1)
PRINT o.ErrorCode
