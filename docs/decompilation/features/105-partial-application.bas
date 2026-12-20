' @title: Partial application + composition (lambdas)
' @desc:  A capturing lambda pre-fills an argument (even a runtime one) or chains two functions; each lowers to a thunk FUNCTION and its captured cell.
DECLARE FUNCTION Add(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
DECLARE FUNCTION Twice(BYVAL x AS LONG) AS LONG
DECLARE FUNCTION Inc2(BYVAL x AS LONG) AS LONG
SUB Demo
  DIM n AS LONG
  n = 5
  DIM add5 AS FUNCTION(LONG) AS LONG
  add5 = FUNCTION(BYVAL x AS LONG) AS LONG => Add(n, x)
  DIM h AS FUNCTION(LONG) AS LONG
  h = FUNCTION(BYVAL x AS LONG) AS LONG => Inc2(Twice(x))
  PRINT add5(10); h(20)
END SUB
Demo
FUNCTION Add(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
  Add = a + b
END FUNCTION
FUNCTION Twice(BYVAL x AS LONG) AS LONG
  Twice = x * 2
END FUNCTION
FUNCTION Inc2(BYVAL x AS LONG) AS LONG
  Inc2 = x + 1
END FUNCTION
