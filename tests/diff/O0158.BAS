' O0158: different direct call arguments, forwarded bounds and a live else arm.
DECLARE FUNCTION Bounded%(BYVAL n%)
DECLARE FUNCTION Forwarded%(BYVAL n%)
DECLARE FUNCTION Vary%(BYVAL n%)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
PRINT #1, Forwarded%(0); Forwarded%(8)
PRINT #1, Bounded%(1); Bounded%(9)
PRINT #1, Vary%(9); Vary%(10)
CLOSE #1
END
FUNCTION Forwarded%(BYVAL n%)
  Forwarded% = Bounded%(n% + 1)
END FUNCTION
FUNCTION Bounded%(BYVAL n%)
  IF n% < 10 THEN
    Bounded% = n% * 2
  ELSE
    Bounded% = -1
  END IF
END FUNCTION
FUNCTION Vary%(BYVAL n%)
  IF n% < 10 THEN
    Vary% = n%
  ELSE
    Vary% = -1
  END IF
END FUNCTION
