' PB 3.6 showcase: Structured exception handling
' @feature TRY / CATCH / FINALLY with numbered, WHEN-guarded and catch-all clauses, an unmatched error
'   passed to the outer TRY, DEFER (last in, first out), and a WITH ARENA scratch array.
' @lifting Each TRY becomes ON ERROR GOTO a label that saves ERR and leaves with RESUME, so the CATCH
'   and FINALLY code runs as ordinary code and can raise the error again for the outer handler.
'   The CATCH clauses become an IF chain over the saved code; a WHEN guard runs only once its
'   number matched. Each DEFER becomes a nested TRY with only a FINALLY, which is why the later
'   DEFER prints first. The arena array becomes a REDIM-ed array released by ERASE on every
'   exit.

SUB Risky(BYVAL code AS INTEGER)
  PRINT "  risky"; code
  IF code > 0 THEN ERROR code
  PRINT "  no fault"
END SUB
SUB Classify(BYVAL code AS INTEGER)
  TRY
    DEFER PRINT "  deferred cleanup for"; code
    DEFER PRINT "  (runs first: DEFERs unwind last-in-first-out)"
    Risky code
  CATCH 11
    PRINT "  division fault"
  CATCH 61 WHEN code > 60
    PRINT "  disk full"
  CATCH WHEN ERR > 50
    PRINT "  big fault"; ERR
  CATCH
    PRINT "  other fault"; ERR
  FINALLY
    PRINT "  finally"
  END TRY
END SUB
FUNCTION SumSquares(BYVAL n AS INTEGER) AS LONG
  DIM total AS LONG
  DIM i AS INTEGER
  WITH ARENA
    DIM ARENA sq(1 TO n) AS LONG
    FOR i = 1 TO n
      sq(i) = CLNG(i) * i
    NEXT
    FOR i = 1 TO n
      total = total + sq(i)
    NEXT
  END ARENA
  SumSquares = total
END FUNCTION

PRINT "case 0": Classify 0
PRINT "case 11": Classify 11
PRINT "case 61": Classify 61
PRINT "case 62": Classify 62
PRINT "case 5": Classify 5
DIM x AS INTEGER
TRY
  TRY
    x = 1 \ 0
  CATCH 5
    PRINT "not reached"
  FINALLY
    PRINT "inner finally"
  END TRY
CATCH
  PRINT "outer caught"; ERR
END TRY
PRINT SumSquares(10)
