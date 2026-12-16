' O0368: the last selector arm terminates early. Keep every other case and the
' default observable before entering that arm; the oracle must see the same bytes.
$OPTIMIZE SPEED
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 0 TO 5
  SELECT CASE i%
  CASE 1
    PRINT #1, "one"
  CASE 2
    PRINT #1, "two"
  CASE 3
    PRINT #1, "three"
  CASE 4
    PRINT #1, "four"
  CASE 5
    PRINT #1, "cold"
    CLOSE #1
    END
  CASE ELSE
    PRINT #1, "default"
  END SELECT
  PRINT #1, "continue"
NEXT i%
PRINT #1, "unreached"
CLOSE #1
END
