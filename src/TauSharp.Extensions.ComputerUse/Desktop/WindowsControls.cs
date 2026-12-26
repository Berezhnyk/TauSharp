using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>
/// Reads the controls of a window from UI Automation, the interface of Windows for screen readers. Names, places and states are exact
/// there, while a vision model guesses them, above all for small icons.
/// </summary>
[SupportedOSPlatform("windows")]
static class WindowsControls
{
    const int BoundsId = 30001, TypeId = 30003, NameId = 30005, FocusId = 30008, EnabledId = 30010, IdId = 30011, HelpId = 30013, PasswordId = 30019, OffscreenId = 30022, ValueId = 30045, SelectedId = 30079, ToggleId = 30086, OldStateId = 30096;
    const int Children = 2, Descendants = 4, SmallestArea = 100;

    static readonly Dictionary<int, string> Kinds = new()
    {
        [50000] = "button", [50002] = "checkbox", [50003] = "combo box", [50004] = "field", [50005] = "link", [50007] = "item", [50011] = "menu item", [50013] = "radio button", [50015] = "slider",
        [50016] = "number field", [50019] = "tab", [50020] = "text", [50024] = "item", [50029] = "item", [50030] = "document", [50031] = "button",
        [50006] = ControlInfo.Area, [50025] = ControlInfo.Area, [50026] = ControlInfo.Area, [50033] = ControlInfo.Area,
    };

    /// <summary>What a person can use in the window, and the texts of a small one. Can take long when the program is busy or the window is large.</summary>
    public static List<ControlInfo> Read(nint window)
    {
        var automation = (IUIAutomation)new CUIAutomation();
        automation.CreateCacheRequest(out var request);
        // All properties come with the search. Asking for each of them would be a call into the other program each time.
        foreach (var id in (int[])[BoundsId, TypeId, NameId, FocusId, EnabledId, IdId, HelpId, PasswordId, OffscreenId, ValueId, SelectedId, ToggleId, OldStateId]) request.AddProperty(id);
        automation.GetControlViewCondition(out var condition);
        automation.ElementFromHandle(window, out var root);
        var controls = new List<ControlInfo>();
        if (root is null) return controls;
        foreach (var element in Elements(window, root, condition, request).Take(3000))
        {
            object? Get(int id) { element.GetCachedPropertyValue(id, out var value); return value; }
            if (Get(TypeId) is not int type || !Kinds.TryGetValue(type, out var kind) || Get(OffscreenId) is true) continue;
            if (Get(BoundsId) is not double[] { Length: 4 } b || !(b[2] >= 1 && b[3] >= 1) || b.Any(double.IsInfinity)) continue;
            var value = Get(PasswordId) is true ? null : Text(Get(ValueId));
            if (kind == ControlInfo.Area)
            {
                // Pictures, groups and panes are mostly icons and frames around other controls. A large one with a name and nothing in it is a place to work in, such as the canvas of a drawing program.
                if (b[2] < SmallestArea || b[3] < SmallestArea || Text(Get(NameId)) is null) continue;
                element.FindFirst(Children, condition, out var inner);
                if (inner is not null) continue;
            }
            var name = Text(Get(NameId)) ?? Text(Get(HelpId)) ?? (kind is "text" ? null : Text(Get(IdId)));
            if (name is null && value is null) continue;
            List<string> state = [];
            if (Get(SelectedId) is true) state.Add("selected");
            // Older toolbars only have the state of the interface before this one: 8 is pressed and 16 is checked.
            if (Get(ToggleId) is 1 || Get(OldStateId) is int old && (old & 0x18) != 0) state.Add("on");
            if (Get(FocusId) is true) state.Add("has the keyboard");
            if (Get(EnabledId) is false) state.Add("disabled");
            controls.Add(new(kind, name ?? "", new((int)b[0], (int)b[1], (int)b[2], (int)b[3]), string.Join(", ", state), kind is "field" or "combo box" or "number field" or "slider" && value != name ? value : null));
        }
        return controls;
    }

    /// <summary>Sets a control that has a range of numbers. Null when it is gone or has none.</summary>
    public static double? SetValue(nint window, ControlInfo control, double value)
    {
        const int range = 10003;
        var automation = (IUIAutomation)new CUIAutomation();
        automation.CreateCacheRequest(out var request);
        foreach (var id in (int[])[BoundsId, TypeId, NameId, IdId]) request.AddProperty(id);
        automation.GetControlViewCondition(out var condition);
        automation.ElementFromHandle(window, out var root);
        if (root is null) return null;
        foreach (var element in Elements(window, root, condition, request))
        {
            object? Get(int id) { element.GetCachedPropertyValue(id, out var v); return v; }
            if (Get(TypeId) is not int type || !Kinds.TryGetValue(type, out var kind) || kind != control.Kind || Text(Get(NameId)) != control.Name) continue;
            if (Get(BoundsId) is not double[] { Length: 4 } b || ((int)b[0], (int)b[1]) != (control.Bounds.X, control.Bounds.Y)) continue;
            element.GetCurrentPattern(range, out var pattern);
            if (pattern is not IUIAutomationRangeValuePattern slider) return null;
            slider.GetMaximum(out var most); slider.GetMinimum(out var least);
            slider.SetValue(Math.Clamp(value, least, Math.Max(least, most)));
            slider.GetValue(out var now);
            return now;
        }
        return null;
    }

    /// <summary>
    /// Everything in the window, the outer elements before the inner ones. The Paint of Windows 11 hangs for good when a program asks for
    /// what is in the list "Custom colors" of its dialog "Edit colors" while a place there is empty. So Paint is read level by level, without
    /// that list. All other programs answer in one call, which is faster.
    /// </summary>
    static IEnumerable<IUIAutomationElement> Elements(nint window, IUIAutomationElement root, object condition, IUIAutomationCacheRequest request)
    {
        const int text = 50020;
        return IsPaint(window) ? Below(root) : Find(root, Descendants);

        IEnumerable<IUIAutomationElement> Find(IUIAutomationElement from, int scope)
        {
            from.FindAllBuildCache(scope, condition, request, out var all);
            if (all is null) yield break;
            all.GetLength(out var count);
            for (var i = 0; i < count; i++) { all.GetElement(i, out var element); yield return element; }
        }
        IEnumerable<IUIAutomationElement> Below(IUIAutomationElement from)
        {
            foreach (var element in Find(from, Children))
            {
                yield return element;
                element.GetCachedPropertyValue(TypeId, out var type);
                element.GetCachedPropertyValue(IdId, out var id);
                if (type is text || id is "CustomColorGrid") continue;
                foreach (var inner in Below(element)) yield return inner;
            }
        }
    }

    static bool IsPaint(nint window)
    {
        if (GetWindowThreadProcessId(window, out var id) == 0) return false;
        try { using var process = System.Diagnostics.Process.GetProcessById(id); return process.ProcessName.Equals("mspaint", StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; } // It has just ended.
    }

    [DllImport("user32")] static extern int GetWindowThreadProcessId(nint window, out int process);

    static string? Text(object? value)
    {
        const int longest = 120;
        if (value is not string text || string.IsNullOrWhiteSpace(text)) return null;
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > longest ? text[..longest] + "…" : text;
    }

    // Only the methods that are used have their real signature. The others keep the order, by which COM finds them.
    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")] class CUIAutomation;

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation
    {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
        void ElementFromHandle(nint window, out IUIAutomationElement? element);
        void ElementFromPoint(); void GetFocusedElement(); void GetRootElementBuildCache(); void ElementFromHandleBuildCache(); void ElementFromPointBuildCache(); void GetFocusedElementBuildCache();
        void CreateTreeWalker(); void GetControlViewWalker(); void GetContentViewWalker(); void GetRawViewWalker(); void GetRawViewCondition();
        void GetControlViewCondition([MarshalAs(UnmanagedType.IUnknown)] out object condition);
        void GetContentViewCondition();
        void CreateCacheRequest(out IUIAutomationCacheRequest request);
    }

    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationCacheRequest { void AddProperty(int id); }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement
    {
        void SetFocus(); void GetRuntimeId();
        void FindFirst(int scope, [MarshalAs(UnmanagedType.IUnknown)] object condition, out IUIAutomationElement? found);
        void FindAll(); void FindFirstBuildCache();
        void FindAllBuildCache(int scope, [MarshalAs(UnmanagedType.IUnknown)] object condition, IUIAutomationCacheRequest request, out IUIAutomationElementArray? found);
        void BuildUpdatedCache(); void GetCurrentPropertyValue(); void GetCurrentPropertyValueEx();
        void GetCachedPropertyValue(int id, [MarshalAs(UnmanagedType.Struct)] out object? value);
        void GetCachedPropertyValueEx(); void GetCurrentPatternAs(); void GetCachedPatternAs();
        void GetCurrentPattern(int id, [MarshalAs(UnmanagedType.IUnknown)] out object? pattern);
    }

    [ComImport, Guid("59213f4f-7346-49e5-b120-80555987a148"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationRangeValuePattern { void SetValue(double value); void GetValue(out double value); void GetIsReadOnly(out int value); void GetMaximum(out double value); void GetMinimum(out double value); }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElementArray { void GetLength(out int length); void GetElement(int index, out IUIAutomationElement element); }
}
