# Legacy event trapping (S4)

## Requirements

- Must: an executed ON event GOSUB registers a handler; registration alone does not arm it.
- Must: ON enables delivery, OFF discards outstanding events, STOP suspends delivery while remembering an occurrence.
- Must: dispatch at statement boundaries, including empty loop iterations, using the ordinary GOSUB/RETURN stack. A handler cannot recursively trap its own event. Explicit OFF inside a handler persists after RETURN.
- Must: support TIMER, KEY, COM and the remaining accepted event kinds where the target provides the corresponding event source. Do not silently claim unavailable hardware works.
- Should: programs without traps incur no polling overhead.
- Could: honor dialect-specific polling granularity and hardware event priorities.
- Won't: asynchronously run BASIC statements inside a hardware interrupt.

## Timer slice

One timer registration per executable body: evaluate the interval when ON TIMER(n) GOSUB executes, in seconds; positive values less than one day are supported. TIMER ON starts timing if previously off; TIMER STOP continues checking elapsed time without invoking the handler; the first elapsed interval sets a pending flag that survives clock wrap. TIMER ON after STOP delivers a pending event at the next boundary. OFF clears the pending flag and discards elapsed time. Re-registering replaces the interval and label, clears the pending flag and restarts the interval. Use the existing runtime clock, accounting for a midnight wrap. Multiple elapsed intervals coalesce into one delivery. Delivery restarts timing, and RETURN resumes the interrupted control flow; nested ordinary GOSUBs must not release the trap early.

Given an enabled timer and a loop, when the interval expires, then the handler runs and the loop resumes.
Given a stopped timer and an empty loop, when an interval elapses, then no handler runs until ON.
Given an off timer, when time passes, then the elapsed event is not delivered on the next ON.
Given a handler that turns its timer off, when it returns, then no subsequent timer trap occurs.
Given a stopped timer with a pending occurrence, when it is turned OFF and then ON, then the old occurrence is discarded.

## Remaining scope

Global delivery across procedure boundaries, exact PB35 interval limits and $EVENT behavior, keyboard mapping and consumption, serial availability, PLAY/PEN/STRIG/UEVENT acquisition and dispatch are not covered by the timer slice. S4 remains open until these requirements are met.

## Sources

Behavioral references (no implementation code reused): Microsoft BASIC PDS 7.x [ON TIMER help](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ontimerrr.html), QuickBASIC [event trapping](https://qbasic.com/documentation/ON-COM%28n%29.html), and the repository's existing GOSUB and clock implementation. These describe the shared BASIC-family behavior; differences from genuine PowerBASIC require oracle validation.
