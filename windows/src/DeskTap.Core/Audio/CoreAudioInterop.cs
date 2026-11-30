using System.Runtime.InteropServices;

namespace DeskTap.Core.Audio;

// ============ Core Audio COM 互操作（vtable 顺序必须与系统头文件一致）============
// 参考：mmdeviceapi.h / endpointvolume.h。所有方法使用 PreserveSig 返回 HRESULT，
// 失败不抛异常而是返回非 0，由上层转换为如实的结果。

public enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }

public enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct PROPERTYKEY
{
    public Guid FmtId;
    public uint Pid;
}

[StructLayout(LayoutKind.Explicit)]
public struct PROPVARIANT
{
    [FieldOffset(0)] public ushort Vt;
    [FieldOffset(8)] public IntPtr Pointer;
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorComObject
{
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr devices);

    [PreserveSig] int GetDefaultAudioEndpoint(
        EDataFlow dataFlow, ERole role,
        [MarshalAs(UnmanagedType.Interface)] out IMMDevice? endpoint);

    [PreserveSig] int GetDevice(
        [MarshalAs(UnmanagedType.LPWStr)] string id,
        [MarshalAs(UnmanagedType.Interface)] out IMMDevice? device);

    [PreserveSig] int RegisterEndpointNotificationCallback(
        [MarshalAs(UnmanagedType.Interface)] IMMNotificationClient client);

    [PreserveSig] int UnregisterEndpointNotificationCallback(
        [MarshalAs(UnmanagedType.Interface)] IMMNotificationClient client);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDevice
{
    [PreserveSig] int Activate(
        ref Guid iid, uint dwClsCtx, IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object? instance);

    [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore? properties);

    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);

    [PreserveSig] int GetState(out uint state);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);

    [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);

    [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);

    [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);

    [PreserveSig] int Commit();
}

[ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpointVolumeCallback
{
    [PreserveSig] int OnNotify(IntPtr notifyData);
}

[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);

    [PreserveSig] int OnDeviceAdded(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig] int OnDeviceRemoved(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig] int OnDefaultDeviceChanged(
        EDataFlow flow, ERole role,
        [MarshalAs(UnmanagedType.LPWStr)] string? defaultDeviceId);

    [PreserveSig] int OnPropertyValueChanged(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId, PROPERTYKEY key);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpointVolume
{
    [PreserveSig] int RegisterControlChangeNotify(
        [MarshalAs(UnmanagedType.Interface)] IAudioEndpointVolumeCallback callback);

    [PreserveSig] int UnregisterControlChangeNotify(
        [MarshalAs(UnmanagedType.Interface)] IAudioEndpointVolumeCallback callback);

    [PreserveSig] int GetChannelCount(out uint channelCount);

    [PreserveSig] int SetMasterVolumeLevel(float level, Guid eventContext);

    [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid eventContext);

    [PreserveSig] int GetMasterVolumeLevel(out float level);

    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);

    [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, Guid eventContext);

    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);

    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);

    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);

    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid eventContext);

    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);

    [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);

    [PreserveSig] int VolumeStepUp(Guid eventContext);

    [PreserveSig] int VolumeStepDown(Guid eventContext);

    [PreserveSig] int QueryHardwareSupport(out uint hardwareSupportMask);

    [PreserveSig] int GetVolumeRange(out float min, out float max, out float increment);
}

/// <summary>COM 常量与 P/Invoke 辅助。</summary>
internal static class CoreAudioInterop
{
    public static Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    public const uint ClsctxAll = 23;
    public const uint StgmRead = 0;
    public const uint DeviceStateActive = 0x1;
    public const ushort VtLpwstr = 31;
    public const int WmRenderRoleMultimedia = 0;

    public static PROPERTYKEY PkeyDeviceFriendlyName => new()
    {
        FmtId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        Pid = 14,
    };

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PROPVARIANT pv);

    /// <summary>Core Audio 标量（0.0–1.0）转 0–100 整数。</summary>
    public static int ScalarToPercent(float scalar) =>
        (int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f, MidpointRounding.AwayFromZero);

    public static float PercentToScalar(int percent) =>
        Math.Clamp(percent, 0, 100) / 100f;
}
