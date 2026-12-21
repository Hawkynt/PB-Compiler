' PB 3.6 showcase: Declarations and initialization
' @feature DIM with an initializer (type inferred from the value or given with AS), array literals with
'   inclusive ranges and a whole-array spread, a range-only literal, an object initializer and an
'   ENUM.
' @lifting Every initializer becomes a plain DIM followed by assignments: the inferred type is spelled
'   out (100000 needs a LONG), an array literal is sized by its element count and filled element
'   by element, ranges and the spread are expanded, NEW Point { ... } is a field-by-field store,
'   and the ENUM folds to %Color_* equates.

TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
ENUM Color
  Red
  Green = 5
  Blue
END ENUM
DIM total = 100000
DIM ratio AS DOUBLE = 0.25
DIM label AS STRING = "pb36"
DIM primes%() = {2, 3, 5, 7}
DIM mixed%() = {1, 10 TO 12, ..primes%()}
DIM window%() = {99 TO 102}
DIM p = NEW Point { .x = 3, .y = 4 }
DIM shade AS Color = Blue
DIM i AS INTEGER
PRINT total; ratio; label
FOR i = 0 TO UBOUND(mixed%)
  PRINT mixed%(i);
NEXT
PRINT
PRINT window%(0); window%(3); UBOUND(window%)
PRINT p.x; p.y
PRINT Red; Green; shade
