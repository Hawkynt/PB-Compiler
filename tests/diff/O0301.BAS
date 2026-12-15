' O0301: the conversions must agree with the PB35 oracle in both compiler modes.
DIM z AS ASCIIZ * 6
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 1 TO 5
  READ n%
  PRINT #1, VAL(STR$(n%))
NEXT i%
FOR i% = 1 TO 4
  READ n%
  PRINT #1, ASC(CHR$(n%))
NEXT i%
PRINT #1, CHR$(ASC("ABC"))
z = "HelloWorld"
z = z
PRINT #1, z; LEN(z)
z = "Hi"
z = z
PRINT #1, z; LEN(z)
z = ""
z = z
PRINT #1, LEN(z)
CLOSE #1
DATA -32768, -1, 0, 1, 32767
DATA 0, 65, 128, 255
END
