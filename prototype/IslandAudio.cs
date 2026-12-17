using System.IO;
using System.Runtime.InteropServices;

namespace MacDockPrototype;

internal static partial class SystemState
{
    // Legacy players may have an audio stream but no media transport session.
    // Inspect session state only, never capture audio. Called on an MTA worker.
    internal static Dictionary<uint, string> ActiveAudioApps()
    {
        var apps = new Dictionary<uint, string>();
        IMMDeviceEnumeratorFull? devices = null;
        IMMDevice? device = null;
        object? manager = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            devices = CreateEnumerator();
            var iid = typeof(IAudioSessionManager2).GUID;
            if (devices == null || devices.GetDefaultAudioEndpoint(0, 1, out device) < 0 || device == null ||
                device.Activate(ref iid, 1, IntPtr.Zero, out manager) < 0 || manager is not IAudioSessionManager2 audio ||
                audio.GetSessionEnumerator(out sessions) < 0 || sessions == null || sessions.GetCount(out int count) < 0)
                return apps;
            for (int i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var session) < 0 || session == null) continue;
                try
                {
                    if (session is IAudioSessionControl2 control && control.GetState(out var state) >= 0 && state == 1 &&
                        control.GetProcessId(out uint pid) >= 0 && pid != 0 && Native.GetProcessPath(pid) is { } path)
                        apps[pid] = Path.GetFileNameWithoutExtension(path);
                }
                finally { Marshal.ReleaseComObject(session); }
            }
        }
        catch (COMException) { }
        finally
        {
            if (sessions != null) Marshal.ReleaseComObject(sessions);
            if (manager != null) Marshal.ReleaseComObject(manager);
            if (device != null) Marshal.ReleaseComObject(device);
            if (devices != null) Marshal.ReleaseComObject(devices);
        }
        return apps;
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object? session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
