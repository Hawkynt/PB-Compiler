' @title: Labelled ITERATE / EXIT
' @desc:  ITERATE FOR i% / EXIT DO outer name the loop they leave; the decompilation uses ordinary labels and GOTOs.
DIM i%, j%
FOR i% = 1 TO 3
  FOR j% = 1 TO 3
    IF j% = 2 THEN ITERATE FOR i%
    PRINT i%; j%
  NEXT
NEXT
outer: DO
  DO
    EXIT DO outer
  LOOP
LOOP
PRINT "done"
