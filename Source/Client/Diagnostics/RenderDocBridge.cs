using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Vostok.Diagnostics;

/// <summary>
/// Zero-overhead dynamic RenderDoc In-Application API (v1.4.1 / v1.1.2 compatible) bridge.
/// Probes an already-injected renderdoc.dll via GetModuleHandleW without ever loading or crashing when absent.
/// </summary>
internal static class RenderDocBridge
{
    private const int Version141 = 10401;
    private const int Version112 = 10102;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetApiDelegate(int version, out IntPtr apiPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetApiVersionDelegate(out int major, out int minor, out int patch);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetCaptureFilePathTemplateDelegate([MarshalAs(UnmanagedType.LPStr)] string pathTemplate);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetNumCapturesDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetCaptureDelegate(uint idx, byte[] filename, ref uint pathLength, out ulong timestamp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TriggerCaptureDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TriggerMultiFrameCaptureDelegate(uint numFrames);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint IsFrameCapturingDelegate();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    private static bool probed;
    private static bool available;
    private static string apiVersion = "none";
    private static SetCaptureFilePathTemplateDelegate setTemplate;
    private static GetNumCapturesDelegate getNumCaptures;
    private static GetCaptureDelegate getCapture;
    private static TriggerCaptureDelegate triggerCapture;
    private static TriggerMultiFrameCaptureDelegate triggerMulti;
    private static IsFrameCapturingDelegate isCapturing;

    internal static bool Available { get { EnsureProbed(); return available; } }
    internal static string ApiVersion { get { EnsureProbed(); return apiVersion; } }

    internal static void EnsureProbed()
    {
        if (probed) return;
        probed = true;
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            IntPtr mod = GetModuleHandleW("renderdoc.dll");
            if (mod == IntPtr.Zero) return;
            IntPtr proc = GetProcAddress(mod, "RENDERDOC_GetAPI");
            if (proc == IntPtr.Zero) return;

            var getApi = Marshal.GetDelegateForFunctionPointer<GetApiDelegate>(proc);
            IntPtr apiPtr = IntPtr.Zero;
            int ok = getApi(Version141, out apiPtr);
            if (ok != 1 || apiPtr == IntPtr.Zero)
                ok = getApi(Version112, out apiPtr);
            if (ok != 1 || apiPtr == IntPtr.Zero) return;

            T ReadSlot<T>(int index) where T : Delegate
            {
                IntPtr fn = Marshal.ReadIntPtr(apiPtr, index * IntPtr.Size);
                return fn == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(fn);
            }

            var getVer = ReadSlot<GetApiVersionDelegate>(0);
            setTemplate = ReadSlot<SetCaptureFilePathTemplateDelegate>(11);
            getNumCaptures = ReadSlot<GetNumCapturesDelegate>(13);
            getCapture = ReadSlot<GetCaptureDelegate>(14);
            triggerCapture = ReadSlot<TriggerCaptureDelegate>(15);
            isCapturing = ReadSlot<IsFrameCapturingDelegate>(20);
            triggerMulti = ReadSlot<TriggerMultiFrameCaptureDelegate>(22);

            if (triggerCapture == null) return;
            if (getVer != null)
            {
                getVer(out int maj, out int min, out int pat);
                apiVersion = $"{maj}.{min}.{pat}";
            }
            available = true;
        }
        catch
        {
            available = false;
        }
    }

    internal static bool Trigger(string pathTemplate, uint frames, out uint previousCount, out string message)
    {
        EnsureProbed();
        previousCount = 0;
        if (!available)
        {
            message = "renderdoc.dll is not injected into Barotrauma. Launch Barotrauma via RenderDoc UI or renderdoccmd capture to enable GPU .rdc capture.";
            return false;
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(pathTemplate))
                setTemplate?.Invoke(pathTemplate);
            previousCount = getNumCaptures?.Invoke() ?? 0u;
            if (frames > 1 && triggerMulti != null)
                triggerMulti(frames);
            else
                triggerCapture();
            message = $"RenderDoc capture triggered ({Math.Max(1u, frames)} frame(s)).";
            return true;
        }
        catch (Exception ex)
        {
            message = "RenderDoc trigger failed: " + ex.Message;
            return false;
        }
    }

    internal static uint CaptureCount => Available && getNumCaptures != null ? getNumCaptures() : 0u;
    internal static bool IsCapturing => Available && isCapturing != null && isCapturing() != 0;

    internal static bool TryGetLatestCapture(out string path, out ulong timestamp)
    {
        path = null;
        timestamp = 0;
        if (!Available || getNumCaptures == null || getCapture == null) return false;
        uint count = getNumCaptures();
        if (count == 0) return false;
        uint len = 0;
        if (getCapture(count - 1, null, ref len, out timestamp) == 0 || len == 0) return false;
        byte[] buf = new byte[len + 1];
        if (getCapture(count - 1, buf, ref len, out timestamp) == 0) return false;
        int nul = Array.IndexOf(buf, (byte)0);
        path = Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : (int)Math.Min(len, (uint)buf.Length));
        return true;
    }
}
