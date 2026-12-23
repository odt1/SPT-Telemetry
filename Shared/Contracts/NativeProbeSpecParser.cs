using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OdtTelemetry.Shared.Contracts;

public readonly struct ParsedNativeTarget
{
    public string Module { get; }
    public ulong RvaOrAddr { get; }

    public ParsedNativeTarget(string module, ulong rvaOrAddr)
    {
        Module = module ?? string.Empty;
        RvaOrAddr = rvaOrAddr;
    }
}

public readonly struct ParsedNativeSampleExpr
{
    public const byte SampleNone = 0;
    public const byte SampleReg = 1;
    public const byte SampleDeref1 = 2;
    public const byte SampleDeref2 = 3;

    public const byte ValU64 = 0;
    public const byte ValI64 = 1;
    public const byte ValU32 = 2;
    public const byte ValI32 = 3;
    public const byte ValU16 = 4;
    public const byte ValI16 = 5;
    public const byte ValU8 = 6;
    public const byte ValI8 = 7;
    public const byte ValF32 = 8;

    public const byte FlagAllowJmp = 0x01;
    public const byte FlagRetAddr = 0x02;

    public byte SampleKind { get; }
    public byte RegIndex { get; }
    public byte ValueType { get; }
    public byte Flags { get; }
    public int Offset1 { get; }
    public int Offset2 { get; }

    public ParsedNativeSampleExpr(byte sampleKind, byte regIndex, byte valueType, byte flags, int offset1, int offset2)
    {
        SampleKind = sampleKind;
        RegIndex = regIndex;
        ValueType = valueType;
        Flags = flags;
        Offset1 = offset1;
        Offset2 = offset2;
    }
}

/// <summary>
/// Shared parser for ODT-Telemetry native probe target addresses, register/deref sample
/// expressions, pointer chains, and expected-bytes hex strings (zero Unity dependency).
/// </summary>
public static class NativeProbeSpecParser
{
    private static readonly Dictionary<string, (byte Index, byte DefaultType)> RegTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rax"] = (0, ParsedNativeSampleExpr.ValU64), ["eax"] = (0, ParsedNativeSampleExpr.ValI32), ["ax"] = (0, ParsedNativeSampleExpr.ValI16), ["al"] = (0, ParsedNativeSampleExpr.ValU8),
        ["rcx"] = (1, ParsedNativeSampleExpr.ValU64), ["ecx"] = (1, ParsedNativeSampleExpr.ValI32), ["cx"] = (1, ParsedNativeSampleExpr.ValI16), ["cl"] = (1, ParsedNativeSampleExpr.ValU8),
        ["rdx"] = (2, ParsedNativeSampleExpr.ValU64), ["edx"] = (2, ParsedNativeSampleExpr.ValI32), ["dx"] = (2, ParsedNativeSampleExpr.ValI16), ["dl"] = (2, ParsedNativeSampleExpr.ValU8),
        ["rbx"] = (3, ParsedNativeSampleExpr.ValU64), ["ebx"] = (3, ParsedNativeSampleExpr.ValI32), ["bx"] = (3, ParsedNativeSampleExpr.ValI16), ["bl"] = (3, ParsedNativeSampleExpr.ValU8),
        ["rsp"] = (4, ParsedNativeSampleExpr.ValU64), ["esp"] = (4, ParsedNativeSampleExpr.ValU32), ["sp"] = (4, ParsedNativeSampleExpr.ValU16), ["spl"] = (4, ParsedNativeSampleExpr.ValU8),
        ["rbp"] = (5, ParsedNativeSampleExpr.ValU64), ["ebp"] = (5, ParsedNativeSampleExpr.ValU32), ["bp"] = (5, ParsedNativeSampleExpr.ValU16), ["bpl"] = (5, ParsedNativeSampleExpr.ValU8),
        ["rsi"] = (6, ParsedNativeSampleExpr.ValU64), ["esi"] = (6, ParsedNativeSampleExpr.ValI32), ["si"] = (6, ParsedNativeSampleExpr.ValI16), ["sil"] = (6, ParsedNativeSampleExpr.ValU8),
        ["rdi"] = (7, ParsedNativeSampleExpr.ValU64), ["edi"] = (7, ParsedNativeSampleExpr.ValI32), ["di"] = (7, ParsedNativeSampleExpr.ValI16), ["dil"] = (7, ParsedNativeSampleExpr.ValU8),
        ["r8"] = (8, ParsedNativeSampleExpr.ValU64), ["r8d"] = (8, ParsedNativeSampleExpr.ValI32), ["r8w"] = (8, ParsedNativeSampleExpr.ValI16), ["r8b"] = (8, ParsedNativeSampleExpr.ValU8),
        ["r9"] = (9, ParsedNativeSampleExpr.ValU64), ["r9d"] = (9, ParsedNativeSampleExpr.ValI32), ["r9w"] = (9, ParsedNativeSampleExpr.ValI16), ["r9b"] = (9, ParsedNativeSampleExpr.ValU8),
        ["r10"] = (10, ParsedNativeSampleExpr.ValU64), ["r10d"] = (10, ParsedNativeSampleExpr.ValI32), ["r10w"] = (10, ParsedNativeSampleExpr.ValI16), ["r10b"] = (10, ParsedNativeSampleExpr.ValU8),
        ["r11"] = (11, ParsedNativeSampleExpr.ValU64), ["r11d"] = (11, ParsedNativeSampleExpr.ValI32), ["r11w"] = (11, ParsedNativeSampleExpr.ValI16), ["r11b"] = (11, ParsedNativeSampleExpr.ValU8),
        ["r12"] = (12, ParsedNativeSampleExpr.ValU64), ["r12d"] = (12, ParsedNativeSampleExpr.ValI32), ["r12w"] = (12, ParsedNativeSampleExpr.ValI16), ["r12b"] = (12, ParsedNativeSampleExpr.ValU8),
        ["r13"] = (13, ParsedNativeSampleExpr.ValU64), ["r13d"] = (13, ParsedNativeSampleExpr.ValI32), ["r13w"] = (13, ParsedNativeSampleExpr.ValI16), ["r13b"] = (13, ParsedNativeSampleExpr.ValU8),
        ["r14"] = (14, ParsedNativeSampleExpr.ValU64), ["r14d"] = (14, ParsedNativeSampleExpr.ValI32), ["r14w"] = (14, ParsedNativeSampleExpr.ValI16), ["r14b"] = (14, ParsedNativeSampleExpr.ValU8),
        ["r15"] = (15, ParsedNativeSampleExpr.ValU64), ["r15d"] = (15, ParsedNativeSampleExpr.ValI32), ["r15w"] = (15, ParsedNativeSampleExpr.ValI16), ["r15b"] = (15, ParsedNativeSampleExpr.ValU8),
    };

    private static readonly Dictionary<string, byte> TypeTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["u64"] = ParsedNativeSampleExpr.ValU64,
        ["ptr"] = ParsedNativeSampleExpr.ValU64,
        ["i64"] = ParsedNativeSampleExpr.ValI64,
        ["u32"] = ParsedNativeSampleExpr.ValU32,
        ["i32"] = ParsedNativeSampleExpr.ValI32,
        ["u16"] = ParsedNativeSampleExpr.ValU16,
        ["i16"] = ParsedNativeSampleExpr.ValI16,
        ["u8"] = ParsedNativeSampleExpr.ValU8,
        ["i8"] = ParsedNativeSampleExpr.ValI8,
        ["f32"] = ParsedNativeSampleExpr.ValF32,
        ["float"] = ParsedNativeSampleExpr.ValF32,
    };

    private static readonly Regex Deref1Rx = new(
        @"^\[\s*([a-zA-Z0-9]+)\s*(?:([+-])\s*(0x[0-9a-fA-F]+|\d+))?\s*\]$",
        RegexOptions.Compiled);

    private static readonly Regex Deref2Rx = new(
        @"^\[\s*\[\s*([a-zA-Z0-9]+)\s*(?:([+-])\s*(0x[0-9a-fA-F]+|\d+))?\s*\]\s*(?:([+-])\s*(0x[0-9a-fA-F]+|\d+))?\s*\]$",
        RegexOptions.Compiled);

    public static ParsedNativeTarget ParseTarget(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            throw new ArgumentException("Target spec is empty. Expected 'UnityPlayer.dll!0xRVA', 'GameAssembly.dll+0xRVA', or '0xAddress'.");

        string s = spec.Trim();
        int sep = s.IndexOf('!');
        if (sep < 0) sep = s.IndexOf('+');

        if (sep > 0)
        {
            string mod = s.Substring(0, sep).Trim();
            string rvaStr = s.Substring(sep + 1).Trim();
            if (string.IsNullOrEmpty(mod))
                throw new ArgumentException($"Missing module name in target '{spec}'.");
            ulong rva = ParseUInt64HexOrDec(rvaStr, "RVA");
            return new ParsedNativeTarget(mod, rva);
        }

        ulong addr = ParseUInt64HexOrDec(s, "address");
        return new ParsedNativeTarget(string.Empty, addr);
    }

    public static ParsedNativeSampleExpr ParseSampleExpr(string expr)
    {
        if (string.IsNullOrWhiteSpace(expr))
            return new ParsedNativeSampleExpr(ParsedNativeSampleExpr.SampleNone, 0, ParsedNativeSampleExpr.ValU64, 0, 0, 0);

        string s = expr.Trim();
        if (s.Equals("none", StringComparison.OrdinalIgnoreCase))
            return new ParsedNativeSampleExpr(ParsedNativeSampleExpr.SampleNone, 0, ParsedNativeSampleExpr.ValU64, 0, 0, 0);

        if (s.Equals("retaddr", StringComparison.OrdinalIgnoreCase) || s.Equals("caller", StringComparison.OrdinalIgnoreCase))
            return new ParsedNativeSampleExpr(ParsedNativeSampleExpr.SampleDeref1, 4, ParsedNativeSampleExpr.ValU64, ParsedNativeSampleExpr.FlagRetAddr, 0, 0);

        byte? explicitType = null;
        int colon = s.LastIndexOf(':');
        if (colon > 0)
        {
            string tName = s.Substring(colon + 1).Trim();
            if (!TypeTable.TryGetValue(tName, out byte vt))
                throw new ArgumentException($"Unknown sample value type ':{tName}'. Supported: u64, i64, u32, i32, u16, i16, u8, i8, f32, ptr.");
            explicitType = vt;
            s = s.Substring(0, colon).Trim();
        }

        if (RegTable.TryGetValue(s, out var regInfo))
        {
            return new ParsedNativeSampleExpr(
                ParsedNativeSampleExpr.SampleReg,
                regInfo.Index,
                explicitType ?? regInfo.DefaultType,
                0,
                0,
                0);
        }

        var m2 = Deref2Rx.Match(s);
        if (m2.Success)
        {
            string rName = m2.Groups[1].Value;
            if (!RegTable.TryGetValue(rName, out var r2))
                throw new ArgumentException($"Unknown register '{rName}' in '{expr}'.");
            int off1 = ParseSignedOffset(m2.Groups[2].Value, m2.Groups[3].Value);
            int off2 = ParseSignedOffset(m2.Groups[4].Value, m2.Groups[5].Value);
            return new ParsedNativeSampleExpr(
                ParsedNativeSampleExpr.SampleDeref2,
                r2.Index,
                explicitType ?? ParsedNativeSampleExpr.ValU32,
                0,
                off1,
                off2);
        }

        var m1 = Deref1Rx.Match(s);
        if (m1.Success)
        {
            string rName = m1.Groups[1].Value;
            if (!RegTable.TryGetValue(rName, out var r1))
                throw new ArgumentException($"Unknown register '{rName}' in '{expr}'.");
            int off1 = ParseSignedOffset(m1.Groups[2].Value, m1.Groups[3].Value);
            return new ParsedNativeSampleExpr(
                ParsedNativeSampleExpr.SampleDeref1,
                r1.Index,
                explicitType ?? ParsedNativeSampleExpr.ValU32,
                0,
                off1,
                0);
        }

        throw new ArgumentException(
            $"Invalid native probe sample expression '{expr}'. Examples: none, edx, rcx:u64, [rcx+0x18]:u32, [[rcx+0x8]+0x10]:i32, retaddr.");
    }

    public static byte[] ParseHexBytes(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Array.Empty<byte>();
        string cleaned = hex.Replace(" ", string.Empty).Replace("-", string.Empty).Replace(",", string.Empty).Trim();
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned.Substring(2);
        if (cleaned.Length == 0 || (cleaned.Length & 1) != 0)
            throw new ArgumentException($"Invalid hex byte string '{hex}' (must have an even number of hex digits).");
        if (cleaned.Length / 2 > 32)
            throw new ArgumentException($"Expected hex bytes length {cleaned.Length / 2} exceeds max 32.");

        var bytes = new byte[cleaned.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(cleaned.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                throw new ArgumentException($"Invalid hex byte '{cleaned.Substring(i * 2, 2)}' in '{hex}'.");
        }
        return bytes;
    }

    public static long[] ParseChainOffsets(string chainSpec)
    {
        if (string.IsNullOrWhiteSpace(chainSpec)) return Array.Empty<long>();
        string[] parts = chainSpec.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 16)
            throw new ArgumentException($"Pointer chain length {parts.Length} exceeds max 16.");
        var result = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            result[i] = ParseInt64HexOrDec(parts[i].Trim(), $"chain[{i}]");
        return result;
    }

    public static ulong ParseUInt64HexOrDec(string raw, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"Missing {fieldName} value.");
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hv))
                return hv;
        }
        else if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong dv))
        {
            return dv;
        }
        else if (ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong bareHex))
        {
            return bareHex;
        }
        throw new ArgumentException($"Invalid {fieldName} '{raw}'. Use 0xHex or decimal.");
    }

    public static long ParseInt64HexOrDec(string raw, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string s = raw.Trim();
        bool neg = false;
        if (s.StartsWith("-", StringComparison.Ordinal)) { neg = true; s = s.Substring(1).Trim(); }
        else if (s.StartsWith("+", StringComparison.Ordinal)) { s = s.Substring(1).Trim(); }
        ulong mag = ParseUInt64HexOrDec(s, fieldName);
        if (mag > (ulong)long.MaxValue)
            throw new ArgumentException($"{fieldName} '{raw}' overflows signed 64-bit integer.");
        return neg ? -(long)mag : (long)mag;
    }

    private static int ParseSignedOffset(string sign, string magStr)
    {
        if (string.IsNullOrEmpty(magStr)) return 0;
        ulong mag = ParseUInt64HexOrDec(magStr, "offset");
        if (mag > (ulong)int.MaxValue)
            throw new ArgumentException($"Offset '{sign}{magStr}' overflows 32-bit signed integer.");
        return sign == "-" ? -(int)mag : (int)mag;
    }
}
