using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using OdtTelemetry.Config;
using OdtTelemetry.Core;

namespace OdtTelemetry.Domains;

// Soft-coupled reflection bridge to Sinai/XDX UnityExplorerXDX (zero compile-time dependency).
// - Snapshot `ue`: UI visibility, open Inspector tabs, active MouseInspector state, UnityExplorer hooks, REPL availability.
// - Action `ue/eval`: Triple-gated live C# REPL evaluation via UnityExplorer.CSConsole.ConsoleController._evaluator.
// - Action `ue/inspect`: Open any LiveInspector target (@camera, @player, @gameworld, type+path, instance_id, member) in UE Inspector.
// - Action `ue/hooks`: List, toggle, or delete active UnityExplorer HookList entries.
// - Action `ue/ui`: Toggle UnityExplorer menu visibility or start/stop MouseInspector (world/ui/stop).
internal sealed class UnityExplorerBridgeDomain : ITelemetryDomain
{
    private sealed class UeReflectionCache
    {
        public Assembly Assembly;
        public string Guid;
        public string Version;

        public Type UiManagerType;
        public PropertyInfo ShowMenuProp;
        public PropertyInfo InitializingProp;

        public Type InspectorManagerType;
        public FieldInfo InspectorsField;
        public PropertyInfo ActiveInspectorProp;
        public MethodInfo InspectObjectMethod;
        public MethodInfo InspectTypeMethod;
        public MethodInfo CloseAllTabsMethod;

        public Type ConsoleControllerType;
        public PropertyInfo ConsoleInstanceProp;
        public FieldInfo EvaluatorField;
        public PropertyInfo SreNotSupportedProp;
        public MethodInfo ResetConsoleBoolMethod;
        public MethodInfo AddUsingMethod;

        public Type ScriptEvaluatorType;
        public FieldInfo ReportPrinterField;

        public Type HookListType;
        public FieldInfo CurrentHooksField;
        public MethodInfo ToggleHookMethod;
        public MethodInfo DeleteHookMethod;

        public Type MouseInspectorType;
        public PropertyInfo MouseInstanceProp;
        public PropertyInfo MouseInspectingProp;
        public PropertyInfo MouseModeProp;
        public MethodInfo StartMouseInspectMethod;
        public MethodInfo StopMouseInspectMethod;
        public Type MouseInspectModeType;
    }

    internal static UnityExplorerBridgeDomain Instance { get; private set; }

    private UeReflectionCache _cache;
    private bool _resolveAttempted;
    private int _lastResolvePluginCount = -1;

    public string Name => "ue";

    public void Register(TelemetryRegistry registry)
    {
        Instance = this;
        registry.RegisterSnapshot("ue", SnapshotUnityExplorer);
        registry.RegisterAction("ue", "eval", ActionEval, "code", "reset", "add_usings", "inspect", "max_items");
        registry.RegisterAction("ue", "inspect", ActionInspectInUe, "type", "path", "member", "instance_id", "scene", "show_ui", "close_all");
        registry.RegisterAction("ue", "hooks", ActionHooks, "op", "index");
        registry.RegisterAction("ue", "ui", ActionUi, "show", "mouse_inspect");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
    }

    public void OnShutdown()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    internal static bool IsUiMenuOpen()
    {
        var inst = Instance;
        var c = inst?.ResolveBridge();
        if (c == null || c.ShowMenuProp == null) return false;
        try { return c.ShowMenuProp.GetValue(null) is bool b && b; }
        catch { return false; }
    }

    internal static bool TryGetActiveInspectorTarget(out object target, out Type targetType, out string label)
        => TryGetInspectorTargetByIndex(null, out target, out targetType, out label);

    internal static bool TryGetInspectorTargetByIndex(int? tabIndex, out object target, out Type targetType, out string label)
    {
        target = null;
        targetType = null;
        label = null;
        var inst = Instance;
        var c = inst?.ResolveBridge();
        if (c == null) return false;

        try
        {
            object inspector = null;
            if (tabIndex.HasValue)
            {
                if (tabIndex.Value < 0) return false;
                if (c.InspectorsField?.GetValue(null) is IEnumerable inspectors)
                {
                    int cur = 0;
                    foreach (object item in inspectors)
                    {
                        if (item == null) continue;
                        if (cur == tabIndex.Value) { inspector = item; break; }
                        cur++;
                    }
                }
            }
            else
            {
                inspector = c.ActiveInspectorProp?.GetValue(null);
            }

            if (inspector == null) return false;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type it = inspector.GetType();
            object rawTarget = it.GetProperty("Target", anyInst)?.GetValue(inspector);
            Type declaredTargetType = it.GetProperty("TargetType", anyInst)?.GetValue(inspector) as Type;

            if (rawTarget == null && declaredTargetType == null) return false;
            string prefix = tabIndex.HasValue ? $"@ue[{tabIndex.Value}]" : "@ue";

            if (rawTarget is Type staticType)
            {
                target = null;
                targetType = staticType;
                label = $"{prefix}({staticType.FullName})";
                return true;
            }

            if (rawTarget != null)
            {
                rawTarget = LiveInspector.UnwrapIl2CppObject(rawTarget);
                target = rawTarget;
                targetType = rawTarget.GetType();
                string name = rawTarget is UnityEngine.Object uo && uo != null ? uo.name : targetType.Name;
                label = $"{prefix}({name})";
                return true;
            }

            target = null;
            targetType = declaredTargetType;
            label = $"{prefix}({declaredTargetType.FullName})";
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildConsoleSummary()
    {
        var inst = Instance;
        var c = inst?.ResolveBridge();
        if (c == null) return "UnityExplorerXDX not detected.";
        bool show = IsUiMenuOpen();
        var tabs = ReadInspectorTabs(c, out int activeIdx);
        string activeDesc = "(none)";
        if (TryGetActiveInspectorTarget(out _, out var tType, out var tLabel))
            activeDesc = $"{tLabel} [{tType?.Name}]";
        return $"UnityExplorerXDX {c.Version} | UI={(show ? "OPEN" : "hidden")} | tabs={tabs.Count} (active={activeIdx}: {activeDesc})";
    }

    private UeReflectionCache ResolveBridge()
    {
        if (_cache != null) return _cache;
        var plugins = IL2CPPChainloader.Instance?.Plugins;
        int curCount = plugins?.Count ?? -1;
        if (_resolveAttempted && curCount == _lastResolvePluginCount) return null;

        try
        {
            if (plugins == null) return null;

            Assembly ueAsm = null;
            string guid = null;
            string version = null;

            foreach (var kv in plugins)
            {
                string g = kv.Key ?? string.Empty;
                string name = kv.Value?.Metadata?.Name ?? string.Empty;
                if (g.IndexOf("unityexplorer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("UnityExplorer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    guid = g;
                    version = kv.Value?.Metadata?.Version?.ToString() ?? "unknown";
                    ueAsm = kv.Value?.Instance?.GetType().Assembly;
                    break;
                }
            }

            if (ueAsm == null)
            {
                // Fallback scan loaded assemblies in case UnityExplorer was loaded via another GUID
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string n = asm.GetName()?.Name;
                    if (!string.IsNullOrEmpty(n) && n.StartsWith("UnityExplorer", StringComparison.OrdinalIgnoreCase))
                    {
                        ueAsm = asm;
                        guid ??= "com.sinai.unityexplorer";
                        version ??= asm.GetName()?.Version?.ToString() ?? "unknown";
                        break;
                    }
                }
            }

            _resolveAttempted = true;
            _lastResolvePluginCount = curCount;
            if (ueAsm == null) return null;

            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var c = new UeReflectionCache
            {
                Assembly = ueAsm,
                Guid = guid,
                Version = version,
                UiManagerType = ueAsm.GetType("UnityExplorer.UI.UIManager"),
                InspectorManagerType = ueAsm.GetType("UnityExplorer.InspectorManager"),
                ConsoleControllerType = ueAsm.GetType("UnityExplorer.CSConsole.ConsoleController"),
                ScriptEvaluatorType = ueAsm.GetType("UnityExplorer.CSConsole.ScriptEvaluator"),
                HookListType = ueAsm.GetType("UnityExplorer.Hooks.HookList"),
                MouseInspectorType = ueAsm.GetType("UnityExplorer.Inspectors.MouseInspector"),
                MouseInspectModeType = ueAsm.GetType("UnityExplorer.Inspectors.MouseInspectMode")
            };

            if (c.UiManagerType != null)
            {
                c.ShowMenuProp = c.UiManagerType.GetProperty("ShowMenu", anyStatic);
                c.InitializingProp = c.UiManagerType.GetProperty("Initializing", anyStatic);
            }

            if (c.InspectorManagerType != null)
            {
                c.InspectorsField = c.InspectorManagerType.GetField("Inspectors", anyStatic);
                c.ActiveInspectorProp = c.InspectorManagerType.GetProperty("ActiveInspector", anyStatic);
                c.CloseAllTabsMethod = c.InspectorManagerType.GetMethod("CloseAllTabs", anyStatic, null, Type.EmptyTypes, null);
                foreach (var m in c.InspectorManagerType.GetMethods(anyStatic))
                {
                    if (m.Name != "Inspect") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Type))
                        c.InspectTypeMethod = m;
                    else if (ps.Length >= 1 && ps[0].ParameterType == typeof(object))
                        c.InspectObjectMethod = m;
                }
            }

            if (c.ConsoleControllerType != null)
            {
                c.ConsoleInstanceProp = c.ConsoleControllerType.GetProperty("_instance", anyStatic);
                c.EvaluatorField = c.ConsoleControllerType.GetField("_evaluator", anyInst);
                c.SreNotSupportedProp = c.ConsoleControllerType.GetProperty("sreNotSupported", anyInst);
                c.ResetConsoleBoolMethod = c.ConsoleControllerType.GetMethod("ResetConsole", anyInst, null, new[] { typeof(bool) }, null);
                c.AddUsingMethod = c.ConsoleControllerType.GetMethod("AddUsing", anyInst, null, new[] { typeof(string) }, null);
            }

            if (c.ScriptEvaluatorType != null)
            {
                c.ReportPrinterField = c.ScriptEvaluatorType.GetField("_reportPrinter", anyStatic);
            }

            if (c.HookListType != null)
            {
                c.CurrentHooksField = c.HookListType.GetField("currentHooks", anyStatic);
                c.ToggleHookMethod = c.HookListType.GetMethod("EnableOrDisableHookClicked", anyStatic, null, new[] { typeof(int) }, null);
                c.DeleteHookMethod = c.HookListType.GetMethod("DeleteHookClicked", anyStatic, null, new[] { typeof(int) }, null);
            }

            if (c.MouseInspectorType != null)
            {
                c.MouseInstanceProp = c.MouseInspectorType.GetProperty("Instance", anyStatic);
                c.MouseInspectingProp = c.MouseInspectorType.GetProperty("Inspecting", anyStatic);
                c.MouseModeProp = c.MouseInspectorType.GetProperty("Mode", anyStatic);
                c.StopMouseInspectMethod = c.MouseInspectorType.GetMethod("StopInspect", anyInst, null, Type.EmptyTypes, null);
                if (c.MouseInspectModeType != null)
                {
                    c.StartMouseInspectMethod = c.MouseInspectorType.GetMethod("StartInspect", anyInst, null, new[] { c.MouseInspectModeType }, null);
                }
            }

            _cache = c;
            return _cache;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] UnityExplorerXDX bridge reflection init error: {ex.Message}");
            return null;
        }
    }

    private UeReflectionCache RequireBridge()
    {
        return ResolveBridge()
            ?? throw new InvalidOperationException("UnityExplorerXDX is not installed or loaded in this session.");
    }

    private object SnapshotUnityExplorer(Dictionary<string, string> query)
    {
        var c = ResolveBridge();
        bool evalGate = Plugin.EffectiveLiveCSharpEvalEnabled;
        bool remoteGate = Plugin.EffectiveRemoteControlEnabled;
        bool httpGate = Plugin.EffectiveHttpEnabled;

        if (c == null)
        {
            return new
            {
                available = false,
                eval_triple_gate = new
                {
                    http_enabled = httpGate,
                    remote_control_enabled = remoteGate,
                    live_eval_enabled = evalGate,
                    allowed = httpGate && remoteGate && evalGate
                }
            };
        }

        bool? showMenu = null;
        bool? initializing = null;
        try { if (c.ShowMenuProp != null) showMenu = c.ShowMenuProp.GetValue(null) as bool?; } catch { }
        try { if (c.InitializingProp != null) initializing = c.InitializingProp.GetValue(null) as bool?; } catch { }

        object consoleInst = null;
        bool consoleReady = false;
        bool? sreNotSupported = null;
        try
        {
            consoleInst = c.ConsoleInstanceProp?.GetValue(null);
            if (consoleInst != null)
            {
                sreNotSupported = c.SreNotSupportedProp?.GetValue(consoleInst) as bool?;
                consoleReady = c.EvaluatorField?.GetValue(consoleInst) != null && sreNotSupported != true;
            }
        }
        catch { }

        var tabs = ReadInspectorTabs(c, out int activeTabIndex);
        var hooks = ReadHooks(c);

        bool? mouseInspecting = null;
        string mouseMode = null;
        try
        {
            mouseInspecting = c.MouseInspectingProp?.GetValue(null) as bool?;
            mouseMode = c.MouseModeProp?.GetValue(null)?.ToString();
        }
        catch { }

        return new
        {
            available = true,
            guid = c.Guid,
            version = c.Version,
            assembly = c.Assembly.GetName()?.Name,
            ui = new
            {
                initializing,
                show_menu = showMenu,
                mouse_inspecting = mouseInspecting,
                mouse_mode = mouseMode
            },
            console = new
            {
                initialized = consoleInst != null,
                repl_ready = consoleReady,
                sre_not_supported = sreNotSupported
            },
            eval_triple_gate = new
            {
                http_enabled = httpGate,
                remote_control_enabled = remoteGate,
                live_eval_enabled = evalGate,
                allowed = httpGate && remoteGate && evalGate
            },
            inspector_tabs_count = tabs.Count,
            active_inspector_index = activeTabIndex,
            inspector_tabs = tabs,
            hooks_count = hooks.Count,
            hooks
        };
    }

    // Triple-gated live C# REPL evaluation via UnityExplorerXDX's Mono.CSharp ConsoleScriptEvaluator.
    private object ActionEval(JsonObject body)
    {
        bool httpGate = Plugin.EffectiveHttpEnabled;
        bool remoteGate = Plugin.EffectiveRemoteControlEnabled;
        bool evalGate = Plugin.EffectiveLiveCSharpEvalEnabled;

        if (!httpGate || !remoteGate || !evalGate)
        {
            throw new UnauthorizedAccessException(
                "ue/eval is triple-gated and currently disabled. Enable ALL THREE in BepInEx F12 (or com.odt.telemetry.cfg): " +
                "'Control Plane -> Enable HTTP Control Plane', 'Enable Remote Control', AND 'Enable Live C# Eval'.");
        }

        var c = RequireBridge();
        string code = body.GetString("code");
        bool reset = body.GetBool("reset") ?? false;
        bool inspectResult = body.GetBool("inspect") ?? false;
        int maxItems = Math.Clamp(body.GetInt("max_items") ?? 20, 0, 128);

        if (string.IsNullOrWhiteSpace(code) && !reset)
        {
            throw new ArgumentException("ue/eval requires 'code' (or 'reset': true).");
        }

        object consoleInst = c.ConsoleInstanceProp?.GetValue(null);
        if (consoleInst == null)
        {
            // UnityExplorer initializes ConsoleController inside UIManager.InitUI() on startup;
            // if UI is still initializing or ConsoleController hasn't been created yet, report clearly.
            throw new InvalidOperationException("UnityExplorer ConsoleController is not initialized yet (wait for main menu or press F7 once).");
        }

        if (c.SreNotSupportedProp?.GetValue(consoleInst) is bool sreOff && sreOff)
        {
            throw new InvalidOperationException("UnityExplorer CSConsole reported System.Reflection.Emit unsupported.");
        }

        if (reset && c.ResetConsoleBoolMethod != null)
        {
            c.ResetConsoleBoolMethod.Invoke(consoleInst, new object[] { false });
        }

        if (body.GetArray("add_usings") is JsonArray usingsArr && c.AddUsingMethod != null)
        {
            for (int i = 0; i < usingsArr.Count; i++)
            {
                string ns = usingsArr[i].AsString()?.Trim();
                if (!string.IsNullOrEmpty(ns))
                {
                    try { c.AddUsingMethod.Invoke(consoleInst, new object[] { ns }); } catch { }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            EventBus.Emit("ue_eval_reset", "ue", new { reset = true });
            return new { ok = true, reset = true, kind = "reset" };
        }

        object evaluator = c.EvaluatorField?.GetValue(consoleInst)
            ?? throw new InvalidOperationException("UnityExplorer ConsoleScriptEvaluator is null.");
        Type evalType = evaluator.GetType();
        const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        var initMi = evalType.GetMethod("Initialize", instFlags, null, Type.EmptyTypes, null);
        var clearMi = evalType.GetMethod("ClearOutput", instFlags, null, Type.EmptyTypes, null);
        MethodInfo compileOutMi = null;
        foreach (var m in evalType.GetMethods(instFlags))
        {
            if (m.Name != "Compile") continue;
            var ps = m.GetParameters();
            if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].IsOut)
            {
                compileOutMi = m;
                break;
            }
        }
        var compileSingleMi = evalType.GetMethod("Compile", instFlags, null, new[] { typeof(string) }, null);
        if (compileOutMi == null && compileSingleMi == null)
            throw new InvalidOperationException("ConsoleScriptEvaluator.Compile method not found.");

        initMi?.Invoke(evaluator, null);
        clearMi?.Invoke(evaluator, null);

        int errorsBefore = ReadReportPrinterErrorsCount(c);
        var sw = Stopwatch.StartNew();

        object compiledDelegate = null;
        string incompleteRemainder = null;
        try
        {
            if (compileOutMi != null)
            {
                object[] cArgs = new object[] { code, null };
                incompleteRemainder = compileOutMi.Invoke(evaluator, cArgs) as string;
                compiledDelegate = cArgs[1];
            }
            else
            {
                compiledDelegate = compileSingleMi.Invoke(evaluator, new object[] { code });
            }
        }
        catch (TargetInvocationException tie)
        {
            sw.Stop();
            string diag = ReadAndClearEvaluatorOutput(evaluator, clearMi);
            return new
            {
                ok = false,
                stage = "compile",
                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                error = tie.InnerException?.Message ?? tie.Message,
                compiler_output = diag
            };
        }

        int errorsAfter = ReadReportPrinterErrorsCount(c);
        string compilerOutput = ReadAndClearEvaluatorOutput(evaluator, clearMi);

        if (compiledDelegate == null)
        {
            sw.Stop();
            bool outputHasCompileError = !string.IsNullOrWhiteSpace(compilerOutput) &&
                (compilerOutput.IndexOf(": error CS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 compilerOutput.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 compilerOutput.IndexOf("error CS", StringComparison.OrdinalIgnoreCase) >= 0);
            bool hadErrors = errorsAfter > errorsBefore || outputHasCompileError;
            bool isIncomplete = !hadErrors && !string.IsNullOrEmpty(incompleteRemainder);
            if (isIncomplete)
            {
                // Auto-reset wedged Mono.CSharp partial input state so the next eval call succeeds cleanly.
                try { c.ResetConsoleBoolMethod?.Invoke(consoleInst, new object[] { false }); } catch { }
                EventBus.Emit("ue_eval", "ue", new { kind = "incomplete", ok = false, elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2) });
                return new
                {
                    ok = false,
                    stage = "compile",
                    kind = "incomplete",
                    incomplete = true,
                    repl_reset = true,
                    elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                    compiler_output = compilerOutput,
                    error = "Incomplete C# expression or statement (missing closing delimiter or semicolon). REPL input buffer was automatically reset."
                };
            }

            EventBus.Emit("ue_eval", "ue", new { kind = "statement", ok = !hadErrors, elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2) });
            return new
            {
                ok = !hadErrors,
                stage = hadErrors ? "compile" : null,
                kind = "statement",
                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                compiler_output = compilerOutput,
                error = hadErrors ? (string.IsNullOrWhiteSpace(compilerOutput) ? "Compilation failed." : compilerOutput) : null
            };
        }

        // Invoke Mono.CSharp.CompiledMethod(ref object retVal)
        object retVal = null;
        try
        {
            var invokeMi = compiledDelegate.GetType().GetMethod("Invoke", BindingFlags.Public | BindingFlags.Instance);
            object[] callArgs = new object[] { null };
            invokeMi.Invoke(compiledDelegate, callArgs);
            retVal = callArgs[0];
        }
        catch (TargetInvocationException tie)
        {
            sw.Stop();
            var inner = tie.InnerException ?? tie;
            EventBus.Emit("ue_eval", "ue", new { kind = "expression", ok = false, exception = inner.GetType().Name });
            return new
            {
                ok = false,
                stage = "runtime",
                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                exception = inner.GetType().FullName,
                error = inner.Message,
                stack_trace = inner.StackTrace,
                compiler_output = compilerOutput
            };
        }

        sw.Stop();

        bool openedInUe = false;
        if (inspectResult && retVal != null && c.InspectObjectMethod != null)
        {
            try
            {
                InvokeInspectObject(c, retVal);
                openedInUe = true;
            }
            catch { }
        }

        EventBus.Emit("ue_eval", "ue", new { kind = "expression", ok = true, elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2) });

        string resultString = null;
        if (retVal != null)
        {
            try { resultString = retVal.ToString(); }
            catch (Exception ex) { resultString = $"<ToString threw {ex.GetType().Name}: {ex.Message}>"; }
        }

        return new
        {
            ok = true,
            kind = "expression",
            elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            result_type = retVal?.GetType().FullName,
            result = LiveInspector.ToInspectValue(retVal, retVal?.GetType(), maxItems, depth: 0),
            result_string = resultString,
            compiler_output = string.IsNullOrWhiteSpace(compilerOutput) ? null : compilerOutput,
            opened_in_inspector = openedInUe
        };
    }

    private object ActionInspectInUe(JsonObject body)
    {
        var c = RequireBridge();

        if (body.GetBool("close_all") == true)
        {
            c.CloseAllTabsMethod?.Invoke(null, null);
            return new { closed_all = true };
        }

        bool showUi = body.GetBool("show_ui") ?? true;
        if (!LiveInspector.TryResolveTargetObject(body, out object target, out Type targetType, out string label))
        {
            throw new ArgumentException("ue/inspect requires 'type', 'path', 'instance_id', or a shorthand (@camera, @optic, @player, @gameworld, @host).");
        }

        if (target != null && c.InspectObjectMethod != null)
        {
            InvokeInspectObject(c, target);
        }
        else if (targetType != null && c.InspectTypeMethod != null)
        {
            c.InspectTypeMethod.Invoke(null, new object[] { targetType });
        }
        else
        {
            throw new InvalidOperationException("UnityExplorer InspectorManager.Inspect method not found.");
        }

        if (showUi && c.ShowMenuProp != null && c.ShowMenuProp.CanWrite)
        {
            try { c.ShowMenuProp.SetValue(null, true); } catch { }
        }

        EventBus.Emit("ue_inspect", "ue", new { target = label, type = targetType?.FullName });
        return new
        {
            inspected = true,
            target = label,
            target_type = target?.GetType().FullName ?? targetType?.FullName,
            static_type_only = target == null,
            show_ui = showUi
        };
    }

    private object ActionHooks(JsonObject body)
    {
        var c = RequireBridge();
        string op = (body.GetString("op") ?? "list").Trim().ToLowerInvariant();

        if (op == "list")
        {
            var hooks = ReadHooks(c);
            return new { count = hooks.Count, hooks };
        }

        int? idx = body.GetInt("index");
        if (!idx.HasValue || idx.Value < 0)
            throw new ArgumentException($"ue/hooks op '{op}' requires non-negative 'index'.");

        var current = ReadHooks(c);
        if (c.CurrentHooksField?.GetValue(null) is not OrderedDictionary dict || idx.Value >= dict.Count)
            throw new ArgumentOutOfRangeException(nameof(idx), $"Hook index {idx.Value} out of range (count={current.Count}).");

        object hookObj = dict[idx.Value];
        if (hookObj == null)
            throw new InvalidOperationException($"Hook entry at index {idx.Value} is null.");

        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        if (op == "toggle")
        {
            var toggleMi = hookObj.GetType().GetMethod("TogglePatch", anyInst, null, Type.EmptyTypes, null);
            if (toggleMi != null) toggleMi.Invoke(hookObj, null);
            else c.ToggleHookMethod?.Invoke(null, new object[] { idx.Value });
        }
        else if (op == "delete" || op == "unhook")
        {
            var unpatchMi = hookObj.GetType().GetMethod("Unpatch", anyInst, null, Type.EmptyTypes, null);
            if (unpatchMi != null)
            {
                unpatchMi.Invoke(hookObj, null);
                dict.RemoveAt(idx.Value);
            }
            else
            {
                c.DeleteHookMethod?.Invoke(null, new object[] { idx.Value });
            }
        }
        else
        {
            throw new ArgumentException($"Unsupported ue/hooks op '{op}'. Expected 'list', 'toggle', or 'delete'.");
        }

        // Refresh Hook Manager UI pool only if it has already been initialized (avoids NRE before F7 Hooks tab opens).
        try
        {
            var scrollField = c.HookListType?.GetField("HooksScrollPool", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object scrollPool = scrollField?.GetValue(null);
            if (scrollPool != null)
            {
                var refreshMi = scrollPool.GetType().GetMethod("Refresh", anyInst, null, new[] { typeof(bool), typeof(bool) }, null);
                refreshMi?.Invoke(scrollPool, new object[] { true, false });
            }
        }
        catch { }

        var after = ReadHooks(c);
        return new { op, index = idx.Value, count = after.Count, hooks = after };
    }

    private object ActionUi(JsonObject body)
    {
        var c = RequireBridge();
        bool? show = body.GetBool("show");
        string mouseMode = body.GetString("mouse_inspect")?.Trim().ToLowerInvariant();

        if (show.HasValue && c.ShowMenuProp != null && c.ShowMenuProp.CanWrite)
        {
            c.ShowMenuProp.SetValue(null, show.Value);
        }

        if (!string.IsNullOrEmpty(mouseMode))
        {
            object mouseInst = c.MouseInstanceProp?.GetValue(null);
            if (mouseInst == null)
                throw new InvalidOperationException("UnityExplorer MouseInspector.Instance is null.");

            if (mouseMode == "stop" || mouseMode == "off" || mouseMode == "false")
            {
                if (c.MouseInspectingProp?.GetValue(null) is bool active && active)
                    c.StopMouseInspectMethod?.Invoke(mouseInst, null);
            }
            else if (mouseMode == "world" || mouseMode == "ui")
            {
                if (c.MouseInspectModeType == null || c.StartMouseInspectMethod == null)
                    throw new InvalidOperationException("MouseInspector.StartInspect unavailable.");
                object enumVal = Enum.Parse(c.MouseInspectModeType, mouseMode == "ui" ? "UI" : "World", ignoreCase: true);
                c.StartMouseInspectMethod.Invoke(mouseInst, new[] { enumVal });
            }
            else
            {
                throw new ArgumentException($"Unsupported mouse_inspect '{mouseMode}'. Expected 'world', 'ui', or 'stop'.");
            }
        }

        return new
        {
            show_menu = c.ShowMenuProp?.GetValue(null) as bool?,
            mouse_inspecting = c.MouseInspectingProp?.GetValue(null) as bool?,
            mouse_mode = c.MouseModeProp?.GetValue(null)?.ToString()
        };
    }

    private static void InvokeInspectObject(UeReflectionCache c, object target)
    {
        var ps = c.InspectObjectMethod.GetParameters();
        object[] args = new object[ps.Length];
        args[0] = target;
        for (int i = 1; i < ps.Length; i++)
        {
            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
        }
        c.InspectObjectMethod.Invoke(null, args);
    }

    private static List<object> ReadInspectorTabs(UeReflectionCache c, out int activeIndex)
    {
        activeIndex = -1;
        var list = new List<object>();
        try
        {
            object active = c.ActiveInspectorProp?.GetValue(null);
            if (c.InspectorsField?.GetValue(null) is not IEnumerable inspectors) return list;

            int idx = 0;
            foreach (object insp in inspectors)
            {
                if (insp == null) continue;
                if (ReferenceEquals(insp, active)) activeIndex = idx;
                Type it = insp.GetType();
                object target = it.GetProperty("Target", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(insp);
                Type targetType = it.GetProperty("TargetType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(insp) as Type;
                list.Add(new
                {
                    index = idx,
                    active = ReferenceEquals(insp, active),
                    inspector_kind = it.Name,
                    target_type = targetType?.FullName ?? target?.GetType().FullName,
                    target = target != null ? CoreDomain.ToJsonSafeValue(target) : targetType?.Name
                });
                idx++;
            }
        }
        catch { }
        return list;
    }

    private static List<object> ReadHooks(UeReflectionCache c)
    {
        var list = new List<object>();
        try
        {
            if (c.CurrentHooksField?.GetValue(null) is not OrderedDictionary dict) return list;
            int idx = 0;
            foreach (DictionaryEntry de in dict)
            {
                object hook = de.Value;
                if (hook == null) continue;
                Type ht = hook.GetType();
                bool enabled = ht.GetField("Enabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hook) is bool b && b;
                var targetMethod = ht.GetField("TargetMethod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(hook) as MethodInfo;
                list.Add(new
                {
                    index = idx,
                    enabled,
                    target = targetMethod != null ? targetMethod.FullDescription() : (de.Key?.ToString() ?? "(unknown)")
                });
                idx++;
            }
        }
        catch { }
        return list;
    }

    private static int ReadReportPrinterErrorsCount(UeReflectionCache c)
    {
        try
        {
            object printer = c.ReportPrinterField?.GetValue(null);
            if (printer == null) return 0;
            var prop = printer.GetType().GetProperty("ErrorsCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop?.GetValue(printer) is int n) return n;
        }
        catch { }
        return 0;
    }

    private static string ReadAndClearEvaluatorOutput(object evaluator, MethodInfo clearMi)
    {
        string text = null;
        try { text = evaluator?.ToString()?.Trim(); } catch { }
        try { clearMi?.Invoke(evaluator, null); } catch { }
        return text ?? string.Empty;
    }
}
