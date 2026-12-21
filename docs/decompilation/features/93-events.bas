' @title: Events (EVENT with += / -=, raised by a call)
' @desc:  EVENT lowers to a DWORD handler array + count; += appends, -= compacts, and calling the event (OnClick(42)) loops CALL DWORD over the handlers.
TYPE ClickProc AS SUB(BYVAL x AS LONG)
DECLARE SUB Log1(BYVAL x AS LONG)
EVENT OnClick AS ClickProc
OnClick += CODEPTR32(Log1)
OnClick += CODEPTR32(Log1)
OnClick(42)
OnClick -= CODEPTR32(Log1)
OnClick(7)
SUB Log1(BYVAL x AS LONG)
  PRINT x
END SUB
