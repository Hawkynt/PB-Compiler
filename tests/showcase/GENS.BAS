' PB 3.6 showcase: Generators and sequence adapters
' @feature Generators with YIELD inside FOR, DO and SELECT CASE, inside a FOR EACH over another
'   generator and inside TRY / CATCH, the generator as an object (MoveNext, Current, Reset), and
'   MAP, FILTER, TAKE and REDUCE.
' @lifting Every generator becomes an enumerator TYPE plus a MoveNext FUNCTION: a SELECT CASE on the
'   saved state jumps back to the label after the last YIELD, and the locals live in the TYPE. A
'   TRY around a YIELD becomes ON ERROR GOTO, released before every suspension. MAP, FILTER and
'   TAKE become enumerator TYPEs that wrap their source, and REDUCE becomes a loop over a fresh
'   enumerator.

FUNCTION Squares(BYVAL n AS INTEGER) AS LONG
  DIM i AS INTEGER
  FOR i = 1 TO n
    YIELD i * i
  NEXT
END FUNCTION
FUNCTION Evens(BYVAL limit AS INTEGER) AS LONG
  DIM k AS INTEGER, m AS INTEGER
  k = 0
  DO WHILE k <= limit
    m = k MOD 2
    SELECT CASE m
      CASE 0
        YIELD k
    END SELECT
    k = k + 1
  LOOP
END FUNCTION
FUNCTION Pairs() AS LONG
  DIM v AS LONG
  FOR EACH v IN Squares(3)
    YIELD v
    YIELD -v
  NEXT
END FUNCTION
FUNCTION Guarded(BYVAL n AS INTEGER) AS LONG
  DIM i AS INTEGER
  FOR i = 1 TO n
    TRY
      YIELD 100 \ (2 - i)
    CATCH
      YIELD -ERR
    END TRY
  NEXT
END FUNCTION
FUNCTION AddTen(BYVAL v AS LONG) AS LONG
  AddTen = v + 10
END FUNCTION
FUNCTION IsOdd(BYVAL v AS LONG) AS LONG
  IsOdd = (v MOD 2) <> 0
END FUNCTION
FUNCTION Sum(BYVAL acc AS LONG, BYVAL v AS LONG) AS LONG
  Sum = acc + v
END FUNCTION

DIM v AS LONG
FOR EACH v IN Squares(4)
  PRINT v;
NEXT
PRINT
DIM e AS Evens
e = Evens(6)
DO WHILE e.MoveNext
  PRINT e.Current;
LOOP
e.Reset
IF e.MoveNext THEN PRINT " again:"; e.Current
FOR EACH v IN Pairs()
  PRINT v;
NEXT
PRINT
FOR EACH v IN Guarded(3)
  PRINT v;
NEXT
PRINT
FOR EACH v IN TAKE(FILTER(MAP(Squares(10), AddTen), IsOdd), 3)
  PRINT v;
NEXT
PRINT
PRINT REDUCE(Squares(4), Sum, 0)
