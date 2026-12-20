' @title: Lazy sequences (MAP / FILTER / TAKE / REDUCE)
' @desc:  Each sequence operator becomes an enumerator TYPE with its own MoveNext that pulls from its source on demand; REDUCE is a loop.
FUNCTION Numbers() AS INTEGER
  DIM i AS INTEGER
  FOR i = 1 TO 10
    YIELD i
  NEXT
END FUNCTION
FUNCTION DoubleIt(BYVAL x AS INTEGER) AS INTEGER
  DoubleIt = x * 2
END FUNCTION
FUNCTION IsBig(BYVAL x AS INTEGER) AS INTEGER
  IsBig = x > 6
END FUNCTION
FUNCTION Add(BYVAL acc AS LONG, BYVAL x AS INTEGER) AS LONG
  Add = acc + x
END FUNCTION
DIM x AS INTEGER
FOR EACH x IN TAKE(FILTER(MAP(Numbers(), DoubleIt), IsBig), 3)
  PRINT x;
NEXT
PRINT REDUCE(Numbers(), Add, 0&)
