using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OdtTelemetry.Core;

internal static class TelemetryJson
{
    private sealed class IntPtrStringConverter : JsonConverter<IntPtr>
    {
        public override IntPtr Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long v))
                return (IntPtr)v;
            if (reader.TokenType == JsonTokenType.String)
            {
                string s = reader.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                        ulong.TryParse(s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hv))
                        return (IntPtr)unchecked((long)hv);
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dv))
                        return (IntPtr)dv;
                }
                return IntPtr.Zero;
            }
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                reader.Skip();
            return IntPtr.Zero;
        }

        public override void Write(Utf8JsonWriter writer, IntPtr value, JsonSerializerOptions options)
            => writer.WriteStringValue($"0x{value.ToInt64():X}");
    }

    private sealed class UIntPtrStringConverter : JsonConverter<UIntPtr>
    {
        public override UIntPtr Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out ulong v))
                return (UIntPtr)v;
            if (reader.TokenType == JsonTokenType.String)
            {
                string s = reader.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                        ulong.TryParse(s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hv))
                        return (UIntPtr)hv;
                    if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong dv))
                        return (UIntPtr)dv;
                }
                return UIntPtr.Zero;
            }
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                reader.Skip();
            return UIntPtr.Zero;
        }

        public override void Write(Utf8JsonWriter writer, UIntPtr value, JsonSerializerOptions options)
            => writer.WriteStringValue($"0x{value.ToUInt64():X}");
    }

    private sealed class MemberInfoStringConverter : JsonConverter<MemberInfo>
    {
        public override bool CanConvert(Type typeToConvert) => typeof(MemberInfo).IsAssignableFrom(typeToConvert);

        public override MemberInfo Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, MemberInfo value, JsonSerializerOptions options)
        {
            if (value == null) { writer.WriteNullValue(); return; }
            if (value is Type t)
                writer.WriteStringValue(t.FullName ?? t.Name);
            else
                writer.WriteStringValue(value.DeclaringType != null ? $"{value.DeclaringType.FullName}.{value.Name}" : value.Name);
        }
    }

    // Prevents System.Text.Json infinite recursion (MaxDepth 64) on Unity value types whose
    // properties return the same struct type (Vector2/3/4.normalized, Quaternion.normalized,
    // Color.linear / Color.gamma), because ReferenceHandler.IgnoreCycles does not track structs.
    // Matched by FullName so Telemetry.Tests compiles without UnityEngine references.
    private sealed class UnityMathStructConverterFactory : JsonConverterFactory
    {
        private static readonly Dictionary<string, string[]> TypeFields = new(StringComparer.Ordinal)
        {
            ["UnityEngine.Vector2"] = new[] { "x", "y" },
            ["UnityEngine.Vector3"] = new[] { "x", "y", "z" },
            ["UnityEngine.Vector4"] = new[] { "x", "y", "z", "w" },
            ["UnityEngine.Quaternion"] = new[] { "x", "y", "z", "w" },
            ["UnityEngine.Color"] = new[] { "r", "g", "b", "a" },
            ["UnityEngine.Color32"] = new[] { "r", "g", "b", "a" },
        };

        public override bool CanConvert(Type typeToConvert)
            => typeToConvert != null && typeToConvert.IsValueType && typeToConvert.FullName != null
                && TypeFields.ContainsKey(typeToConvert.FullName);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            string[] names = TypeFields[typeToConvert.FullName!];
            Type convType = typeof(UnityMathStructConverter<>).MakeGenericType(typeToConvert);
            return (JsonConverter)Activator.CreateInstance(convType, new object[] { names });
        }

        private sealed class UnityMathStructConverter<T> : JsonConverter<T> where T : struct
        {
            private readonly (string Name, FieldInfo Field, PropertyInfo Prop)[] _members;

            public UnityMathStructConverter(string[] names)
            {
                _members = new (string, FieldInfo, PropertyInfo)[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    var fi = typeof(T).GetField(names[i], BindingFlags.Instance | BindingFlags.Public);
                    var pi = fi == null ? typeof(T).GetProperty(names[i], BindingFlags.Instance | BindingFlags.Public) : null;
                    _members[i] = (names[i], fi, pi);
                }
            }

            public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    if (reader.TokenType == JsonTokenType.StartArray) reader.Skip();
                    return default;
                }
                object boxed = default(T);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                    string propName = reader.GetString();
                    reader.Read();
                    bool matched = false;
                    for (int i = 0; i < _members.Length; i++)
                    {
                        if (!string.Equals(_members[i].Name, propName, StringComparison.OrdinalIgnoreCase)) continue;
                        matched = true;
                        if (reader.TokenType == JsonTokenType.Number)
                        {
                            if (_members[i].Field != null)
                            {
                                Type ft = _members[i].Field.FieldType;
                                _members[i].Field.SetValue(boxed, ft == typeof(byte) ? reader.GetByte() : (object)reader.GetSingle());
                            }
                            else if (_members[i].Prop?.CanWrite == true)
                            {
                                Type pt = _members[i].Prop.PropertyType;
                                _members[i].Prop.SetValue(boxed, pt == typeof(byte) ? reader.GetByte() : (object)reader.GetSingle());
                            }
                        }
                        else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                        break;
                    }
                    if (!matched && reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        reader.Skip();
                }
                return (T)boxed;
            }

            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                object boxed = value;
                for (int i = 0; i < _members.Length; i++)
                {
                    object v = _members[i].Field != null
                        ? _members[i].Field.GetValue(boxed)
                        : _members[i].Prop?.GetValue(boxed);
                    if (v is float f)
                    {
                        if (float.IsNaN(f) || float.IsInfinity(f)) writer.WriteNull(_members[i].Name);
                        else writer.WriteNumber(_members[i].Name, f);
                    }
                    else if (v is byte b) writer.WriteNumber(_members[i].Name, b);
                    else if (v is double d)
                    {
                        if (double.IsNaN(d) || double.IsInfinity(d)) writer.WriteNull(_members[i].Name);
                        else writer.WriteNumber(_members[i].Name, d);
                    }
                    else if (v is int iv) writer.WriteNumber(_members[i].Name, iv);
                    else writer.WriteNull(_members[i].Name);
                }
                writer.WriteEndObject();
            }
        }
    }

    internal static readonly JsonNodeOptions NodeOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    internal static readonly JsonDocumentOptions DocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    internal static readonly JsonSerializerOptions DefaultOptions = CreateOptions(indented: false, snakeCase: false);
    internal static readonly JsonSerializerOptions IndentedOptions = CreateOptions(indented: true, snakeCase: false);
    internal static readonly JsonSerializerOptions SnakeCaseOptions = CreateOptions(indented: false, snakeCase: true);
    internal static readonly JsonSerializerOptions SnakeCaseIndentedOptions = CreateOptions(indented: true, snakeCase: true);

    private static JsonSerializerOptions CreateOptions(bool indented, bool snakeCase)
    {
        var opts = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        opts.Converters.Add(new IntPtrStringConverter());
        opts.Converters.Add(new UIntPtrStringConverter());
        opts.Converters.Add(new MemberInfoStringConverter());
        opts.Converters.Add(new UnityMathStructConverterFactory());
        if (snakeCase)
        {
            opts.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            opts.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        }
        return opts;
    }

    internal static string StripBom(string json)
        => !string.IsNullOrEmpty(json) && json[0] == '\uFEFF' ? json.Substring(1) : json;

    internal static JsonObject NewObject()
        => new(NodeOptions);

    internal static string Serialize(object value)
        => JsonSerializer.Serialize<object>(value, DefaultOptions);

    internal static string SerializeIndented(object value)
        => JsonSerializer.Serialize<object>(value, IndentedOptions);

    internal static string SerializeSnake(object value)
        => JsonSerializer.Serialize<object>(value, SnakeCaseOptions);

    internal static string SerializeSnakeIndented(object value)
        => JsonSerializer.Serialize<object>(value, SnakeCaseIndentedOptions);

    internal static T Deserialize<T>(string json)
        => JsonSerializer.Deserialize<T>(StripBom(json), DefaultOptions);

    internal static T DeserializeSnake<T>(string json)
        => JsonSerializer.Deserialize<T>(StripBom(json), SnakeCaseOptions);

    internal static JsonNode ParseNode(string json)
        => JsonNode.Parse(StripBom(json), NodeOptions, DocOptions);

    internal static JsonObject ParseObject(string json)
    {
        var node = JsonNode.Parse(StripBom(json), NodeOptions, DocOptions);
        if (node is not JsonObject obj)
            throw new JsonException("Expected a JSON object.");
        // Force case-insensitive dictionary build eagerly so case-colliding keys surface now.
        _ = obj.Count;
        return obj;
    }

    internal static bool TryParseObject(string json, out JsonObject obj)
    {
        obj = null;
        string clean = StripBom(json);
        if (string.IsNullOrWhiteSpace(clean)) return false;
        try
        {
            var node = JsonNode.Parse(clean, NodeOptions, DocOptions);
            if (node is not JsonObject jo) return false;
            _ = jo.Count;
            obj = jo;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static JsonNode FromObject(object value, JsonSerializerOptions options = null)
        => JsonSerializer.SerializeToNode<object>(value, options ?? DefaultOptions);

    internal static JsonObject FromObjectAsObject(object value, JsonSerializerOptions options = null)
        => JsonSerializer.SerializeToNode<object>(value, options ?? DefaultOptions) as JsonObject;

    internal static T ToObject<T>(this JsonNode node, JsonSerializerOptions options = null)
        => node == null ? default : node.Deserialize<T>(options ?? DefaultOptions);

    internal static object ToObject(this JsonNode node, Type targetType, JsonSerializerOptions options = null)
        => node == null ? null : node.Deserialize(targetType, options ?? DefaultOptions);

    internal static bool HasValues(this JsonObject obj)
        => obj != null && obj.Count > 0;

    internal static JsonObject GetObject(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node as JsonObject : null;

    internal static JsonArray GetArray(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node as JsonArray : null;

    internal static JsonNode GetNode(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node : null;

    internal static bool TryGetNode(this JsonObject obj, string key, out JsonNode node)
    {
        node = null;
        return obj != null && obj.TryGetPropertyValue(key, out node);
    }

    internal static string GetString(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsString() : null;

    internal static bool? GetBool(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsBool() : null;

    internal static int? GetInt(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsInt() : null;

    internal static uint? GetUInt(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsUInt() : null;

    internal static long? GetLong(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsLong() : null;

    internal static ulong? GetULong(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsULong() : null;

    internal static float? GetFloat(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsFloat() : null;

    internal static double? GetDouble(this JsonObject obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) ? node.AsDouble() : null;

    internal static object GetRawPrimitive(this JsonNode node)
    {
        if (node == null) return null;
        if (node is not JsonValue jv) return null;
        if (jv.TryGetValue<JsonElement>(out var el))
        {
            return el.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.TryGetInt64(out long l) ? (object)l
                    : (el.TryGetUInt64(out ulong ul) ? ul : el.GetDouble()),
                _ => el.GetRawText()
            };
        }
        return jv.GetValue<object>();
    }

    internal static bool IsStringNode(this JsonNode node, out string value)
    {
        value = null;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<JsonElement>(out var el))
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                value = el.GetString();
                return true;
            }
            return false;
        }
        if (jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        return false;
    }

    internal static bool IsIntegerNode(this JsonNode node, out long value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<JsonElement>(out var el))
        {
            return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
        }
        object raw = jv.GetValue<object>();
        switch (raw)
        {
            case sbyte sb: value = sb; return true;
            case byte b: value = b; return true;
            case short s: value = s; return true;
            case ushort us: value = us; return true;
            case int i: value = i; return true;
            case uint ui: value = ui; return true;
            case long l: value = l; return true;
            case ulong ul when ul <= long.MaxValue: value = (long)ul; return true;
            default: return false;
        }
    }

    internal static bool IsBooleanNode(this JsonNode node, out bool value)
    {
        value = false;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<JsonElement>(out var el))
        {
            if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
            return false;
        }
        if (jv.TryGetValue<bool>(out var b))
        {
            value = b;
            return true;
        }
        return false;
    }

    internal static string AsString(this JsonNode node)
    {
        if (node == null) return null;
        if (node is JsonValue)
        {
            object raw = node.GetRawPrimitive();
            if (raw == null) return null;
            if (raw is string s) return s;
            return Convert.ToString(raw, CultureInfo.InvariantCulture);
        }
        return node.ToJsonString(DefaultOptions);
    }

    internal static bool? AsBool(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is bool b) return b;
        if (raw is string s)
        {
            string t = s.Trim();
            if (bool.TryParse(t, out bool pb)) return pb;
            if (t == "1") return true;
            if (t == "0") return false;
            throw new FormatException($"Cannot convert '{s}' to Boolean.");
        }
        return Convert.ToDouble(raw, CultureInfo.InvariantCulture) != 0.0;
    }

    internal static int? AsInt(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is int i) return i;
        if (raw is string s)
            return int.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
    }

    internal static uint? AsUInt(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is uint u) return u;
        if (raw is string s)
            return uint.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        return Convert.ToUInt32(raw, CultureInfo.InvariantCulture);
    }

    internal static long? AsLong(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is long l) return l;
        if (raw is string s)
            return long.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        return Convert.ToInt64(raw, CultureInfo.InvariantCulture);
    }

    internal static ulong? AsULong(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is ulong ul) return ul;
        if (raw is string s)
            return ulong.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
        return Convert.ToUInt64(raw, CultureInfo.InvariantCulture);
    }

    internal static float? AsFloat(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is float f) return f;
        if (raw is string s)
            return float.Parse(s.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
        return Convert.ToSingle(raw, CultureInfo.InvariantCulture);
    }

    internal static double? AsDouble(this JsonNode node)
    {
        if (node == null) return null;
        object raw = node.GetRawPrimitive();
        if (raw == null) return null;
        if (raw is double d) return d;
        if (raw is string s)
            return double.Parse(s.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
        return Convert.ToDouble(raw, CultureInfo.InvariantCulture);
    }

    internal static object UnwrapToBcl(JsonNode node)
    {
        if (node == null) return null;
        if (node is JsonValue) return node.GetRawPrimitive();
        if (node is JsonObject jo)
        {
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in jo)
                dict[kv.Key] = UnwrapToBcl(kv.Value);
            return dict;
        }
        if (node is JsonArray ja)
        {
            var list = new List<object>(ja.Count);
            for (int i = 0; i < ja.Count; i++)
                list.Add(UnwrapToBcl(ja[i]));
            return list;
        }
        return node.ToJsonString(DefaultOptions);
    }
}
