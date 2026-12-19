' PB 3.6 showcase: Memory and control flow
' @feature WITH blocks, FOR EACH over an array and over a range, labeled ITERATE and EXIT for FOR and
'   DO loops, and XMS and EMS arrays.
' @lifting WITH expands each .member to the full name, and FOR EACH becomes a counted FOR loop. A
'   labeled ITERATE or EXIT becomes a GOTO to a label at the end or after the end of the target
'   loop. The XMS and EMS arrays remain ordinary arrays, which PB 3.5 keeps in conventional
'   memory - the output is the same, only the storage differs.

TYPE Point
  x AS INTEGER
  y AS INTEGER
END TYPE
DIM p AS Point
WITH p
  .x = 3
  .y = .x * 2
END WITH
PRINT p.x; p.y
DIM a%() = {5, 6, 7}
DIM v AS INTEGER
FOR EACH v IN a%()
  PRINT v;
NEXT
FOR EACH v IN [10 TO 13]
  PRINT v;
NEXT
PRINT
DIM i AS INTEGER, j AS INTEGER
FOR i = 1 TO 3
  FOR j = 1 TO 3
    IF j = 2 THEN ITERATE FOR i
    IF i = 3 THEN EXIT FOR i
    PRINT i * 10 + j;
  NEXT
NEXT
PRINT
i = 0
outer: DO
  i = i + 1
  j = 0
  DO
    j = j + 1
    IF j > i THEN ITERATE DO outer
    IF i * j > 6 THEN EXIT DO outer
    PRINT i; j; "|";
  LOOP
LOOP
PRINT
DIM XMS big(1 TO 1000) AS LONG
DIM EMS paged(1 TO 1000) AS LONG
big(1000) = 123456: paged(500) = 654321
PRINT big(1000); paged(500); big(1)
