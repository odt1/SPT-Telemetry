using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Domains;

/// <summary>
/// Hardened live runtime object/member inspector for `core/inspect`:
/// - Supports batched `queries[]` (up to 64 in one HTTP round-trip with per-item `{ ok, value, error, suggestions }`)
/// - `include_non_public` member dumping (private/internal fields &amp; properties)
/// - `max_items` structured previews for IList / HashSet / IDictionary / IEnumerable
/// - Bracket indexing in member paths (`Enemies[0].Name`, `Pools["key"].Count`)
/// - Distinguishes Unity fake-null (`&lt;destroyed Type&gt;`) vs true `null`
/// - `instance_id` and `scene` targeting alongside `type` + `path`
/// - Helpful fuzzy `suggestions` on missing member names
/// </summary>
internal static class LiveInspector
{
    private const int MaxBatchQueries = 64;

    private struct MemberHop
    {
        public string Name;
        public object Parent;
        public PropertyInfo Property;
        public FieldInfo Field;
        public object Value;
    }

    internal static object Execute(JsonObject body)
    {
        if (body.GetArray("queries") is JsonArray batch && batch.Count > 0)
        {
            return ExecuteBatch(batch);
        }
        return ExecuteSingle(body);
    }

    private static object ExecuteBatch(JsonArray batch)
    {
        int count = Math.Min(batch.Count, MaxBatchQueries);
        var results = new List<object>(count);
        for (int i = 0; i < count; i++)
        {
            if (batch[i] is not JsonObject q)
            {
                results.Add(new { index = i, ok = false, error = "Query entry must be a JSON object." });
                continue;
            }
            string id = q.GetString("id");
            try
            {
                object val = ExecuteSingle(q);
                results.Add(new { index = i, id, ok = true, result = val });
            }
            catch (MemberNotFoundWithSuggestionsException mex)
            {
                results.Add(new { index = i, id, ok = false, error = mex.Message, suggestions = mex.Suggestions });
            }
            catch (Exception ex)
            {
                results.Add(new { index = i, id, ok = false, error = ex.Message });
            }
        }
        return new
        {
            op = "batch",
            count = results.Count,
            truncated = batch.Count > MaxBatchQueries,
            results
        };
    }

    private static object ExecuteSingle(JsonObject body)
    {
        string rawOp = body.GetString("op");
        string op;
        if (string.IsNullOrWhiteSpace(rawOp))
        {
            if (!string.IsNullOrWhiteSpace(body.GetString("member")) || !string.IsNullOrWhiteSpace(body.GetString("path")))
                op = "get_member";
            else if (!string.IsNullOrWhiteSpace(body.GetString("type"))
                || !string.IsNullOrWhiteSpace(body.GetString("name_contains"))
                || !string.IsNullOrWhiteSpace(body.GetString("scene")))
                op = "find_objects";
            else
                throw new ArgumentException("Missing core/inspect 'op'. Expected 'find_objects', 'get_member', 'set_member', or a 'queries' batch array.");
        }
        else
        {
            op = rawOp.Trim().ToLowerInvariant();
        }
        return op switch
        {
            "find_objects" => InspectFindObjects(body),
            "get_member" => InspectGetMember(body),
            "set_member" => InspectSetMember(body),
            _ => throw new ArgumentException($"Unsupported core/inspect op '{op}'. Expected 'find_objects', 'get_member', or 'set_member'.")
        };
    }

    private sealed class MemberNotFoundWithSuggestionsException : MissingMemberException
    {
        public string[] Suggestions { get; }
        public MemberNotFoundWithSuggestionsException(string message, string[] suggestions) : base(message)
        {
            Suggestions = suggestions ?? Array.Empty<string>();
        }
    }

    private static object InspectFindObjects(JsonObject body)
    {
        string typeName = body.GetString("type");
        string nameContains = body.GetString("name_contains");
        string sceneFilter = body.GetString("scene");
        bool includeInactive = body.GetBool("include_inactive") ?? false;
        int maxResults = Math.Clamp(body.GetInt("max_results") ?? 100, 1, 500);

        Type targetType = string.IsNullOrWhiteSpace(typeName)
            ? typeof(GameObject)
            : CoreDomain.ResolveType(typeName) ?? throw new TypeLoadException($"Type '{typeName}' could not be resolved.");

        if (!typeof(UnityEngine.Object).IsAssignableFrom(targetType))
        {
            throw new ArgumentException($"Type '{targetType.FullName}' is not a UnityEngine.Object.");
        }

        bool allowUnfiltered = body.GetBool("allow_unfiltered") ?? false;
        if (targetType == typeof(GameObject)
            && string.IsNullOrWhiteSpace(nameContains)
            && string.IsNullOrWhiteSpace(sceneFilter)
            && !allowUnfiltered)
        {
            throw new ArgumentException("Unfiltered find_objects on UnityEngine.GameObject can scan >1,000,000 scene objects and stall the game. Specify a narrower 'type', 'name_contains', 'scene', or pass 'allow_unfiltered': true.");
        }

        var il2cppType = Il2CppType.From(targetType, throwOnFailure: false)
            ?? throw new ArgumentException($"Type '{targetType.FullName}' is not registered in IL2CPP.");
        UnityEngine.Object[] found = UnityEngine.Object.FindObjectsByType(
            il2cppType,
            includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);
        var results = new List<object>(Math.Min(found.Length, maxResults));
        int totalMatched = 0;

        for (int i = 0; i < found.Length; i++)
        {
            var obj = found[i];
            if (obj == null) continue;

            string objName = obj.name ?? string.Empty;
            if (!string.IsNullOrEmpty(nameContains) &&
                objName.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            GameObject go = obj.TryCast<GameObject>() ?? obj.TryCast<Component>()?.gameObject;
            string objScene = go != null && go.scene.IsValid() ? go.scene.name : null;
            if (!string.IsNullOrEmpty(sceneFilter) &&
                (string.IsNullOrEmpty(objScene) || objScene.IndexOf(sceneFilter, StringComparison.OrdinalIgnoreCase) < 0))
            {
                continue;
            }

            totalMatched++;
            if (results.Count >= maxResults) continue;

            Behaviour beh = obj.TryCast<Behaviour>();
            Renderer rend = obj.TryCast<Renderer>();

            results.Add(new
            {
                name = objName,
                type = obj.GetType().FullName,
                path = go != null ? CoreDomain.GetTransformPath(go.transform) : objName,
                active = go != null && go.activeInHierarchy,
                enabled = beh != null ? (bool?)beh.enabled : (rend != null ? (bool?)rend.enabled : null),
                layer = go != null ? (int?)go.layer : null,
                layer_name = go != null ? LayerMask.LayerToName(go.layer) : null,
                scene = objScene,
                instance_id = obj.GetInstanceID()
            });
        }

        return new
        {
            op = "find_objects",
            type = targetType.FullName,
            total_found = found.Length,
            total_matched = totalMatched,
            returned = results.Count,
            objects = results
        };
    }

    private static object InspectGetMember(JsonObject body)
    {
        string typeName = body.GetString("type");
        string path = body.GetString("path");
        string sceneFilter = body.GetString("scene");
        int? instanceId = body.GetInt("instance_id");
        bool scanAll = body.GetBool("scan_all") ?? false;
        string memberPath = body.GetString("member");
        bool includeNonPublic = body.GetBool("include_non_public") ?? false;
        bool summaryMode = body.GetBool("summary") ?? false;
        string filterPattern = body.GetString("filter")?.Trim();
        int maxItems = Math.Clamp(body.GetInt("max_items") ?? 16, 0, 128);

        SplitImplicitMemberChain(ref typeName, ref memberPath);
        ResolveInspectRoot(typeName, path, sceneFilter, instanceId, scanAll, out object rootInstance, out Type rootType, out string targetLabel);

        if (string.IsNullOrWhiteSpace(memberPath))
        {
            if (summaryMode)
            {
                return BuildCompactObjectSummary(rootInstance, rootType, targetLabel);
            }
            return new
            {
                op = "get_member",
                target = targetLabel,
                target_type = rootType.FullName,
                include_non_public = includeNonPublic,
                filter = string.IsNullOrEmpty(filterPattern) ? null : filterPattern,
                members = SummarizeObjectMembers(rootInstance, rootType, includeNonPublic, maxItems, filterPattern)
            };
        }

        object current = rootInstance;
        Type currentType = rootType;
        var tokens = ParseMemberPath(memberPath);

        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            object next;
            Type nextType;

            if (tok.IsIndex)
            {
                if (!TryReadIndex(current, tok.IndexText, out next, out nextType))
                {
                    throw new MissingMemberException($"Index '[{tok.IndexText}]' failed on '{currentType?.FullName ?? "null"}' (path '{memberPath}').");
                }
            }
            else
            {
                if (!TryReadMember(current, currentType, tok.Name, out next, out nextType, out _, out _))
                {
                    string[] sugg = SuggestMembers(currentType, tok.Name, current == null);
                    throw new MemberNotFoundWithSuggestionsException(
                        $"Member '{tok.Name}' not found on '{currentType.FullName}' (path '{memberPath}').",
                        sugg);
                }
            }

            current = UnwrapIl2CppObject(next);
            bool isDestroyed = IsDestroyedUnityObject(current, out string destroyedLabel);
            if (current == null || isDestroyed)
            {
                if (i < tokens.Count - 1)
                {
                    return new
                    {
                        op = "get_member",
                        target = targetLabel,
                        member = memberPath,
                        stopped_at = tok.Raw,
                        value_type = nextType?.FullName,
                        is_destroyed = isDestroyed,
                        value = isDestroyed ? (object)destroyedLabel : null
                    };
                }
                return new
                {
                    op = "get_member",
                    target = targetLabel,
                    member = memberPath,
                    value_type = nextType?.FullName,
                    is_destroyed = isDestroyed,
                    value = isDestroyed ? (object)destroyedLabel : null
                };
            }
            currentType = current.GetType();
        }

        return new
        {
            op = "get_member",
            target = targetLabel,
            member = memberPath,
            value_type = currentType?.FullName,
            value = ToInspectValue(current, currentType, maxItems, depth: 0)
        };
    }

    private static void EnsureInspectWriteAllowed(Type rootType, Type currentType, object current, MemberInfo leafMember)
    {
        Assembly telemetryAsm = typeof(Plugin).Assembly;
        if (rootType?.Assembly == telemetryAsm
            || currentType?.Assembly == telemetryAsm
            || leafMember?.DeclaringType?.Assembly == telemetryAsm)
        {
            throw new UnauthorizedAccessException(
                "Mutating ODT-Telemetry internal fields/properties via core/inspect set_member is forbidden (prevents triple-gate self-escalation).");
        }

        if (current is BepInEx.Configuration.ConfigEntryBase ceb)
        {
            CoreDomain.EnsureConfigMutationAllowed(ceb.ConfigFile, ceb);
        }
        else if (current is BepInEx.Configuration.ConfigFile cf && ReferenceEquals(cf, Plugin.Instance?.Config))
        {
            throw new UnauthorizedAccessException(
                "Mutating ODT-Telemetry's ConfigFile directly via core/inspect set_member is forbidden.");
        }
    }

    private static object InspectSetMember(JsonObject body)
    {
        string typeName = body.GetString("type");
        string path = body.GetString("path");
        string sceneFilter = body.GetString("scene");
        int? instanceId = body.GetInt("instance_id");
        string memberPath = body.GetString("member");
        bool hasValue = body.TryGetNode("value", out JsonNode valueToken);

        if (string.IsNullOrWhiteSpace(memberPath))
            throw new ArgumentException("core/inspect set_member requires 'member'.");
        if (!hasValue)
            throw new ArgumentException("core/inspect set_member requires 'value'.");

        bool scanAll = body.GetBool("scan_all") ?? false;
        SplitImplicitMemberChain(ref typeName, ref memberPath);
        ResolveInspectRoot(typeName, path, sceneFilter, instanceId, scanAll, out object rootInstance, out Type rootType, out string targetLabel);

        EnsureInspectWriteAllowed(rootType, rootType, rootInstance, null);

        var tokens = ParseMemberPath(memberPath);
        if (tokens.Count == 0 || tokens[tokens.Count - 1].IsIndex)
            throw new ArgumentException("core/inspect set_member leaf segment must be a field or property name.");

        object current = rootInstance;
        Type currentType = rootType;
        var chain = new List<MemberHop>(Math.Max(0, tokens.Count - 1));

        for (int i = 0; i < tokens.Count - 1; i++)
        {
            var tok = tokens[i];
            object next;
            PropertyInfo hopProp = null;
            FieldInfo hopField = null;
            if (tok.IsIndex)
            {
                if (!TryReadIndex(current, tok.IndexText, out next, out _))
                    throw new MissingMemberException($"Index '[{tok.IndexText}]' failed on '{currentType.FullName}'.");
            }
            else if (!TryReadMember(current, currentType, tok.Name, out next, out _, out hopProp, out hopField))
            {
                throw new MemberNotFoundWithSuggestionsException(
                    $"Member '{tok.Name}' not found on '{currentType.FullName}'.",
                    SuggestMembers(currentType, tok.Name, current == null));
            }

            next = UnwrapIl2CppObject(next);
            if (next == null || IsDestroyedUnityObject(next, out _))
                throw new NullReferenceException($"Intermediate member '{tok.Raw}' in '{memberPath}' is null or destroyed.");

            chain.Add(new MemberHop
            {
                Name = tok.Raw,
                Parent = current,
                Property = hopProp,
                Field = hopField,
                Value = next
            });
            current = next;
            currentType = next.GetType();
            EnsureInspectWriteAllowed(rootType, currentType, current, null);
        }

        string leaf = tokens[tokens.Count - 1].Name;
        bool isTargetValueType = current != null && currentType.IsValueType;
        if (isTargetValueType) ValidateValueTypeWriteBackChain(chain, currentType, leaf);

        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (current == null ? BindingFlags.Static : BindingFlags.Instance | BindingFlags.Static);

        var prop = FindPropertyInHierarchy(currentType, leaf, flags);
        if (prop != null && prop.CanWrite && prop.GetIndexParameters().Length == 0)
        {
            EnsureInspectWriteAllowed(rootType, currentType, current, prop);
            object oldVal = prop.CanRead ? prop.GetValue(current) : null;
            object converted = CoreDomain.ConvertTokenToType(valueToken, prop.PropertyType);
            prop.SetValue(current, converted);
            if (isTargetValueType) WriteBackValueTypeChain(chain, current);
            object newVal = prop.CanRead ? prop.GetValue(current) : converted;
            EventBus.Emit("inspect_set_member", "core", new { target = targetLabel, member = memberPath });
            return new
            {
                op = "set_member",
                target = targetLabel,
                member = memberPath,
                member_type = prop.PropertyType.FullName,
                old_value = ToInspectValue(oldVal, prop.PropertyType, 8, 0),
                new_value = ToInspectValue(newVal, prop.PropertyType, 8, 0)
            };
        }

        var field = FindFieldInHierarchy(currentType, leaf, flags);
        if (field != null && !field.IsInitOnly && !field.IsLiteral)
        {
            EnsureInspectWriteAllowed(rootType, currentType, current, field);
            object oldVal = field.GetValue(current);
            object converted = CoreDomain.ConvertTokenToType(valueToken, field.FieldType);
            field.SetValue(current, converted);
            if (isTargetValueType) WriteBackValueTypeChain(chain, current);
            object newVal = field.GetValue(current);
            EventBus.Emit("inspect_set_member", "core", new { target = targetLabel, member = memberPath });
            return new
            {
                op = "set_member",
                target = targetLabel,
                member = memberPath,
                member_type = field.FieldType.FullName,
                old_value = ToInspectValue(oldVal, field.FieldType, 8, 0),
                new_value = ToInspectValue(newVal, field.FieldType, 8, 0)
            };
        }

        throw new MemberNotFoundWithSuggestionsException(
            $"Writable field or property '{leaf}' not found on '{currentType.FullName}'.",
            SuggestMembers(currentType, leaf, current == null));
    }

    // --- Path Parsing & Indexing ---

    private struct PathToken
    {
        public bool IsIndex;
        public string Name;
        public string IndexText;
        public string Raw;
    }

    private static List<PathToken> ParseMemberPath(string path)
    {
        var list = new List<PathToken>();
        if (string.IsNullOrWhiteSpace(path)) return list;
        int i = 0;
        int n = path.Length;
        while (i < n)
        {
            while (i < n && (path[i] == '.' || char.IsWhiteSpace(path[i]))) i++;
            if (i >= n) break;

            if (path[i] == '[')
            {
                int close = path.IndexOf(']', i + 1);
                if (close < 0)
                {
                    string rem = path.Substring(i + 1).Trim();
                    list.Add(new PathToken { IsIndex = true, IndexText = rem, Raw = "[" + rem + "]" });
                    break;
                }
                string inner = path.Substring(i + 1, close - i - 1).Trim();
                list.Add(new PathToken { IsIndex = true, IndexText = inner, Raw = "[" + inner + "]" });
                i = close + 1;
            }
            else
            {
                int start = i;
                while (i < n && path[i] != '.' && path[i] != '[') i++;
                string seg = path.Substring(start, i - start).Trim();
                if (seg.Length > 0)
                    list.Add(new PathToken { IsIndex = false, Name = seg, Raw = seg });
            }
        }
        return list;
    }

    private static bool TryReadIndex(object target, string rawIndex, out object value, out Type valueType)
    {
        value = null;
        valueType = null;
        if (target == null || string.IsNullOrWhiteSpace(rawIndex)) return false;

        string idx = rawIndex.Trim();
        bool quoted = (idx.Length >= 2 && ((idx[0] == '"' && idx[idx.Length - 1] == '"') || (idx[0] == '\'' && idx[idx.Length - 1] == '\'')));
        string unquoted = quoted ? idx.Substring(1, idx.Length - 2) : idx;

        if (target is IDictionary dict)
        {
            if (dict.Contains(unquoted))
            {
                value = dict[unquoted];
                valueType = value?.GetType() ?? typeof(object);
                return true;
            }
            if (!quoted && int.TryParse(unquoted, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intKey) && dict.Contains(intKey))
            {
                value = dict[intKey];
                valueType = value?.GetType() ?? typeof(object);
                return true;
            }
            // Fallback: match key by ToString()
            foreach (DictionaryEntry de in dict)
            {
                if (de.Key != null && string.Equals(de.Key.ToString(), unquoted, StringComparison.OrdinalIgnoreCase))
                {
                    value = de.Value;
                    valueType = value?.GetType() ?? typeof(object);
                    return true;
                }
            }
            return false;
        }

        if (!quoted && int.TryParse(unquoted, NumberStyles.Integer, CultureInfo.InvariantCulture, out int elemIdx) && elemIdx >= 0)
        {
            if (target is IList list)
            {
                if (elemIdx >= list.Count) return false;
                value = list[elemIdx];
                valueType = value?.GetType() ?? typeof(object);
                return true;
            }
            if (target is IEnumerable seq && !(target is string))
            {
                if (elemIdx > 10000) return false;
                int cur = 0;
                foreach (var item in seq)
                {
                    if (cur == elemIdx)
                    {
                        value = UnwrapIl2CppObject(item);
                        valueType = value?.GetType() ?? typeof(object);
                        return true;
                    }
                    if (++cur > 10000) break;
                }
            }
            if (target is Il2CppSystem.Array ilArr)
            {
                if (elemIdx >= ilArr.Length) return false;
                value = UnwrapIl2CppObject(ilArr.GetValue(elemIdx));
                valueType = value?.GetType() ?? typeof(object);
                return true;
            }
        }

        // IL2CPP generic collections (Il2CppSystem.Collections.Generic.List<T>, Dictionary<K,V>, HashSet<T>, etc.)
        if (TryReadIl2CppCollectionIndex(target, unquoted, quoted, out value, out valueType))
        {
            return true;
        }

        return false;
    }

    private static bool TryReadIl2CppCollectionIndex(object target, string unquoted, bool quoted, out object value, out Type valueType)
    {
        value = null;
        valueType = null;
        if (target == null) return false;

        Type t = target.GetType();
        const BindingFlags pubInst = BindingFlags.Public | BindingFlags.Instance;

        // 1. Direct Item[index] property (covers Il2CppSystem.Collections.Generic.List<T>, Dictionary<K,V>, Il2CppArrayBase<T>)
        try
        {
            foreach (var p in t.GetProperties(pubInst))
            {
                if (!p.CanRead || p.Name != "Item") continue;
                var idxParams = p.GetIndexParameters();
                if (idxParams.Length != 1) continue;
                Type keyType = idxParams[0].ParameterType;

                if (keyType == typeof(int) && !quoted &&
                    int.TryParse(unquoted, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                {
                    if (idx < 0) return false;
                    int? count = TryGetEnumerableCount(target);
                    if (count.HasValue && idx >= count.Value) return false;
                    value = UnwrapIl2CppObject(p.GetValue(target, new object[] { idx }));
                    valueType = value?.GetType() ?? p.PropertyType;
                    return true;
                }

                if (keyType == typeof(string))
                {
                    var containsKey = t.GetMethod("ContainsKey", pubInst, null, new[] { typeof(string) }, null);
                    if (containsKey != null && containsKey.Invoke(target, new object[] { unquoted }) is bool has && !has)
                        continue;
                    value = UnwrapIl2CppObject(p.GetValue(target, new object[] { unquoted }));
                    valueType = value?.GetType() ?? p.PropertyType;
                    return true;
                }

                if (TryConvertIndexKey(unquoted, keyType, out object typedKey))
                {
                    var containsKey = t.GetMethod("ContainsKey", pubInst, null, new[] { keyType }, null);
                    if (containsKey != null && containsKey.Invoke(target, new object[] { typedKey }) is bool has && !has)
                        continue;
                    value = UnwrapIl2CppObject(p.GetValue(target, new object[] { typedKey }));
                    valueType = value?.GetType() ?? p.PropertyType;
                    return true;
                }
            }
        }
        catch { }

        // 2. Duck-typed GetEnumerator() traversal (Il2CppSystem.Collections.Generic.Dictionary/HashSet/Queue/Stack)
        if (TryGetDuckEnumerator(target, out object enumerator, out MethodInfo moveNext, out PropertyInfo currentProp))
        {
            try
            {
                int targetIdx = -1;
                bool wantInt = !quoted && int.TryParse(unquoted, NumberStyles.Integer, CultureInfo.InvariantCulture, out targetIdx) && targetIdx >= 0 && targetIdx <= 10000;
                int cur = 0;
                while (cur <= 10000 && moveNext.Invoke(enumerator, null) is bool moved && moved)
                {
                    object item = currentProp.GetValue(enumerator);
                    if (item != null && TryReadKeyValuePair(item, out object k, out object v))
                    {
                        if (k != null && string.Equals(k.ToString(), unquoted, StringComparison.OrdinalIgnoreCase))
                        {
                            value = UnwrapIl2CppObject(v);
                            valueType = value?.GetType() ?? typeof(object);
                            return true;
                        }
                    }
                    else if (wantInt && cur == targetIdx)
                    {
                        value = UnwrapIl2CppObject(item);
                        valueType = value?.GetType() ?? typeof(object);
                        return true;
                    }
                    cur++;
                }
            }
            catch { }
            finally
            {
                if (enumerator is IDisposable disp) { try { disp.Dispose(); } catch { } }
            }
        }

        return false;
    }

    private static bool TryConvertIndexKey(string raw, Type keyType, out object converted)
    {
        converted = null;
        if (keyType == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32)) { converted = i32; return true; }
        if (keyType == typeof(long) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64)) { converted = i64; return true; }
        if (keyType == typeof(uint) && uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u32)) { converted = u32; return true; }
        if (keyType.IsEnum)
        {
            try { converted = Enum.Parse(keyType, raw, ignoreCase: true); return true; } catch { }
        }
        return false;
    }

    private static bool TryGetDuckEnumerator(object target, out object enumerator, out MethodInfo moveNext, out PropertyInfo currentProp)
    {
        enumerator = null;
        moveNext = null;
        currentProp = null;
        if (target == null || target is string) return false;
        try
        {
            var getEnum = target.GetType().GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (getEnum == null) return false;
            enumerator = getEnum.Invoke(target, null);
            if (enumerator == null) return false;
            Type et = enumerator.GetType();
            moveNext = et.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            currentProp = et.GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
            return moveNext != null && currentProp != null && currentProp.CanRead;
        }
        catch
        {
            enumerator = null;
            moveNext = null;
            currentProp = null;
            return false;
        }
    }

    private static bool TryReadKeyValuePair(object item, out object key, out object value)
    {
        key = null;
        value = null;
        if (item == null) return false;
        Type it = item.GetType();
        if (!it.Name.StartsWith("KeyValuePair`2", StringComparison.Ordinal)) return false;
        var kp = it.GetProperty("Key", BindingFlags.Public | BindingFlags.Instance);
        var vp = it.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
        if (kp == null || vp == null) return false;
        key = kp.GetValue(item);
        value = vp.GetValue(item);
        return true;
    }

    internal static object UnwrapIl2CppObject(object val)
    {
        if (val is not Il2CppObjectBase ilObj) return val;
        if (val is Il2CppSystem.ValueType) return val;
        try
        {
            IntPtr ptr = ilObj.Pointer;
            if (ptr == IntPtr.Zero) return val;
            IntPtr klass = IL2CPP.il2cpp_object_get_class(ptr);
            if (klass == IntPtr.Zero || IL2CPP.il2cpp_class_is_valuetype(klass)) return val;
            var unwrapped = Il2CppObjectPool.Get<Il2CppObjectBase>(ptr);
            if (unwrapped != null && unwrapped.GetType() != val.GetType() && val.GetType().IsAssignableFrom(unwrapped.GetType()))
            {
                return unwrapped;
            }
        }
        catch { }
        return val;
    }

    // --- Root Resolution ---

    /// <summary>
    /// Allows CLI callers to pass dotted chains like "UnityEngine.Camera.main.farClipPlane"
    /// (which naive LastIndexOf('.') splits into type="UnityEngine.Camera.main", member="farClipPlane")
    /// by peeling trailing segments off typeName onto memberPath until a valid Type resolves.
    /// </summary>
    private static void SplitImplicitMemberChain(ref string typeName, ref string memberPath)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return;

        // SPT 5.0 live shorthands: @ue, @ue[N], @camera, @optic, @player, @gameworld, @host
        if (typeName.StartsWith("@", StringComparison.Ordinal))
        {
            // Keep @ue[N] tab index attached to the root alias before peeling any trailing .member or [idx]
            int scanFrom = 1;
            if (typeName.StartsWith("@ue[", StringComparison.OrdinalIgnoreCase))
            {
                int close = typeName.IndexOf(']', 4);
                if (close > 4) scanFrom = close + 1;
            }
            int sep = scanFrom < typeName.Length ? typeName.IndexOfAny(new[] { '.', '[' }, scanFrom) : -1;
            if (sep > 1)
            {
                string rootAlias = typeName.Substring(0, sep);
                string rest = typeName[sep] == '.' ? typeName.Substring(sep + 1) : typeName.Substring(sep);
                typeName = rootAlias;
                memberPath = string.IsNullOrEmpty(memberPath) ? rest : (rest + "." + memberPath);
            }
            return;
        }

        if (CoreDomain.ResolveType(typeName) != null) return;

        // If CLI naively split a namespaced type like "EFT.Player" -> type="EFT", member="Player"
        // (or "EFT.Weather.WeatherController.Instance" -> type="EFT.Weather.WeatherController", member="Instance"),
        // try rejoining leading segments of memberPath onto typeName before peeling backward.
        if (!string.IsNullOrEmpty(memberPath))
        {
            string combined = typeName + "." + memberPath;
            if (CoreDomain.ResolveType(combined) != null)
            {
                typeName = combined;
                memberPath = string.Empty;
                return;
            }

            string probeType = typeName;
            string remaining = memberPath;
            while (!string.IsNullOrEmpty(remaining))
            {
                int sep = remaining.IndexOfAny(new[] { '.', '[' });
                if (sep == 0) break;
                string head = sep > 0 ? remaining.Substring(0, sep) : remaining;
                string tail = sep > 0 ? (remaining[sep] == '.' ? remaining.Substring(sep + 1) : remaining.Substring(sep)) : string.Empty;
                probeType = probeType + "." + head;
                remaining = tail;
                if (CoreDomain.ResolveType(probeType) != null)
                {
                    typeName = probeType;
                    memberPath = remaining;
                    return;
                }
            }
        }

        string candidateType = typeName;
        string prefixMember = memberPath ?? string.Empty;
        while (true)
        {
            int dot = candidateType.LastIndexOf('.');
            if (dot <= 0) break;
            string seg = candidateType.Substring(dot + 1);
            candidateType = candidateType.Substring(0, dot);
            prefixMember = string.IsNullOrEmpty(prefixMember) ? seg : (seg + "." + prefixMember);
            if (CoreDomain.ResolveType(candidateType) != null)
            {
                typeName = candidateType;
                memberPath = prefixMember;
                return;
            }
        }
    }

    private static bool TryResolveShorthand(string alias, out object instance, out Type type, out string label)
    {
        instance = null;
        type = null;
        label = null;
        if (string.IsNullOrWhiteSpace(alias) || alias[0] != '@') return false;

        string key = alias.Trim().ToLowerInvariant();
        if (key == "@camera" || key == "@cam")
        {
            Camera cam = null;
            try { if (CameraManager.Exist && CameraManager.Instance != null) cam = CameraManager.Instance.Camera; } catch { }
            if (cam == null) cam = Camera.main;
            if (cam == null)
            {
                var all = Camera.allCameras;
                if (all != null && all.Length > 0) cam = all[0];
            }
            if (cam == null) throw new KeyNotFoundException("@camera could not find an active Unity Camera.");
            instance = cam;
            type = cam.GetType();
            label = $"@camera({cam.name})";
            return true;
        }
        if (key == "@optic")
        {
            Camera cam = null;
            try { if (CameraManager.Exist && CameraManager.Instance?.OpticCameraManager != null) cam = CameraManager.Instance.OpticCameraManager.Camera; } catch { }
            if (cam == null) throw new KeyNotFoundException("@optic camera is not currently instantiated.");
            instance = cam;
            type = cam.GetType();
            label = $"@optic({cam.name})";
            return true;
        }
        if (key == "@player")
        {
            var mp = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;
            if (mp == null) throw new KeyNotFoundException("@player is null (not currently in raid/hideout).");
            instance = mp;
            type = mp.GetType();
            label = $"@player({mp.Profile?.Nickname ?? mp.name})";
            return true;
        }
        if (key == "@gameworld" || key == "@gw")
        {
            var gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (gw == null) throw new KeyNotFoundException("@gameworld is not currently instantiated.");
            instance = gw;
            type = gw.GetType();
            label = $"@gameworld({gw.LocationId ?? gw.GetType().Name})";
            return true;
        }
        if (key == "@ue" || key == "@inspector" || (key.StartsWith("@ue[", StringComparison.Ordinal) && key.EndsWith("]", StringComparison.Ordinal)))
        {
            int? tabIdx = null;
            if (key.StartsWith("@ue[", StringComparison.Ordinal))
            {
                string inner = key.Substring(4, key.Length - 5).Trim();
                if (!int.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedIdx) || parsedIdx < 0)
                    throw new ArgumentException($"Invalid UnityExplorer tab index in '{alias}'. Expected '@ue[0]', '@ue[1]', etc.");
                tabIdx = parsedIdx;
            }
            if (!UnityExplorerBridgeDomain.TryGetInspectorTargetByIndex(tabIdx, out instance, out type, out label))
                throw new KeyNotFoundException($"{alias} has no matching UnityExplorerXDX Inspector tab (or UnityExplorerXDX is not loaded). Open/select an object in F7 first.");
            return true;
        }
        if (key == "@host")
        {
            var host = Plugin.HostObject;
            if (host == null) throw new KeyNotFoundException("@host GameObject is not available.");
            instance = host;
            type = host.GetType();
            label = $"@host({host.name})";
            return true;
        }

        throw new ArgumentException($"Unknown inspect shorthand '{alias}'. Supported: @ue, @camera, @optic, @player, @gameworld, @host.");
    }

    private static void ResolveInspectRoot(
        string typeName,
        string path,
        string sceneFilter,
        int? instanceId,
        bool scanAll,
        out object instance,
        out Type type,
        out string label)
    {
        if (!string.IsNullOrWhiteSpace(typeName) && typeName[0] == '@' &&
            TryResolveShorthand(typeName, out instance, out type, out label))
        {
            return;
        }

        Type resolvedType = !string.IsNullOrWhiteSpace(typeName) ? CoreDomain.ResolveType(typeName) : null;
        if (!string.IsNullOrWhiteSpace(typeName) && resolvedType == null)
            throw new TypeLoadException($"Type '{typeName}' could not be resolved.");

        if (instanceId.HasValue)
        {
            Type searchType = (resolvedType != null && typeof(UnityEngine.Object).IsAssignableFrom(resolvedType))
                ? resolvedType
                : typeof(UnityEngine.Object);
            if (searchType == typeof(UnityEngine.Object) && !scanAll)
            {
                throw new ArgumentException("instance_id lookup requires a concrete UnityEngine.Object 'type' (e.g. GameObject, Camera) or explicit 'scan_all': true to avoid scanning every loaded Unity object.");
            }
            var il2cppSearch = Il2CppType.From(searchType, throwOnFailure: false)
                ?? throw new ArgumentException($"Type '{searchType.FullName}' is not registered in IL2CPP.");
            UnityEngine.Object hit = null;
            foreach (var obj in Resources.FindObjectsOfTypeAll(il2cppSearch))
            {
                if (obj != null && obj.GetInstanceID() == instanceId.Value)
                {
                    hit = obj;
                    break;
                }
            }
            if (hit == null)
                throw new KeyNotFoundException($"UnityEngine.Object with instance_id {instanceId.Value} not found.");
            instance = hit;
            type = hit.GetType();
            label = $"{type.Name}#{instanceId.Value}({hit.name})";
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            if (resolvedType == null)
                throw new ArgumentException("core/inspect requires 'type', 'path', or 'instance_id'.");
            instance = null;
            type = resolvedType;
            label = resolvedType.FullName;
            return;
        }

        GameObject go = FindGameObjectByPath(path, sceneFilter);
        if (go == null)
            throw new KeyNotFoundException($"GameObject at path '{path}' not found" + (!string.IsNullOrEmpty(sceneFilter) ? $" in scene '{sceneFilter}'." : "."));

        if (resolvedType == null || resolvedType == typeof(GameObject))
        {
            instance = go;
            type = typeof(GameObject);
            label = CoreDomain.GetTransformPath(go.transform);
            return;
        }

        if (typeof(Component).IsAssignableFrom(resolvedType))
        {
            var il2cppCompType = Il2CppType.From(resolvedType, throwOnFailure: false)
                ?? throw new ArgumentException($"Component type '{resolvedType.FullName}' is not registered in IL2CPP.");
            var comp = go.GetComponent(il2cppCompType);
            if (comp == null)
                throw new KeyNotFoundException($"Component '{resolvedType.FullName}' not found on GameObject '{path}'.");
            instance = comp;
            type = comp.GetType();
            label = $"{CoreDomain.GetTransformPath(go.transform)}::{type.Name}";
            return;
        }

        throw new ArgumentException($"Type '{resolvedType.FullName}' is not a Component or GameObject (cannot look up on path '{path}').");
    }

    private static GameObject FindGameObjectByPath(string path, string sceneFilter)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        if (string.IsNullOrEmpty(sceneFilter))
        {
            var direct = GameObject.Find(path);
            if (direct != null) return direct;
        }

        string normalized = path.Trim('/');
        if (normalized.Length == 0) return null;

        int slashIdx = normalized.IndexOf('/');
        string rootName = slashIdx >= 0 ? normalized.Substring(0, slashIdx) : normalized;
        string childPath = slashIdx >= 0 ? normalized.Substring(slashIdx + 1) : null;

        int sceneCount = SceneManager.sceneCount;
        for (int i = 0; i < sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (!string.IsNullOrEmpty(sceneFilter) &&
                scene.name.IndexOf(sceneFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            var hit = FindInSceneByPath(scene, rootName, childPath);
            if (hit != null) return hit;
        }

        if (string.IsNullOrEmpty(sceneFilter) ||
            "DontDestroyOnLoad".IndexOf(sceneFilter, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var mgr = Plugin.HostObject;
            if (mgr != null && mgr.scene.IsValid())
            {
                var ddolHit = FindInSceneByPath(mgr.scene, rootName, childPath);
                if (ddolHit != null) return ddolHit;
            }
        }

        return null;
    }

    private static GameObject FindInSceneByPath(Scene scene, string rootName, string childPath)
    {
        if (!scene.IsValid() || !scene.isLoaded) return null;
        var rootsBuffer = scene.GetRootGameObjects();
        if (rootsBuffer == null) return null;

        for (int i = 0; i < rootsBuffer.Length; i++)
        {
            var root = rootsBuffer[i];
            if (root == null || !string.Equals(root.name, rootName, StringComparison.Ordinal)) continue;
            if (childPath == null) return root;
            Transform child = root.transform.Find(childPath);
            if (child != null) return child.gameObject;
        }

        string[] segments = childPath != null ? childPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries) : null;
        for (int i = 0; i < rootsBuffer.Length; i++)
        {
            var root = rootsBuffer[i];
            if (root == null || !string.Equals(root.name, rootName, StringComparison.OrdinalIgnoreCase)) continue;
            if (segments == null || segments.Length == 0) return root;

            Transform cur = root.transform;
            for (int s = 0; s < segments.Length && cur != null; s++)
            {
                Transform next = cur.Find(segments[s]);
                if (next == null)
                {
                    int childCount = cur.childCount;
                    for (int c = 0; c < childCount; c++)
                    {
                        var candidate = cur.GetChild(c);
                        if (string.Equals(candidate.name, segments[s], StringComparison.OrdinalIgnoreCase))
                        {
                            next = candidate;
                            break;
                        }
                    }
                }
                cur = next;
            }
            if (cur != null) return cur.gameObject;
        }
        return null;
    }

    // --- Reflection & Formatting Helpers ---

    private static bool IsDestroyedUnityObject(object o, out string label)
    {
        label = null;
        if (o is UnityEngine.Object uo && !ReferenceEquals(uo, null) && uo == null)
        {
            label = $"<destroyed {o.GetType().Name}>";
            return true;
        }
        return false;
    }

    private static bool TryReadMember(
        object instance,
        Type type,
        string name,
        out object value,
        out Type valueType,
        out PropertyInfo matchedProperty,
        out FieldInfo matchedField)
    {
        value = null;
        valueType = null;
        matchedProperty = null;
        matchedField = null;
        if (type == null || string.IsNullOrEmpty(name)) return false;

        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (instance == null ? BindingFlags.Static : BindingFlags.Instance | BindingFlags.Static);

        var prop = FindPropertyInHierarchy(type, name, flags);
        if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0)
        {
            matchedProperty = prop;
            valueType = prop.PropertyType;
            value = prop.GetValue(instance);
            return true;
        }

        var field = FindFieldInHierarchy(type, name, flags);
        if (field != null)
        {
            matchedField = field;
            valueType = field.FieldType;
            value = field.GetValue(instance);
            return true;
        }

        return false;
    }

    private static PropertyInfo FindPropertyInHierarchy(Type type, string name, BindingFlags flags)
    {
        for (Type cur = type; cur != null; cur = cur.BaseType)
        {
            var props = cur.GetProperties(flags | BindingFlags.DeclaredOnly);
            for (int i = 0; i < props.Length; i++)
            {
                var p = props[i];
                if (p.Name == name && p.GetIndexParameters().Length == 0) return p;
            }
        }
        return null;
    }

    private static FieldInfo FindFieldInHierarchy(Type type, string name, BindingFlags flags)
    {
        for (Type cur = type; cur != null; cur = cur.BaseType)
        {
            var field = cur.GetField(name, flags | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        return null;
    }

    private static string[] SuggestMembers(Type type, string query, bool staticOnly)
    {
        if (type == null) return Array.Empty<string>();
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (staticOnly ? BindingFlags.Static : BindingFlags.Instance | BindingFlags.Static);
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (var f in cur.GetFields(flags | BindingFlags.DeclaredOnly))
                    if (!f.Name.StartsWith("<", StringComparison.Ordinal)) names.Add(f.Name);
                foreach (var p in cur.GetProperties(flags | BindingFlags.DeclaredOnly))
                    if (p.GetIndexParameters().Length == 0) names.Add(p.Name);
            }
        }
        catch { }

        string q = (query ?? string.Empty).TrimStart('_').ToLowerInvariant();
        return names
            .OrderByDescending(n =>
            {
                string nl = n.TrimStart('_').ToLowerInvariant();
                if (nl == q) return 100;
                if (nl.StartsWith(q, StringComparison.Ordinal)) return 50;
                if (q.Length >= 2 && nl.IndexOf(q, StringComparison.Ordinal) >= 0) return 25;
                return 0;
            })
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static bool IsCloningUnityAssetProperty(object instance, string propName)
    {
        if (instance == null) return false;
        if (instance is Il2CppObjectBase ilObj)
        {
            if (ilObj.TryCast<Renderer>() != null && (propName == "material" || propName == "materials")) return true;
            if (ilObj.TryCast<MeshFilter>() != null && propName == "mesh") return true;
            if (ilObj.TryCast<Collider>() != null && propName == "material") return true;
            return false;
        }
        if (instance is Renderer && (propName == "material" || propName == "materials")) return true;
        if (instance is MeshFilter && propName == "mesh") return true;
        if (instance is Collider && propName == "material") return true;
        return false;
    }

    private static object BuildCompactObjectSummary(object instance, Type type, string label)
    {
        int? il2cppSize = null;
        string il2cppClass = null;
        if (instance is Il2CppObjectBase ilObj && ilObj.Pointer != IntPtr.Zero)
        {
            try
            {
                IntPtr klass = IL2CPP.il2cpp_object_get_class(ilObj.Pointer);
                if (klass != IntPtr.Zero)
                {
                    il2cppSize = IL2CPP.il2cpp_class_instance_size(klass);
                    string ns = IL2CPP.il2cpp_class_get_namespace_(klass);
                    string nm = IL2CPP.il2cpp_class_get_name_(klass);
                    il2cppClass = string.IsNullOrEmpty(ns) ? nm : $"{ns}.{nm}";
                }
            }
            catch { }
        }

        GameObject go = instance is Il2CppObjectBase ilInst
            ? (ilInst.TryCast<GameObject>() ?? ilInst.TryCast<Component>()?.gameObject)
            : (instance as GameObject ?? (instance as Component)?.gameObject);
        if (go != null)
        {
            var comps = new List<object>();
            try
            {
                var compArr = go.GetComponents<Component>();
                if (compArr != null)
                {
                    for (int i = 0; i < compArr.Length && i < 64; i++)
                    {
                        var comp = compArr[i];
                        if (comp == null) continue;
                        object unwrapped = UnwrapIl2CppObject(comp);
                        Behaviour b = unwrapped as Behaviour ?? comp as Behaviour;
                        Renderer r = unwrapped as Renderer ?? comp as Renderer;
                        comps.Add(new
                        {
                            type = unwrapped.GetType().FullName,
                            enabled = b != null ? (bool?)b.enabled : (r != null ? (bool?)r.enabled : null)
                        });
                    }
                }
            }
            catch { }

            Transform tr = go.transform;
            return new
            {
                op = "summary",
                target = label,
                target_type = type?.FullName,
                il2cpp_class = il2cppClass,
                il2cpp_instance_size = il2cppSize,
                game_object = go.name,
                path = CoreDomain.GetTransformPath(tr),
                scene = go.scene.IsValid() ? go.scene.name : null,
                active_self = go.activeSelf,
                active_in_hierarchy = go.activeInHierarchy,
                layer = go.layer,
                layer_name = LayerMask.LayerToName(go.layer),
                instance_id = (instance as UnityEngine.Object)?.GetInstanceID() ?? go.GetInstanceID(),
                child_count = tr != null ? tr.childCount : 0,
                position = tr != null ? CoreDomain.ToJsonSafeValue(tr.position) : null,
                rotation_euler = tr != null ? CoreDomain.ToJsonSafeValue(tr.eulerAngles) : null,
                components_count = comps.Count,
                components = comps
            };
        }

        return new
        {
            op = "summary",
            target = label,
            target_type = type?.FullName,
            il2cpp_class = il2cppClass,
            il2cpp_instance_size = il2cppSize,
            is_static_type = instance == null,
            preview = instance != null ? ToInspectValue(instance, type, 12, 0) : null
        };
    }

    private static Dictionary<string, object> SummarizeObjectMembers(object instance, Type type, bool includeNonPublic, int maxItems, string filterPattern = null)
    {
        var dict = new Dictionary<string, object>(StringComparer.Ordinal);
        BindingFlags flags = BindingFlags.Public | (includeNonPublic ? BindingFlags.NonPublic : 0) |
            (instance == null ? BindingFlags.Static : BindingFlags.Instance);
        int fieldCap = includeNonPublic ? 128 : 64;
        int totalCap = includeNonPublic ? 192 : 96;

        System.Text.RegularExpressions.Regex filterRx = null;
        if (!string.IsNullOrWhiteSpace(filterPattern))
        {
            try { filterRx = new System.Text.RegularExpressions.Regex(filterPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
            catch { filterRx = null; }
        }
        bool MatchesFilter(string memberName)
        {
            if (string.IsNullOrWhiteSpace(filterPattern)) return true;
            if (filterRx != null) return filterRx.IsMatch(memberName);
            return memberName.IndexOf(filterPattern, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        for (Type cur = type; cur != null && cur != typeof(object) && cur != typeof(MonoBehaviour); cur = cur.BaseType)
        {
            foreach (var f in cur.GetFields(flags | BindingFlags.DeclaredOnly))
            {
                if (dict.Count >= fieldCap) break;
                if (f.Name.StartsWith("<", StringComparison.Ordinal) || dict.ContainsKey(f.Name) || !MatchesFilter(f.Name)) continue;
                try { dict[f.Name] = ToInspectValue(f.GetValue(instance), f.FieldType, maxItems, 1); }
                catch (Exception ex) { dict[f.Name] = $"<error: {ex.Message}>"; }
            }
        }

        for (Type cur = type; cur != null && cur != typeof(object) && cur != typeof(MonoBehaviour); cur = cur.BaseType)
        {
            foreach (var p in cur.GetProperties(flags | BindingFlags.DeclaredOnly))
            {
                if (dict.Count >= totalCap) break;
                if (!p.CanRead || p.GetIndexParameters().Length != 0 || dict.ContainsKey(p.Name) || !MatchesFilter(p.Name)) continue;
                if (IsCloningUnityAssetProperty(instance, p.Name))
                {
                    dict[p.Name] = "<skipped: clones asset; inspect shared*>";
                    continue;
                }
                try { dict[p.Name] = ToInspectValue(p.GetValue(instance), p.PropertyType, maxItems, 1); }
                catch (Exception ex) { dict[p.Name] = $"<error: {ex.Message}>"; }
            }
        }
        return dict;
    }

    internal static bool TryResolveTargetObject(JsonObject body, out object target, out Type targetType, out string label)
    {
        target = null;
        targetType = null;
        label = null;
        if (body == null) return false;

        string typeName = body.GetString("type");
        string path = body.GetString("path");
        string sceneFilter = body.GetString("scene");
        int? instanceId = body.GetInt("instance_id");
        bool scanAll = body.GetBool("scan_all") ?? false;
        string memberPath = body.GetString("member");

        if (string.IsNullOrWhiteSpace(typeName) && string.IsNullOrWhiteSpace(path) && !instanceId.HasValue)
            return false;

        SplitImplicitMemberChain(ref typeName, ref memberPath);
        ResolveInspectRoot(typeName, path, sceneFilter, instanceId, scanAll, out object current, out Type currentType, out string rootLabel);

        if (string.IsNullOrWhiteSpace(memberPath))
        {
            target = current;
            targetType = currentType;
            label = rootLabel;
            return true;
        }

        var tokens = ParseMemberPath(memberPath);
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            object next;
            Type nextType;
            if (tok.IsIndex)
            {
                if (!TryReadIndex(current, tok.IndexText, out next, out nextType))
                    throw new MissingMemberException($"Index '[{tok.IndexText}]' failed on '{currentType?.FullName ?? "null"}' (path '{memberPath}').");
            }
            else if (!TryReadMember(current, currentType, tok.Name, out next, out nextType, out _, out _))
            {
                throw new MemberNotFoundWithSuggestionsException(
                    $"Member '{tok.Name}' not found on '{currentType.FullName}' (path '{memberPath}').",
                    SuggestMembers(currentType, tok.Name, current == null));
            }

            current = UnwrapIl2CppObject(next);
            if (current == null || IsDestroyedUnityObject(current, out _))
            {
                target = null;
                targetType = nextType;
                label = $"{rootLabel}.{memberPath}";
                return true;
            }
            currentType = current.GetType();
        }

        target = current;
        targetType = currentType;
        label = $"{rootLabel}.{memberPath}";
        return true;
    }

    internal static object ToInspectValue(object val, Type declaredType, int maxItems, int depth)
    {
        if (val == null) return null;
        val = UnwrapIl2CppObject(val);
        if (IsDestroyedUnityObject(val, out string destroyedLabel)) return destroyedLabel;

        Type t = val.GetType();
        if (t.IsPrimitive || val is string || val is decimal || t.IsEnum ||
            val is Vector2 || val is Vector3 || val is Vector4 || val is Quaternion ||
            val is Color || val is Bounds || val is LayerMask || val is UnityEngine.Object)
        {
            return CoreDomain.ToJsonSafeValue(val, declaredType);
        }

        if (depth <= 1 && maxItems > 0)
        {
            if (val is IDictionary dict)
            {
                var items = new List<object>();
                int n = 0;
                foreach (DictionaryEntry de in dict)
                {
                    if (n >= maxItems) break;
                    items.Add(new
                    {
                        key = ToInspectValue(de.Key, de.Key?.GetType(), 0, depth + 1),
                        value = ToInspectValue(de.Value, de.Value?.GetType(), 0, depth + 1)
                    });
                    n++;
                }
                return new { type = t.Name, count = dict.Count, items };
            }
            if (val is IEnumerable seq)
            {
                int? knownCount = val is ICollection col ? col.Count : TryGetEnumerableCount(val);
                var items = new List<object>();
                int n = 0;
                try
                {
                    foreach (var item in seq)
                    {
                        if (n >= maxItems) break;
                        items.Add(ToInspectValue(item, item?.GetType(), 0, depth + 1));
                        n++;
                    }
                }
                catch { }
                return new { type = t.Name, count = knownCount ?? items.Count, truncated = knownCount.HasValue && knownCount.Value > items.Count, items };
            }
            if (val is Il2CppSystem.Array ilArr)
            {
                int total = ilArr.Length;
                int take = Math.Min(total, maxItems);
                var items = new List<object>(take);
                for (int i = 0; i < take; i++)
                {
                    object elem = null;
                    try { elem = ilArr.GetValue(i); } catch { }
                    items.Add(ToInspectValue(elem, elem?.GetType(), 0, depth + 1));
                }
                return new { type = t.Name, count = total, truncated = total > items.Count, items };
            }
            if (val is Il2CppObjectBase &&
                TryGetDuckEnumerator(val, out object enumerator, out MethodInfo moveNext, out PropertyInfo currentProp))
            {
                int? knownCount = TryGetEnumerableCount(val);
                var items = new List<object>();
                int n = 0;
                try
                {
                    while (n < maxItems && moveNext.Invoke(enumerator, null) is bool moved && moved)
                    {
                        object item = currentProp.GetValue(enumerator);
                        if (item != null && TryReadKeyValuePair(item, out object k, out object v))
                        {
                            items.Add(new
                            {
                                key = ToInspectValue(k, k?.GetType(), 0, depth + 1),
                                value = ToInspectValue(v, v?.GetType(), 0, depth + 1)
                            });
                        }
                        else
                        {
                            items.Add(ToInspectValue(item, item?.GetType(), 0, depth + 1));
                        }
                        n++;
                    }
                }
                catch { }
                finally
                {
                    if (enumerator is IDisposable disp) { try { disp.Dispose(); } catch { } }
                }
                return new { type = t.Name, count = knownCount ?? items.Count, truncated = knownCount.HasValue && knownCount.Value > items.Count, items };
            }
        }

        return CoreDomain.ToJsonSafeValue(val, declaredType);
    }

    private static int? TryGetEnumerableCount(object val)
    {
        try
        {
            var t = val.GetType();
            var prop = t.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance)
                ?? t.GetProperty("Length", BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0 && prop.PropertyType == typeof(int))
                return (int)prop.GetValue(val);
        }
        catch { }
        return null;
    }

    private static void ValidateValueTypeWriteBackChain(List<MemberHop> chain, Type leafOwnerType, string leafName)
    {
        if (chain.Count == 0)
            throw new InvalidOperationException($"Cannot set '{leafName}' on value type '{leafOwnerType.FullName}' without a writable parent container.");
        for (int k = chain.Count - 1; k >= 0; k--)
        {
            var hop = chain[k];
            bool canWrite = (hop.Property != null && hop.Property.CanWrite && hop.Property.GetIndexParameters().Length == 0)
                || (hop.Field != null && !hop.Field.IsInitOnly && !hop.Field.IsLiteral);
            if (!canWrite)
                throw new InvalidOperationException($"Cannot set '{leafName}' on nested value type '{leafOwnerType.FullName}' because parent member '{hop.Name}' is read-only.");
            if (hop.Parent == null || !hop.Parent.GetType().IsValueType) return;
        }
        throw new InvalidOperationException($"Cannot propagate value-type mutation for '{leafName}' because the root target is a value type.");
    }

    private static void WriteBackValueTypeChain(List<MemberHop> chain, object mutatedLeafOwner)
    {
        object valToWrite = mutatedLeafOwner;
        for (int k = chain.Count - 1; k >= 0; k--)
        {
            var hop = chain[k];
            if (hop.Property != null) hop.Property.SetValue(hop.Parent, valToWrite);
            else if (hop.Field != null) hop.Field.SetValue(hop.Parent, valToWrite);
            if (hop.Parent == null || !hop.Parent.GetType().IsValueType) break;
            valToWrite = hop.Parent;
        }
    }
}
