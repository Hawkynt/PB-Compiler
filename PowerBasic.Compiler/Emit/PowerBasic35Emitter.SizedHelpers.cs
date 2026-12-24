using System.Text;

namespace PowerBasic.Compiler.Emit;

/// <summary>
/// The pb35 source of the helpers a lifted program needs for the pb36 integer types pb35 does not
/// have: INT8 (kept as the bit pattern in a BYTE), QWORD (kept as the bit pattern in a QUAD) and
/// INT128..UINT512 (a UNION of 16-bit words, low word first, as the native code keeps them). Each
/// helper is written once, after the program's own procedures, and only when the program uses it.
/// <para>
/// The helpers compute with WORD, LONG and DOUBLE values only: every intermediate stays exact
/// (below 2^32 in a DOUBLE), and no QUAD lives across a loop, which the 8086 back end cannot keep yet.
/// A QUAD enters or leaves only through the UNION's <c>q</c> view, in straight-line code, and crosses
/// into a helper BYREF (the 8086 back end cannot pass a QUAD BYVAL yet); a call site hands over a
/// QUAD or QWORD value as it is and any other integer through CQUD, so the types always match.
/// </para>
/// </summary>
public sealed partial class PowerBasic35Emitter {

  /// <summary>One helper: its kind and the width(s) in bits it is written for.</summary>
  private readonly record struct SizedHelper(string Kind, int Bits = 0, int Bits2 = 0);

  private readonly List<SizedHelper> _helperOrder = [];
  private readonly HashSet<SizedHelper> _helperSet = [];

  /// <summary>The wide storage TYPE (a UNION) for a width in bits.</summary>
  private static string WideTypeName(int bits) => $"pbW{bits}";

  /// <summary>Records that the program needs a helper, and returns its pb35 name.</summary>
  private string Need(string kind, int bits = 0, int bits2 = 0) {
    var helper = new SizedHelper(kind, bits, bits2);
    if (this._helperSet.Add(helper))
      this._helperOrder.Add(helper);
    return HelperName(helper);
  }

  private static string HelperName(SizedHelper h) => h.Kind switch {
    "S8" => "pbS8",
    "U8" => "pbU8",
    "X" => $"pbWX{h.Bits}_{h.Bits2}",
    "U64C" or "U64Q" or "U64R" or "U64S" or "U64F" or "U64Sh" or "U64Rot" or "U64M" or "I64S" => "pb" + h.Kind,
    _ when h.Kind.StartsWith("U64N", StringComparison.Ordinal) => "pbU64" + h.Kind[4..],
    _ => $"pbW{h.Kind}{h.Bits}",
  };

  /// <summary>
  /// Appends the helpers the program used (and the ones they call), and puts the wide storage TYPEs
  /// in front of the program. Nothing at all is written for a program without sized integers.
  /// </summary>
  private void WriteSizedHelpers() {
    if (this._helperOrder.Count == 0 && this._model.Dialect != Syntax.Dialect.Pb36)
      return;
    var body = new StringBuilder();
    for (var i = 0; i < this._helperOrder.Count; i++)   // a helper may Need() more while it is written
      body.Append('\n').Append(this.HelperText(this._helperOrder[i]));
    this._sb.Append(body);
    var widths = new SortedSet<int>();
    var used = System.Text.RegularExpressions.Regex.Matches(this._sb.ToString(), @"\bpbW(64|128|256|512)\b");
    foreach (System.Text.RegularExpressions.Match m in used)
      widths.Add(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    if (widths.Count == 0)
      return;
    var types = new StringBuilder();
    foreach (var bits in widths) {
      types.Append($"UNION {WideTypeName(bits)}\n");
      types.Append($"  w({bits / 16 - 1}) AS WORD\n");
      types.Append("  q AS QUAD\n  l AS LONG\n  d AS DWORD\n  i AS INTEGER\n  b AS BYTE\n");
      types.Append("END UNION\n");
    }
    if (this._sb.Length == 0 || this._sb[0] != '\n')   // one blank line between the TYPEs and the program
      types.Append('\n');
    this._sb.Insert(0, types.ToString());
  }

  private string HelperText(SizedHelper h) {
    var n = h.Bits / 16;           // words
    var top = n - 1;
    var t = WideTypeName(h.Bits);
    var name = HelperName(h);
    if (this.BitHelperText(h) is { } bitHelper)
      return bitHelper;
    switch (h.Kind) {
      case "S8":
        return """
          FUNCTION pbS8(BYVAL v AS BYTE) AS INTEGER
            IF v > 127 THEN
              pbS8 = v - 256
            ELSE
              pbS8 = v
            END IF
          END FUNCTION

          """;
      case "U8":
        return """
          FUNCTION pbU8(BYVAL v AS LONG) AS BYTE
            pbU8 = v AND 255
          END FUNCTION

          """;
      case "U64C":
        this.Need("C", 64);
        return """
          FUNCTION pbU64C(BYREF a AS QUAD, BYREF b AS QUAD) AS INTEGER
            LOCAL x AS pbW64, y AS pbW64
            x.q = a
            y.q = b
            pbU64C = pbWC64(x, y, 0)
          END FUNCTION

          """;
      case "U64Q" or "U64R": {
        this.Need("DM", 64);
        var part = h.Kind == "U64Q" ? "q" : "r";
        return $$"""
          FUNCTION {{name}}(BYREF a AS QUAD, BYREF b AS QUAD) AS QUAD
            LOCAL x AS pbW64, y AS pbW64, q AS pbW64, r AS pbW64
            x.q = a
            y.q = b
            CALL pbWDM64(q, r, x, y, 0)
            {{name}} = {{part}}.q
          END FUNCTION

          """;
      }
      case "U64M":
        this.Need("Mul", 64);
        return """
          FUNCTION pbU64M(BYREF a AS QUAD, BYREF b AS QUAD) AS QUAD
            LOCAL x AS pbW64, y AS pbW64, r AS pbW64
            x.q = a
            y.q = b
            CALL pbWMul64(r, x, y)
            pbU64M = r.q
          END FUNCTION

          """;
      case "U64S":
        this.Need("S", 64);
        return """
          FUNCTION pbU64S(BYREF a AS QUAD) AS STRING
            LOCAL x AS pbW64
            x.q = a
            pbU64S = pbWS64(x, 0)
          END FUNCTION

          """;
      case "I64S":                     // pb36 prints a QUAD with every digit; PB 3.5's PRINT would not
        this.Need("S", 64);
        return """
          FUNCTION pbI64S(BYREF a AS QUAD) AS STRING
            LOCAL x AS pbW64
            x.q = a
            pbI64S = pbWS64(x, 1)
          END FUNCTION

          """;
      case "U64Sh" or "U64Rot": {   // a 64-bit shift (kind as pbWSh) or rotate (0 left, 1 right)
        var word = h.Kind == "U64Sh" ? "Sh" : "Rot";
        this.Need(word, 64);
        return $$"""
          FUNCTION {{name}}(BYREF a AS QUAD, BYVAL n AS INTEGER, BYVAL kind AS INTEGER) AS QUAD
            LOCAL x AS pbW64, r AS pbW64
            x.q = a
            CALL pbW{{word}}64(r, x, n, kind)
            {{name}} = r.q
          END FUNCTION

          """;
      }
      case "U64NB" or "U64NW" or "U64NI" or "U64NL" or "U64ND": {   // the low bits of a 64-bit value, by the UNION
        var (view, type) = h.Kind[4] switch {
          'B' => ("b", "BYTE"), 'W' => ("w(0)", "WORD"), 'I' => ("i", "INTEGER"), 'L' => ("l", "LONG"), _ => ("d", "DWORD"),
        };
        return $$"""
          FUNCTION {{name}}(BYREF a AS QUAD) AS {{type}}
            LOCAL x AS pbW64
            x.q = a
            {{name}} = x.{{view}}
          END FUNCTION

          """;
      }
      case "U64F":
        return """
          FUNCTION pbU64F(BYREF a AS QUAD) AS EXT
            LOCAL x AS pbW64, e AS EXT
            x.q = a
            e = x.w(3)
            e = e * 65536 + x.w(2)
            e = e * 65536 + x.w(1)
            pbU64F = e * 65536 + x.w(0)
          END FUNCTION

          """;
      case "Q":   // r = a native value (as a QUAD), sign- or zero-extended
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF v AS QUAD, BYVAL zx AS INTEGER)
            LOCAL k AS INTEGER, f AS WORD
            r.q = v
            f = 0
            IF zx = 0 AND r.w(3) > 32767 THEN f = 65535
            FOR k = 4 TO {{top}}
              r.w(k) = f
            NEXT
          END SUB

          """;
      case "F":   // every word set to one value
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYVAL f AS WORD)
            LOCAL k AS INTEGER
            FOR k = 0 TO {{top}}
              r.w(k) = f
            NEXT
          END SUB

          """;
      case "X": { // r (Bits) = a (Bits2): the common words, then the source's sign or zeros
        var common = Math.Min(h.Bits, h.Bits2) / 16;
        var sourceTop = h.Bits2 / 16 - 1;
        var fill = h.Bits > h.Bits2
          ? $"""
              f = 0
              IF sx <> 0 AND a.w({sourceTop}) > 32767 THEN f = 65535
              FOR k = {common} TO {top}
                r.w(k) = f
              NEXT

            """
          : "";
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{WideTypeName(h.Bits2)}}, BYVAL sx AS INTEGER)
            LOCAL k AS INTEGER, f AS WORD
            FOR k = 0 TO {{common - 1}}
              r.w(k) = a.w(k)
            NEXT
          {{fill}}END SUB

          """;
      }
      case "Add":
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}}, BYREF b AS {{t}})
            LOCAL x AS {{t}}, k AS INTEGER, s AS LONG
            s = 0
            FOR k = 0 TO {{top}}
              s = s + a.w(k) + b.w(k)
              x.w(k) = s AND 65535
              s = s \ 65536
            NEXT
            r = x
          END SUB

          """;
      case "Sub":
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}}, BYREF b AS {{t}})
            LOCAL x AS {{t}}, k AS INTEGER, s AS LONG, c AS LONG
            c = 0
            FOR k = 0 TO {{top}}
              s = a.w(k)
              s = s - b.w(k) - c
              IF s < 0 THEN
                x.w(k) = s + 65536
                c = 1
              ELSE
                x.w(k) = s
                c = 0
              END IF
            NEXT
            r = x
          END SUB

          """;
      case "Neg":
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}})
            LOCAL x AS {{t}}, k AS INTEGER, s AS LONG, c AS LONG
            c = 0
            FOR k = 0 TO {{top}}
              s = a.w(k)
              s = 0 - s - c
              IF s < 0 THEN
                x.w(k) = s + 65536
                c = 1
              ELSE
                x.w(k) = s
                c = 0
              END IF
            NEXT
            r = x
          END SUB

          """;
      case "Not":
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}})
            LOCAL x AS {{t}}, k AS INTEGER
            FOR k = 0 TO {{top}}
              x.w(k) = 65535 - a.w(k)
            NEXT
            r = x
          END SUB

          """;
      case "Bit":   // op 0 AND, 1 OR, 2 XOR, 3 EQV, 4 IMP
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}}, BYREF b AS {{t}}, BYVAL op AS INTEGER)
            LOCAL z AS {{t}}, k AS INTEGER, x AS LONG, y AS LONG
            FOR k = 0 TO {{top}}
              x = a.w(k)
              y = b.w(k)
              IF op = 0 THEN
                x = x AND y
              ELSEIF op = 1 THEN
                x = x OR y
              ELSEIF op = 2 THEN
                x = x XOR y
              ELSEIF op = 3 THEN
                x = 65535 - (x XOR y)
              ELSE
                x = (65535 - x) OR y
              END IF
              z.w(k) = x
            NEXT
            r = z
          END SUB

          """;
      case "Mul":
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}}, BYREF b AS {{t}})
            LOCAL z AS {{t}}, i AS INTEGER, j AS INTEGER, x AS DOUBLE, s AS DOUBLE, c AS DOUBLE
            FOR i = 0 TO {{top}}
              z.w(i) = 0
            NEXT
            FOR i = 0 TO {{top}}
              x = a.w(i)
              IF x <> 0 THEN
                c = 0
                FOR j = 0 TO {{top}} - i
                  s = x * b.w(j) + z.w(i + j) + c
                  c = INT(s / 65536)
                  z.w(i + j) = s - c * 65536
                NEXT
              END IF
            NEXT
            r = z
          END SUB

          """;
      case "C":   // -1, 0, 1 as a is below, equal to, above b
        return $$"""
          FUNCTION {{name}}(BYREF a AS {{t}}, BYREF b AS {{t}}, BYVAL sg AS INTEGER) AS INTEGER
            LOCAL k AS INTEGER, x AS LONG, y AS LONG
            x = a.w({{top}})
            y = b.w({{top}})
            IF sg <> 0 THEN
              IF x > 32767 THEN x = x - 65536
              IF y > 32767 THEN y = y - 65536
            END IF
            IF x <> y THEN
              IF x < y THEN
                {{name}} = -1
              ELSE
                {{name}} = 1
              END IF
              EXIT FUNCTION
            END IF
            FOR k = {{top - 1}} TO 0 STEP -1
              IF a.w(k) <> b.w(k) THEN
                IF a.w(k) < b.w(k) THEN
                  {{name}} = -1
                ELSE
                  {{name}} = 1
                END IF
                EXIT FUNCTION
              END IF
            NEXT
            {{name}} = 0
          END FUNCTION

          """;
      case "Sh":   // kind 0 left, 1 right keeping the sign, 2 right with zeros; a count past the width leaves the fill
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}}, BYVAL n AS INTEGER, BYVAL kind AS INTEGER)
            LOCAL z AS {{t}}, k AS INTEGER, j AS INTEGER, ws AS INTEGER, bs AS INTEGER
            LOCAL m AS LONG, f AS LONG, hi AS LONG, lo AS LONG, x AS LONG, y AS LONG
            f = 0
            IF kind = 1 AND a.w({{top}}) > 32767 THEN f = 65535
            IF n < 0 OR n >= {{h.Bits}} THEN
              FOR k = 0 TO {{top}}
                z.w(k) = f
              NEXT
            ELSE
              ws = n \ 16
              bs = n MOD 16
              m = 1
              FOR k = 1 TO bs
                m = m * 2
              NEXT
              FOR k = 0 TO {{top}}
                IF kind = 0 THEN
                  j = k - ws
                  hi = 0
                  IF j >= 0 THEN hi = a.w(j)
                  lo = 0
                  IF j >= 1 THEN lo = a.w(j - 1)
                  x = hi * m
                  x = x AND 65535
                  y = lo * m
                  y = y \ 65536
                  z.w(k) = x + y
                ELSE
                  j = k + ws
                  lo = f
                  IF j <= {{top}} THEN lo = a.w(j)
                  hi = f
                  IF j + 1 <= {{top}} THEN hi = a.w(j + 1)
                  x = lo \ m
                  y = hi MOD m
                  y = y * (65536 \ m)
                  z.w(k) = x + y
                END IF
              NEXT
            END IF
            r = z
          END SUB

          """;
      case "Rot":   // rd 0 left, 1 right, at the full width
        this.Need("Sh", h.Bits);
        this.Need("Bit", h.Bits);
        return $$"""
          SUB {{name}}(BYREF r AS {{t}}, BYREF a AS {{t}}, BYVAL n AS INTEGER, BYVAL rd AS INTEGER)
            LOCAL x AS {{t}}, y AS {{t}}
            n = n AND {{h.Bits - 1}}
            IF rd <> 0 THEN n = ({{h.Bits}} - n) AND {{h.Bits - 1}}
            CALL pbWSh{{h.Bits}}(x, a, n, 0)
            CALL pbWSh{{h.Bits}}(y, a, ({{h.Bits}} - n) AND {{h.Bits - 1}}, 2)
            IF n = 0 THEN
              r = a
            ELSE
              CALL pbWBit{{h.Bits}}(r, x, y, 1)
            END IF
          END SUB

          """;
      case "DM": {   // q = a \ b, r = a MOD b (toward zero, the dividend's sign); a zero divisor is error 11
        this.Need("Neg", h.Bits);
        this.Need("Sub", h.Bits);
        this.Need("C", h.Bits);
        return $$"""
          SUB {{name}}(BYREF q AS {{t}}, BYREF r AS {{t}}, BYREF a AS {{t}}, BYREF b AS {{t}}, BYVAL sg AS INTEGER)
            LOCAL nm AS {{t}}, dv AS {{t}}, qt AS {{t}}, rm AS {{t}}
            LOCAL k AS INTEGER, nn AS INTEGER, nd AS INTEGER, hi AS INTEGER, wi AS INTEGER, bb AS INTEGER
            LOCAL x AS LONG, c AS LONG, mk AS LONG, cur AS DOUBLE, rest AS DOUBLE, qq AS DOUBLE, d1 AS DOUBLE
            nm = a
            dv = b
            nn = 0
            nd = 0
            IF sg <> 0 THEN
              IF nm.w({{top}}) > 32767 THEN
                nn = 1
                CALL pbWNeg{{h.Bits}}(nm, nm)
              END IF
              IF dv.w({{top}}) > 32767 THEN
                nd = 1
                CALL pbWNeg{{h.Bits}}(dv, dv)
              END IF
            END IF
            hi = -1
            FOR k = 0 TO {{top}}
              qt.w(k) = 0
              rm.w(k) = 0
              IF dv.w(k) <> 0 THEN hi = k
            NEXT
            IF hi < 0 THEN ERROR 11
            IF hi = 0 THEN
              d1 = dv.w(0)
              rest = 0
              FOR k = {{top}} TO 0 STEP -1
                cur = rest * 65536 + nm.w(k)
                qq = INT(cur / d1)
                qt.w(k) = qq
                rest = cur - qq * d1
              NEXT
              rm.w(0) = rest
            ELSE
              hi = {{top}}
              WHILE hi > 0 AND nm.w(hi) = 0
                hi = hi - 1
              WEND
              FOR wi = hi TO 0 STEP -1
                x = nm.w(wi)
                mk = 32768
                FOR bb = 15 TO 0 STEP -1
                  c = 0
                  IF x >= 32768 THEN c = 1
                  x = x * 2
                  x = x AND 65535
                  FOR k = 0 TO {{top}}
                    cur = rm.w(k)
                    cur = cur * 2 + c
                    c = 0
                    IF cur >= 65536 THEN
                      c = 1
                      cur = cur - 65536
                    END IF
                    rm.w(k) = cur
                  NEXT
                  IF pbWC{{h.Bits}}(rm, dv, 0) >= 0 THEN
                    CALL pbWSub{{h.Bits}}(rm, rm, dv)
                    qt.w(wi) = qt.w(wi) OR mk
                  END IF
                  mk = mk \ 2
                NEXT
              NEXT
            END IF
            IF nn <> nd THEN CALL pbWNeg{{h.Bits}}(qt, qt)
            IF nn <> 0 THEN CALL pbWNeg{{h.Bits}}(rm, rm)
            q = qt
            r = rm
          END SUB

          """;
      }
      case "S": {   // " digits" or "-digits", as STR$ writes a number
        this.Need("Neg", h.Bits);
        return $$"""
          FUNCTION {{name}}(BYREF a AS {{t}}, BYVAL sg AS INTEGER) AS STRING
            LOCAL x AS {{t}}, k AS INTEGER, ng AS INTEGER, nz AS LONG
            LOCAL cur AS DOUBLE, rest AS DOUBLE, qq AS DOUBLE, s AS STRING, g AS STRING
            x = a
            ng = 0
            IF sg <> 0 AND x.w({{top}}) > 32767 THEN
              ng = 1
              CALL pbWNeg{{h.Bits}}(x, x)
            END IF
            s = ""
            DO
              rest = 0
              FOR k = {{top}} TO 0 STEP -1
                cur = rest * 65536 + x.w(k)
                qq = INT(cur / 10000)
                x.w(k) = qq
                rest = cur - qq * 10000
              NEXT
              nz = 0
              FOR k = 0 TO {{top}}
                nz = nz OR x.w(k)
              NEXT
              g = LTRIM$(STR$(CINT(rest)))
              IF nz <> 0 THEN g = RIGHT$("000" + g, 4)
              s = g + s
            LOOP WHILE nz <> 0
            IF ng <> 0 THEN
              {{name}} = "-" + s
            ELSE
              {{name}} = " " + s
            END IF
          END FUNCTION

          """;
      }
      default:
        throw new InvalidOperationException($"no sized-integer helper '{h.Kind}'");
    }
  }
}
