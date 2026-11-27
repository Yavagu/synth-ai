using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Synth.Core;

namespace Synth.Browser;

// Only the dedicated profile belongs to our job. Never enumerate or close personal Chrome tabs.
internal sealed class ChromeProcess : IDisposable
{
    private nint desktop, job;
    private Process? browser;
    public bool Alive => browser is { HasExited: false };
    public int ProcessId => Alive ? browser!.Id : 0;
    public string Session { get; } = Guid.NewGuid().ToString("N");

    static string Executable()
    {
        const string key = @"\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe";
        string[] paths = [
            Registry.GetValue("HKEY_CURRENT_USER" + key, "", "") as string ?? "",
            Registry.GetValue("HKEY_LOCAL_MACHINE" + key, "", "") as string ?? "",
            .. new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData }.Select(folder =>
                Path.Combine(Environment.GetFolderPath(folder), @"Google\Chrome\Application\chrome.exe"))
        ];
        return paths.Select(p => p.Trim('"')).FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("Install Google Chrome first.");
    }

    public static Task<ChromeProcess> Launch(bool hidden, string urls)
    {
        var result = new TaskCompletionSource<ChromeProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Keep CreateDesktop and all desktop-specific setup off the tray thread.
        var thread = new Thread(() =>
        {
            var instance = new ChromeProcess();
            try { instance.Start(hidden, urls); result.SetResult(instance); }
            catch (Exception e) { instance.Dispose(); result.SetException(e); }
        }) { IsBackground = true };
        thread.Start();
        return result.Task;
    }

    void Start(bool hidden, string urls)
    {
        string chrome = Executable();
        var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (hidden)
        {
            string name = "Synth-" + Session;
            desktop = CreateDesktopW(name, 0, 0, 0, 0x1FF, 0);
            Require(desktop != 0);
            info.Desktop = @"WinSta0\" + name;
        }
        job = CreateJobObjectW(0, null);
        Require(job != 0);
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE protects against a recording surviving a tray crash.
        var limits = new ExtendedLimits { Flags = 0x2000 };
        Require(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()));

        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            variables[(string)entry.Key] = (string)entry.Value!;
        variables[Protocol.SessionVariable] = Session;
        var environment = string.Join('\0', variables.Select(kv => kv.Key + "=" + kv.Value)) + "\0\0";
        var profile = Path.Combine(Preferences.Home, "Chrome");
        // The isolated desktop is off-screen, but its active tab drives live dictation.
        string backgroundFlags = hidden
            ? "--disable-background-timer-throttling --disable-backgrounding-occluded-windows --disable-renderer-backgrounding "
            : "";
        var command = new StringBuilder($"\"{chrome}\" --user-data-dir=\"{profile}\" --no-first-run " +
            $"--no-default-browser-check --disable-background-mode {backgroundFlags}--new-window {urls}");
        nint block = Marshal.StringToHGlobalUni(environment);
        try
        {
            // Create suspended, then bind to the job before any child can be spawned.
            Require(CreateProcessW(chrome, command, 0, 0, false, 0x404, block, null, ref info, out var pi));
            try
            {
                Require(AssignProcessToJobObject(job, pi.Process));
                browser = Process.GetProcessById(pi.Pid);
                Require(ResumeThread(pi.Thread) != uint.MaxValue);
            }
            catch { TerminateProcess(pi.Process, 1); throw; }
            finally { CloseHandle(pi.Thread); CloseHandle(pi.Process); }
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    public async Task Shutdown()
    {
        try
        {
            if (!Alive) return;
            EnumDesktopWindows(desktop, (window, _) =>
            {
                GetWindowThreadProcessId(window, out int pid);
                if (pid == browser!.Id && IsWindowVisible(window)) PostMessageW(window, 0x10, 0, 0);
                return true;
            }, 0);
            using var timeout = new CancellationTokenSource(3500);
            try { await browser!.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                // Wait for profile locks to be released before launching on the other desktop.
                CloseHandle(job);
                job = 0;
                await Task.Run(() => browser!.WaitForExit(3000));
            }
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (job != 0) { CloseHandle(job); job = 0; }
        if (desktop != 0) { CloseDesktop(desktop); desktop = 0; }
        browser?.Dispose();
        browser = null;
    }

    static void Require(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // The application is x64 only. LimitFlags is at offset 16 in JOBOBJECT_EXTENDED_LIMIT_INFORMATION.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    struct ExtendedLimits { [FieldOffset(16)] public uint Flags; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public nint Process, Thread; public int Pid, Tid; }
    delegate bool WindowCallback(nint window, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint attributes);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(nint desktop, WindowCallback action, nint data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint msg, nint w, nint l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string file, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inherit, uint flags, nint environment, string? cwd,
        ref StartupInfo startupInfo, out ProcessInfo processInfo);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(nint job, int kind, ref ExtendedLimits info, int length);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(nint process, int code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
}

