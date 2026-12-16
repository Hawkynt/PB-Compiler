# Legacy event trapping (S4)

## Requirements

- Must: an executed ON event GOSUB registers a handler; registration alone does not arm it.
- Must: ON enables delivery, OFF discards outstanding events, STOP suspends delivery while remembering an occurrence.
- Must: dispatch at statement boundaries, including empty loop iterations, using the ordinary GOSUB/RETURN stack. A handler cannot recursively trap its own event. Explicit OFF inside a handler persists after RETURN.
- Must: support TIMER, KEY, COM and the remaining accepted event kinds where the target provides the corresponding event source. Do not silently claim unavailable hardware works.
- Should: programs without traps incur no polling overhead.
- Should: preserve the same observable dispatch with optimization enabled. Until optimizer-safe event continuations are proven, use the existing conservative trap-control-flow barrier only for bodies containing supported registrations.
- Could: honor dialect-specific polling granularity and hardware event priorities.
- Won't: asynchronously run BASIC statements inside a hardware interrupt.

## Timer slice

One timer registration per executable body: evaluate the interval when ON TIMER(n) GOSUB executes, in seconds; positive values up to and including one day (86400 seconds) are supported. TIMER ON starts timing if previously off; TIMER STOP continues checking elapsed time without invoking the handler; the first elapsed interval sets a pending flag that survives clock wrap. TIMER ON after STOP delivers a pending event at the next boundary. OFF clears the pending flag and discards elapsed time. Re-registering replaces the interval and label, clears the pending flag and restarts the interval. Use the existing runtime clock and accumulate elapsed differences between successive observations, accounting for midnight wrap. This allows a full-day interval even when the time-of-day clock returns to its starting value. Accumulation saturates at the interval while an occurrence is pending. Re-registration, restarting from OFF and dispatch reset the accumulator. Time between observations must be less than one day; a complete unobserved day cannot be inferred from time-of-day samples alone. Multiple elapsed intervals coalesce into one delivery. Delivery restarts timing, and RETURN resumes the interrupted control flow; nested ordinary GOSUBs must not release the trap early.

Given an enabled timer and a loop, when the interval expires, then the handler runs and the loop resumes.
Given a stopped timer and an empty loop, when an interval elapses, then no handler runs until ON.
Given an off timer, when time passes, then the elapsed event is not delivered on the next ON.
Given a handler that turns its timer off, when it returns, then no subsequent timer trap occurs.
Given a stopped timer with a pending occurrence, when it is turned OFF and then ON, then the old occurrence is discarded.
Given a timer registered for 86400 seconds, when successive clock samples cover a full day across midnight, then the handler runs once, not early and not never.
Given the same full-day interval while STOP, then the occurrence remains pending until ON.
Given an interval above 86400 or at/below zero, then registration raises error 5.

Behavioral references: [Microsoft PDS ON TIMER](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ontimerrr.html) and [QuickBASIC ON TIMER](https://qbasic.net/en/qb-manual/Statement/ON%20TIMER.htm), which document the inclusive 86400-second upper bound. The existing fractional-second behavior is retained pending exact dialect-specific coercion verification.

## Keyboard slice (DOS BIOS)

Predefined key numbers 1–10 map to F1–F10 and 11–14 to up, left, right and down.
Registration and control evaluate their numeric index once; KEY(0) ON/OFF/STOP controls all
predefined keys. Each key has independent mode, handler, pending flag and active GOSUB depth.
Only a registered key that is ON or STOP is removed from the BIOS queue. An unmatched or
disabled key stays available to normal input. A stopped key is consumed and remembered;
an explicit OFF clears that pending occurrence. A handler cannot reenter itself, but may
trap another key, with the original GOSUB depth restored correctly.

Given a registered and enabled F1, when the BIOS presents F1, then its handler runs once and
the keystroke is not visible to INKEY$.
Given a stopped F1, when it arrives, then it is consumed and latched without invoking the
handler until ON.
Given a registered but disabled F1, when it arrives, then it remains available to INKEY$.

The legacy BIOS queue only exposes its head: unrelated queued keys must be read by the
program before a following trap can be seen. Custom scan-code and modifier assignments and non-BIOS target acquisition remain
outside this slice. Unsupported
indexed forms must not be silently mapped to a different key. Bare KEY ON/OFF still controls
the function-key display, not trapping.

Sources: [Microsoft PDS KEY statements](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ketvr.html),
[ON KEY details](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_onkeyr.html), and
[BIOS check for keystroke](https://fd.lod.bz/rbil/interrup/bios/1601.html).
These are behavioral and hardware-interface references only.

### Enhanced predefined keys

QuickBASIC 4.5, QBasic and PDS 7.x additionally preassign KEY(30) to F11 and
KEY(31) to F12. These two numbers occupy independent event-state slots, including
when controlled via KEY(0). Numbers 15–29 are not aliases for those slots.
For these dialects on an enhanced-keyboard BIOS, acquisition uses INT 16h
AH=11h to peek and AH=10h to consume; unmodified F11 and F12 produce 8500h
and 8600h. Predefined function-key traps also recognize the BIOS words for
Shift, Ctrl and Alt variants of the same function key. The dedicated cursor
keys (E0h low byte) are distinct from numeric-keypad direction keys and are
not predefined traps. They require a user-defined mapping, which is not yet
implemented. Unmatched and disabled keys are not explicitly consumed by the
trap dispatcher.
Legacy BIOS availability and ordinary INKEY$ handling of enhanced keys remain
outside this slice. Earlier dialects retain the existing 1–14 mapping.

Given enabled KEY(30) and KEY(31) traps, when F11 and F12 arrive, then each
invokes its own handler. Given a stopped F12 trap, when KEY(0) ON executes,
then the pending F12 event is delivered. Given KEY(15), then it is not
accepted as an alternative number for F11. Given a predefined function-key
trap, when a shifted variant arrives, then the same handler runs. Given a
predefined numeric-keypad arrow trap, then a dedicated cursor arrow does not
invoke that handler.

Sources: [Microsoft PDS KEY statements](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ketvr.html),
[QuickBASIC 4.5 language reference](https://pcjs.jdmulloy.com/documents/books/mspl13/basic/qblang/),
[QuickBASIC 4.5 Programming in BASIC, section 6.2.6.2](https://www.pcjs.org/documents/books/mspl13/basic/qbprog/),
[BIOS scan-code table](https://www.nox-rhea.org/back2root/ibm-pc-ms-dos/hardware/informations/keyboard-scan-code),
[BIOS enhanced keyboard peek](https://fd.lod.bz/rbil/interrup/bios/1611.html)
and [read](https://fd.lod.bz/rbil/interrup/bios/1610.html).
Only documented behavior and interface constants are used.

## Serial slice (DOS BIOS)

COM(1) and COM(2) each maintain independent handler, control and pending state.
The BIOS serial status call reports whether a byte is ready, without removing it.
Poll registered ports while ON or STOP; a transition from not ready to ready latches
one event. A port reporting timeout is not ready. Continued readiness is one occurrence,
not a new GOSUB at every boundary. An OFF statement discards pending delivery.
A handler can read the byte through the existing DOS/BIOS interface.

Given an enabled COM2 trap and ready status from COM2, when a boundary is reached,
then COM2's handler runs and COM1's does not.
Given repeated ready status with no intervening not-ready status, then only one
occurrence is delivered.
Given COM1 STOP and a receive-ready occurrence, then delivery is deferred until ON.

This is a receive-ready transition source, not a buffered asynchronous serial driver:
arrivals between polls, multiple characters in a continuously nonempty receive buffer,
configured OPEN COM and non-BIOS serial backends require further work.

References: [Microsoft PDS ON COM](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_oncomr.html)
and [BIOS serial port status](https://fd.lod.bz/rbil/interrup/io_serial/1403.html).

## Polling directives and user events

`$EVENT OFF` suppresses compiler-generated polling at subsequent source statement
and loop-header boundaries; `$EVENT ON` restores it. Neither directive changes any
registered handler's mode. The directive is compile-time, not a branch-dependent
runtime command. The first subsequent enabled boundary can deliver a timer whose
interval elapsed inside the excluded region. These rules follow the Turbo BASIC
owner's handbook's event-code generation model. Microsoft BASIC PDS 7.0/7.1
uses the equivalent `EVENT ON` and `EVENT OFF` statement spelling, without the dollar
prefix. It lowers to the same lexical polling policy; the PB36 event declaration
syntax is unchanged. See [Microsoft BASIC PDS EVENT statements](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_evntonr.html).

`ON UEVENT GOSUB label` registers a single user event; `UEVENT ON/OFF/STOP` controls it.
Microsoft's [KB Q33488](https://jeffpar.github.io/kbarchive/kb/033/Q33488/)
identifies both spellings as additions in QuickBASIC 4.00b. The compiler's
existing qb40 dialect does not distinguish 4.00 patch releases and accepts the
4.00b form. QB 1–3, BASICA and GW-BASIC reject these event statements.
The [original QBasic help](https://scruss.com/qbasic_hlp/T0019.html) explicitly
excludes UEVENT despite its later release date; QBasic rejects both forms.
QB 4.5 and PDS 7.x accept them. The Borland-family minimum is unchanged pending
a vintage-compiler oracle. This gate concerns the event syntax, not the name
of a user-defined procedure.

Given either UEVENT control or ON UEVENT registration in a Microsoft dialect
without the feature, then parsing rejects it with a dialect diagnostic rather
than silently accepting an unsupported event. Given qb40, qb45, pds70 or
pds71, then both spellings bind. No historical implementation code is reused.
The DOS runtime exposes an assembly-callable `SetUevent` near entry point that signals
a coalescing flag. The flag is in the code segment so an interrupt routine need not
have the BASIC data segment loaded. Polling exchanges the flag with zero in one
instruction, and never invokes BASIC code from the signal routine. OFF discards
signals observed while off; STOP retains one occurrence for subsequent delivery.
An explicit UEVENT ON/STOP first observes and classifies any outstanding signal
using the previous mode, even within an excluded polling region. Otherwise a
signal raised while disabled could be retroactively delivered after ON.
The near CALL export and the documented `DECLARE SUB SetUevent()` / `CALL SetUevent`
form share the same signal routine. Only an external, parameterless SUB declaration
without an alias is treated as this runtime entry; a source-defined SUB of that name
retains its own meaning. The historical far-call assembly ABI remains open.
See the [QuickBASIC SetUEvent reference](https://qbasic.net/en/qb-manual/Routine/SetUEvent.htm)
and the documented PowerBASIC example in Computer Craft, September 1994, pp. 74–78
([article transcription](https://manuals.plus/m/b9e48400287e1430244f8a88db8067cdf92ff4bc51c6dbe2fa51d96aa17e67e8)).

Given an armed timer and a region compiled with $EVENT OFF, when clock reads advance
past its interval, then its handler is not called until the $EVENT ON region.
Given an enabled user event, when SetUevent is called, then the next boundary invokes
its handler and returns to the interrupted statement.
Given a stopped user event, when signaled, then its handler waits until UEVENT ON.
Given a declared parameterless SetUevent SUB, when invoked from BASIC, then the
same registered handler runs at the next enabled polling boundary.
Given a source-defined SUB named SetUevent, then calling it executes its own body.
Given a disabled user event inside $EVENT OFF, when signaled and subsequently enabled,
then resuming polling does not deliver the old signal.
Given a stopped user event inside $EVENT OFF, when signaled and subsequently enabled,
then resuming polling delivers that occurrence once.
Given PDS EVENT OFF/ON around a timer-expiring loop, then polling resumes at the
first statement following EVENT ON.

Behavioral references: [Turbo BASIC Owner's Handbook](https://www.yumpu.com/en/document/view/4173792/borland-turbo-basic-owners-handbook-1987),
[QuickBASIC SetUEvent](https://qbasic.net/en/qb-manual/Routine/SetUEvent.htm),
and [QuickBASIC ON UEVENT](https://qbasic.net/en/qb-manual/Statement/ON%20UEVENT.htm).
No implementation code reused.

## Light pen and joystick slice (DOS BIOS)

PEN is a singleton registration without an index. STRIG indices 0, 2, 4 and 6
refer to A1, B1, A2 and B2 respectively; other indices raise error 5.
Each registered button has independent mode, pending flag and active depth.
Bare STRIG ON/OFF is a separate legacy global joystick command, not an indexed
trap control. BIOS INT 10h/AH=04h reports a light-pen trigger in AH=1.
BIOS INT 15h/AH=84h/DX=0 reports active-low joystick buttons in AL bits
4 (A1), 6 (B1), 5 (A2), 7 (B2); a carry-set response supplies no buttons.
Poll only while a trap is registered and watching. Sample all joystick switches
together; latch a transition to pressed, not every poll of a held button.
STOP retains a sampled occurrence; OFF clears pending and observation state.
A press and release between polls can be missed; physical hardware and BIOS
support vary. This does not implement the PEN or STRIG query functions.

Given a stopped PEN trap, when the BIOS reports a trigger, then enabling the
trap delivers it once.
Given STRIG(2) and STRIG(4) registrations, when only B1 is pressed, then only
STRIG(2) fires; a held button does not immediately retrigger.
Given an invalid odd STRIG index, when registered, then error 5 is raised.

References: [ON PEN](https://qbasic.net/en/qb-manual/Statement/ON%20PEN.htm),
[ON STRIG](https://qbasic.net/en/qb-manual/Statement/ON%20STRIG.htm),
[BIOS joystick switches](https://delorie.com/djgpp/doc/rbinter/id/22/15.html),
[PC game port](https://www.epanorama.net/documents/joystick/pc_joystick.html).
Only public behavior and interface constants are used.

## Microsoft-family automatic trap rearming

Microsoft-family event delivery implicitly stops the delivered trap until its
own GOSUB returns. Other events remain eligible for delivery. An occurrence
while the handler is active is remembered, but cannot recursively enter the
same handler. Returning from an ordinary nested GOSUB must not rearm the trap.
The event's RETURN (including RETURN to a label) restores ON if the trap is
still STOP; an explicit OFF or cancellation remains effective. This also applies
when unwinding abandoned poll-only module activations. Borland-family behavior
is unchanged pending an independent historical oracle.

Given a Microsoft-family key or timer handler that explicitly executes STOP,
when its own RETURN runs, then a later occurrence can invoke the handler again.
Given a handler that turns its event OFF, then RETURN does not rearm it.

Behavioral references: [Microsoft PDS KEY statements](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ketvr.html)
and [QuickBASIC TIMER statements](https://qbasic.net/en/qb-manual/Statements/TIMER.htm).
No implementation code reused.

## Microsoft-family handler cancellation

A numeric target of zero in an ON event GOSUB statement cancels the existing
registration in Microsoft-family dialects (including a matching $COMPAT mode).
It is not a label reference. The event index is still evaluated and checked;
the target, pending flag and enable state are cleared, but an active handler's
return depth is retained until its RETURN. ON alone cannot revive the old
handler; it must be registered again. The Borland-family interpretation of
numeric target zero is unchanged pending genuine-compiler evidence.

Given a stopped timer with a pending event, when ON TIMER(1) GOSUB 0 executes
and TIMER ON follows, then the cancelled handler does not run.
Given two registered keyboard traps, when ON KEY(1) GOSUB 0 cancels the first,
then its key remains visible to INKEY$ and the second trap remains armed.

References: [PDS ON TIMER](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ontimerrr.html)
and [PDS ON KEY](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_onkeyr.html).
For PLAY, the [PDS ON PLAY reference](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_onplayr.html)
requires a downward threshold crossing in a real background queue; an empty
unimplemented queue must never manufacture a trap.

## Module-level delivery in procedures

A module containing supported registrations and separately compiled procedures
uses a private callable dispatcher entry. The normal module body and the poll-only
entry share source globals and event registration, pending, observation and busy
state, but each activation has its own compiler temporaries and GOSUB return stack.
At enabled statement and loop boundaries in a procedure, the dispatcher checks
module registrations and executes a handler in the module's scope. A plain RETURN
continues the interrupted procedure at the original boundary. An active module
handler cannot reenter itself even if it calls a procedure; another event can still
be dispatched. Module registrations have priority over body-local registrations.
A procedure without a local registration for an event kind may control the module
registration with ON/OFF/STOP. Its own registrations remain body-local in the Borland family. In the
Microsoft family, an ON event GOSUB in a SUB or FUNCTION instead names a
module-level label in the same source module. A procedure-local label is
not a valid target for that statement; ordinary GOSUB remains local.

All supported Microsoft-family registrations contribute their labels to the
module dispatcher's target catalogue, including registrations occurring
only in procedures. Their index or interval expressions are still evaluated
exactly once in the registering procedure, with its own local variables.
Registration and ON/OFF/STOP update the same module event cells regardless
of which procedure executes them. They survive the registering procedure's
return; they do not depend on that procedure's stack frame.

Given a procedure with ON TIMER(n) GOSUB Tick and a module label Tick, when
the procedure registers and arms the timer and returns, then a later module
poll can invoke Tick. Given ON KEY in a procedure, when its local index
selects a key, then delivery during that procedure enters the module handler
and RETURN resumes the procedure. Given a local-only label in a procedure,
then Microsoft-family binding rejects it as an event target.
Given two procedures replacing or cancelling the same event, then they
operate on the same registration.

Reference: [Microsoft QuickBASIC knowledge base article 45850](https://www.betaarchive.com/wiki/index.php/Microsoft_KB_Archive/45850)
and [QuickBASIC 4.5 Programming in BASIC, section 6.3](https://www.pcjs.org/documents/books/mspl13/basic/qbprog/).
Behavioral references only.
No dispatcher is generated for a program without module registrations.

Given an armed module timer and a procedure executing an empty loop, when the
timer expires, then the module handler runs before the procedure's final PRINT.
Given a module UEVENT handler and a procedure that signals it, when delivery
occurs, then the handler updates the same module variables and RETURN preserves
the procedure's local variables and ordinary GOSUB stack.
Given a procedure with no local TIMER registration, when it executes TIMER OFF,
then the module timer is disarmed.

A cross-procedure event's explicit RETURN label is a nonlocal control transfer.
On DOS, the initial module activation captures its stack and frame pointers before
running source statements, and a poll-only event RETURN label restores those pointers
and branches to the target in that activation. The event unwind cells are independent
of EXIT FAR and ON ERROR. The ordinary main GOSUB stack and loop state survive.
Busy flags belonging to abandoned poll-only activations are released; a handler
already active in the original module activation is not released. As with EXIT FAR,
intervening procedure frames are abandoned rather than running their cleanup code.
A plain RETURN does not unwind. Programs without separately compiled procedures
retain the existing body-local implementation.

Given a procedure that triggers a module event whose handler executes RETURN Done,
then code after the interrupted procedure call is bypassed and Done executes in
the original module activation.
Given a module GOSUB that calls the interrupted procedure, when the event returns
to a module label containing an ordinary RETURN, then the original GOSUB resumes.
Given another event after the nonlocal return, then the abandoned handler does
not remain permanently busy.
The Microsoft-family behavior is documented in [PDS ON TIMER](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ontimerrr.html)
and [QuickBASIC ON TIMER](https://qbasic.net/en/qb-manual/Statement/ON%20TIMER.htm).
Exact PowerBASIC behavior and non-DOS unwind support remain unverified.

## Shared polling graph

Each body with local event registrations emits one acquisition and dispatch graph,
regardless of the number of enabled statement or loop boundaries. Each boundary
records its continuation in an activation-local slot indexed by current GOSUB
depth. An event handler's nested polls use a deeper slot, so a plain RETURN
restores the original poll continuation without consuming an additional BASIC
GOSUB level. A RETURN to an explicit label abandons the corresponding poll
continuation; the next poll at that depth replaces it. The extra slot at depth
64 allows polling at the maximum supported GOSUB depth, while actual handler
dispatch still enforces the existing stack limit. No polling graph or
continuation storage is emitted for a body without local registrations.

Given multiple statement and loop boundaries with a KEY registration, the
lowered body contains exactly one BIOS key acquisition call. Given nested
GOSUBs and event handlers, the interrupted statement still resumes normally.

### Values across polling boundaries

Runtime FOR STEP values and SELECT CASE subjects are evaluated once, as in an
ordinary body. In a body with local event registrations these values live in
frame slots, not SSA temporaries that would fail to dominate every shared
poll continuation. Each loop test and increment reloads the captured step;
each case test and string-subject release reloads the captured subject.
Trap-free bodies keep their existing SSA lowering.

Given a runtime STEP, when an event changes the source variable, the active
loop retains the step captured at entry. Given a string SELECT with a poll
inside the matching arm, the subject is still released exactly once.

## Remaining scope

Non-DOS RETURN-to-label unwinding, abandoned procedure resource cleanup, Borland-family procedure-owned registration lifetimes and exact PB35 interval limits and dialect-specific $EVENT variants, custom keyboard mapping and non-BIOS acquisition, full buffered serial I/O, PLAY acquisition and dispatch, PEN/STRIG query functions and physical-device validation, and historical UEVENT far-call linkage remain open. S4 remains open until these requirements are met.

## Sources

Behavioral references (no implementation code reused): Microsoft BASIC PDS 7.x [ON TIMER help](https://dos-help.soulsphere.org/bas7advr.hlp/x_dot_ontimerrr.html), QuickBASIC [event trapping](https://qbasic.com/documentation/ON-COM%28n%29.html), and the repository's existing GOSUB and clock implementation. These describe the shared BASIC-family behavior; differences from genuine PowerBASIC require oracle validation.
