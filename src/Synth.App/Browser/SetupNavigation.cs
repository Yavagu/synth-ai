using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Synth.Browser;

// Chrome does not reliably accept chrome:// pages on its startup command line.
// Navigate only the foreground window belonging to the Chrome process we launched.
internal static class SetupNavigation
{
    const string Address = "chrome://extensions/";

    public static Task<bool> OpenExtensionsAsync(int processId, CancellationToken ct) =>
        Task.Run(() => OpenExtensions(processId, ct), ct);

    public static async Task<bool> PromptForExtensionAsync(int processId, CancellationToken ct)
    {
        // Some Chrome versions keep Invoke blocked while the native folder picker is open.
        var invoking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = Task.Run(() => PromptForExtension(processId, ct, invoking), ct);
        var finished = await Task.WhenAny(attempt, invoking.Task).WaitAsync(ct);
        if (finished == attempt) return await attempt;
        var completion = await Task.WhenAny(attempt, Task.Delay(1500, ct));
        ct.ThrowIfCancellationRequested();
        return completion == attempt ? await attempt : true;
    }

    static bool PromptForExtension(int processId, CancellationToken ct, TaskCompletionSource<bool> invoking)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(8))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Refresh();
                var window = process.MainWindowHandle;
                if (window == 0 || GetForegroundWindow() != window) return false;
                var root = AutomationElement.FromHandle(window);
                var bar = root.FindFirst(TreeScope.Descendants, new PropertyCondition(
                    AutomationElement.ClassNameProperty, "OmniboxViewViews"));
                if (bar == null || !bar.TryGetCurrentPattern(ValuePattern.Pattern, out var barPattern) ||
                    !((ValuePattern)barPattern).Current.Value.StartsWith("chrome://extensions", StringComparison.OrdinalIgnoreCase))
                    return false;

                var developer = root.FindFirst(TreeScope.Descendants, new PropertyCondition(
                    AutomationElement.AutomationIdProperty, "devMode"));
                if (developer == null || !developer.TryGetCurrentPattern(TogglePattern.Pattern, out var togglePattern))
                {
                    Thread.Sleep(150);
                    continue;
                }
                var toggle = (TogglePattern)togglePattern;
                if (toggle.Current.ToggleState == ToggleState.Off)
                {
                    if (!developer.Current.IsEnabled || GetForegroundWindow() != window) return false;
                    ct.ThrowIfCancellationRequested();
                    toggle.Toggle();
                }
                if (toggle.Current.ToggleState != ToggleState.On)
                {
                    Thread.Sleep(150);
                    continue;
                }

                var load = root.FindFirst(TreeScope.Descendants, new PropertyCondition(
                    AutomationElement.AutomationIdProperty, "loadUnpacked"));
                if (load != null && load.Current.IsEnabled &&
                    load.TryGetCurrentPattern(InvokePattern.Pattern, out var invokePattern))
                {
                    ct.ThrowIfCancellationRequested();
                    if (GetForegroundWindow() != window) return false;
                    invoking.TrySetResult(true);
                    ((InvokePattern)invokePattern).Invoke();
                    return true;
                }
            }
            catch (ArgumentException) { return false; }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            Thread.Sleep(150);
        }
        return false;
    }

    public static Task<bool> SelectExtensionFolderAsync(int processId, string folder, CancellationToken ct) =>
        Task.Run(() => SelectExtensionFolder(processId, folder, ct), ct);

    static bool SelectExtensionFolder(int processId, string folder, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(folder) || !File.Exists(Path.Combine(folder, "manifest.json")))
            return false;
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Refresh();
                var owner = process.MainWindowHandle;
                if (owner == 0) return false;
                nint dialog = 0;
                EnumWindows((window, _) =>
                {
                    var name = new StringBuilder(64);
                    GetClassNameW(window, name, name.Capacity);
                    if (IsWindowVisible(window) && GetWindow(window, 4) == owner &&
                        name.ToString() == "#32770")
                    {
                        dialog = window;
                        return false;
                    }
                    return true;
                }, 0);
                if (dialog != 0)
                {
                    // Standard Windows folder-picker controls, scoped to the dialog
                    // owned by this specific dedicated Chrome window.
                    var edit = GetDlgItem(dialog, 1152);
                    var select = GetDlgItem(dialog, 1);
                    if (edit == 0 || select == 0) return false;
                    var className = new StringBuilder(32);
                    GetClassNameW(edit, className, className.Capacity);
                    if (className.ToString() != "Edit") return false;
                    className.Clear();
                    GetClassNameW(select, className, className.Capacity);
                    if (className.ToString() != "Button") return false;

                    var existing = new StringBuilder(32768);
                    if (SendMessageTimeoutText(dialog: edit, message: 0x000D,
                        wParam: (nint)existing.Capacity, text: existing, flags: 2, timeout: 2000, out _) == 0)
                        return false;
                    if (existing.Length != 0 && !string.Equals(existing.ToString(), folder, StringComparison.OrdinalIgnoreCase))
                        return false; // Do not overwrite the user's own selection.
                    ct.ThrowIfCancellationRequested();
                    if (SendMessageTimeoutString(edit, 0x000C, 0, folder, 2, 2000, out var result) == 0 || result == 0)
                        return false;
                    existing.Clear();
                    if (SendMessageTimeoutText(edit, 0x000D, (nint)existing.Capacity, existing, 2, 2000, out _) == 0 ||
                        !string.Equals(existing.ToString(), folder, StringComparison.OrdinalIgnoreCase))
                        return false;
                    ct.ThrowIfCancellationRequested();
                    if (!IsWindowVisible(dialog) || GetWindow(dialog, 4) != owner ||
                        !PostMessageW(select, 0x00F5, 0, 0)) return false;
                    for (int i = 0; i < 50; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Thread.Sleep(100);
                        if (!IsWindow(dialog) || !IsWindowVisible(dialog)) return true;
                    }
                    return false;
                }
            }
            catch (ArgumentException) { return false; }
            Thread.Sleep(150);
        }
        return false;
    }

    static bool OpenExtensions(int processId, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(12))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Refresh();
                var window = process.MainWindowHandle;
                if (window != 0 && GetForegroundWindow() == window)
                {
                    var root = AutomationElement.FromHandle(window);
                    var condition = new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                        new PropertyCondition(AutomationElement.ClassNameProperty, "OmniboxViewViews"));
                    var bar = root.FindFirst(TreeScope.Descendants, condition);
                    if (bar != null && bar.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
                    {
                        var value = (ValuePattern)pattern;
                        string current = value.Current.Value;
                        if (current.StartsWith("chrome://extensions", StringComparison.OrdinalIgnoreCase))
                            return true;
                        // Never replace a page or text the user has started entering.
                        if (string.IsNullOrWhiteSpace(current) ||
                            current.Equals("chrome://newtab/", StringComparison.OrdinalIgnoreCase))
                        {
                            bar.SetFocus();
                            if (GetForegroundWindow() != window ||
                                !AutomationElement.FocusedElement.Equals(bar)) return false;
                            value.SetValue(Address);
                            if (GetForegroundWindow() != window ||
                                !AutomationElement.FocusedElement.Equals(bar)) return false;
                            keybd_event(0x0D, 0, 0, UIntPtr.Zero);
                            keybd_event(0x0D, 0, 2, UIntPtr.Zero);
                            // Check for the destination, rather than assuming the key was accepted.
                            for (int i = 0; i < 20; i++)
                            {
                                ct.ThrowIfCancellationRequested();
                                Thread.Sleep(100);
                                if (value.Current.Value.StartsWith("chrome://extensions", StringComparison.OrdinalIgnoreCase) &&
                                    !AutomationElement.FocusedElement.Equals(bar))
                                    return true;
                            }
                            return false;
                        }
                    }
                }
            }
            catch (ArgumentException) { return false; } // Chrome exited.
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            Thread.Sleep(150);
        }
        return false;
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    delegate bool WindowCallback(nint window, nint data);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder name, int count);
    [DllImport("user32.dll")] static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint SendMessageTimeoutString(nint dialog, uint message, nint wParam, string text, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint SendMessageTimeoutText(nint dialog, uint message, nint wParam, StringBuilder text, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
}
