using System.Runtime.InteropServices;
using System.Text;

namespace Synth.Input;

internal static class Paste
{
    const uint Unicode = 13;
    // Preserve native representations (including HTML, RTF, file lists and bitmaps),
    // without deserializing untrusted clipboard structures.
    sealed class Snapshot : IDisposable
    {
        readonly Dictionary<uint, nint> copies = [];
        public void Capture()
        {
            uint format = 0;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                // Windows synthesizes these display-only formats. They are owner-managed.
                if (format == 0x80) throw new InvalidOperationException("Clipboard is owned by another app.");
                var original = GetClipboardData(format);
                if (original == 0) continue;
                var duplicate = OleDuplicateData(original, (ushort)format, 0);
                if (duplicate == 0) throw new InvalidOperationException("Clipboard format cannot be preserved.");
                copies.Add(format, duplicate);
            }
        }
        public void Restore()
        {
            if (!EmptyClipboard()) throw new InvalidOperationException("Could not restore clipboard.");
            foreach (var format in copies.Keys.ToArray())
                if (SetClipboardData(format, copies[format]) != 0) copies.Remove(format);
            if (copies.Count > 0) throw new InvalidOperationException("Some clipboard formats could not be restored.");
        }
        public void Dispose()
        {
            foreach (var (format, handle) in copies)
            {
                if (format is 2 or 9 or 0x82) DeleteObject(handle);
                else if (format is 14 or 0x8E) DeleteEnhMetaFile(handle);
                else
                {
                    if (format is 3 or 0x83)
                    {
                        nint meta = GlobalLock(handle);
                        if (meta != 0) { DeleteMetaFile(Marshal.ReadIntPtr(meta, 16)); GlobalUnlock(handle); }
                    }
                    GlobalFree(handle);
                }
            }
        }
    }

    static async Task Open(nint owner)
    {
        for (int i = 0; i < 20; i++)
        {
            if (OpenClipboard(owner)) return;
            await Task.Delay(25);
        }
        throw new InvalidOperationException("Clipboard busy. Try again.");
    }

    public readonly record struct Target(nint Window, int Pid)
    {
        public static Target Capture(nint window)
        {
            GetWindowThreadProcessId(window, out int pid);
            return new(window, pid);
        }

        public static Target Current => Capture(GetForegroundWindow());

        public void CheckFocus()
        {
            if (Window == 0 || Pid == 0 || Current != this)
                throw new InvalidOperationException("The original window lost focus.");
        }

        public async Task Prepare(int browserPid, CancellationToken ct)
        {
            if (Pid == 0 || Pid == Environment.ProcessId || Pid == browserPid ||
                Capture(Window) != this || IsIconic(Window))
                throw new InvalidOperationException("Choose a text field outside Voiceline's browser.");

            // Only reclaim focus from our own Chrome instance. If the user switched to
            // another app, wait for a brief transition and then offer a manual paste.
            if (browserPid != 0 && Current.Pid == browserPid)
                SetForegroundWindow(Window);
            for (int i = 0; i < 40 && Current != this; i++)
                await Task.Delay(20, ct);
            CheckFocus();
        }
    }

    static async Task WaitForKeys(CancellationToken ct)
    {
        for (int i = 0; i < 75 && ModifiersDown(); i++) await Task.Delay(20, ct);
        if (ModifiersDown()) throw new InvalidOperationException("Release modifier keys before pasting.");
    }

    public static async Task Into(nint owner, Target target, int browserPid, string text,
        Action dispatched, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        await WaitForKeys(ct);
        await target.Prepare(browserPid, ct);
        using var saved = new Snapshot();
        var bytes = Encoding.Unicode.GetBytes(text.ReplaceLineEndings("\r\n") + "\0");
        await Open(owner);
        try
        {
            ct.ThrowIfCancellationRequested();
            target.CheckFocus();
            saved.Capture();
            target.CheckFocus();
            nint block = GlobalAlloc(2, (nuint)bytes.Length);
            if (block == 0) throw new OutOfMemoryException();
            try
            {
                nint dest = GlobalLock(block);
                if (dest == 0) throw new OutOfMemoryException();
                try { Marshal.Copy(bytes, 0, dest, bytes.Length); }
                finally { GlobalUnlock(block); }
                if (!EmptyClipboard()) throw new InvalidOperationException("Cannot prepare clipboard.");
                if (SetClipboardData(Unicode, block) == 0)
                {
                    saved.Restore();
                    throw new InvalidOperationException("Cannot put dictation on the clipboard.");
                }
                block = 0; // Clipboard owns the allocation now.
            }
            finally { if (block != 0) GlobalFree(block); }
        }
        finally { CloseClipboard(); }

        try
        {
            await Task.Delay(35, ct);
            await WaitForKeys(ct);
            target.CheckFocus();
            // Windows may synthesize other text formats when CloseClipboard runs.
            // EmptyClipboard assigns ownership to our private window. A different
            // writer replaces that owner, even when it copies the same text.
            if (GetClipboardOwner() != owner)
                throw new InvalidOperationException("Another app replaced the clipboard.");
            KeyInput[] keys = [new(17), new(86), new(86, true), new(17, true)];
            if (SendInput(4, keys, 40) != 4)
                throw new InvalidOperationException("Windows blocked paste into this application.");
            dispatched();
            await Task.Delay(225);
        }
        finally
        {
            if (GetClipboardOwner() == owner)
            {
                await Open(owner);
                try { if (GetClipboardOwner() == owner) saved.Restore(); }
                finally { CloseClipboard(); }
            }
        }
    }

    static bool ModifiersDown() => ShortcutHook.Down(16) || ShortcutHook.Down(17) ||
        ShortcutHook.Down(18) || ShortcutHook.Down(91) || ShortcutHook.Down(92);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct KeyInput(ushort key, bool up = false)
    {
        [FieldOffset(0)] public uint Type = 1;
        [FieldOffset(8)] public ushort Key = key;
        [FieldOffset(12)] public uint Flags = up ? 2u : 0u;
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, KeyInput[] inputs, int size);
    [DllImport("user32.dll")] static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] static extern nint SetClipboardData(uint format, nint value);
    [DllImport("user32.dll")] static extern nint GetClipboardOwner();
    [DllImport("ole32.dll")] static extern nint OleDuplicateData(nint source, ushort format, uint flags);
    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint memory);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteEnhMetaFile(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteMetaFile(nint obj);
}

