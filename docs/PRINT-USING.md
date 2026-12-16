# PRINT USING — runtime format masks

Scope: REQUIREMENTS M5, S2; issue #594.

## Must

- Evaluate the format string expression once per statement, before its values;
  retain its contents while the values are evaluated, even if they modify the
  original format variable.
- Interpret the same numeric fields and literal runs as a literal format:
  digit positions (`#`), optional fractional digits, embedded grouping commas,
  and literal text. Use the existing numeric renderer and rounding rules.
- Consume values in source order, one per field. Print literal text between
  fields and after the last supplied value up to the next field. If more values
  remain, restart the mask after printing its trailing literal text.
- A mask without any field and with supplied values raises error 5 rather
  than looping indefinitely. No values means print only the initial literal run.
- A runtime numeric field wider than 255 characters or with more than 23
  fractional positions raises error 5 before entering the bounded renderer.
- Preserve console, file and printer output selection and the final separator's
  newline suppression. A string supplied to a numeric field retains the existing
  unpadded-string approximation.

## Should

- Keep the existing compile-time specialization for literal masks when possible.
- Exercise the same observable behaviour with optimization enabled and disabled.

## Could

- Extend this machinery to multi-value runtime USING$ expressions separately.

## Won't (this issue)

- Implement additional S2 mask tokens (floating currency, signs, asterisk fill,
  exponential and string fields), or expand the existing scaled-LONG renderer's
  numeric range. These remain separate compatibility work.

## Acceptance

Given a variable containing `##.##`, when printing 3.14159 using that variable,
then the output is a leading space followed by 3.14 and a newline.
Given a runtime mask with two fields, when printing two values, then each
is independently aligned and intervening literal text is preserved.
Given more values than fields, when printing them, then the mask repeats.
Given a final semicolon, when printing to any supported destination, then no
newline is appended.

Reference behaviour: Turbo Basic Owner's Handbook, PRINT USING (string constant
or variable); [FreeBASIC PRINT USING manual](https://www.freebasic.net/wiki/KeyPgPrintusing)
(format cycling). Only documented behaviour is used; no external implementation
code is incorporated. Genuine PB 3.5 oracle verification remains required.
