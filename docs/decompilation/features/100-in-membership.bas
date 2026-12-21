' @title: IN membership test
' @desc:  x IN lo TO hi lowers to bounds comparisons, x IN {a, b, lo TO hi} to an OR chain of per-element tests.
DIM i AS INTEGER
FOR i = 1 TO 10
  IF i IN {1, 4, 7 TO 9} THEN PRINT i;
NEXT
PRINT
FOR i = 1 TO 10
  IF i IN 3 TO 5 THEN PRINT i;
NEXT
