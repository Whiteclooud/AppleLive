using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace AppleLive.Device.Windows.Wpd;

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;
}

[StructLayout(LayoutKind.Explicit)]
internal struct PROPVARIANT
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(2)] public ushort wReserved1;
    [FieldOffset(4)] public ushort wReserved2;
    [FieldOffset(6)] public ushort wReserved3;
    [FieldOffset(8)] public IntPtr ptrVal;
    [FieldOffset(8)] public ulong ulongVal;
    [FieldOffset(8)] public long longVal;
    [FieldOffset(8)] public uint uintVal;
    [FieldOffset(8)] public int intVal;
    [FieldOffset(8)] public double doubleVal;
    [FieldOffset(16)] public IntPtr ptrVal2;
}

internal static class WpdGuids
{
    public static readonly Guid ClsidPortableDeviceManager = new("0AF10CEC-2ECD-4B92-9581-34F6AE0637F3");
    public static readonly Guid ClsidPortableDevice = new("728A21C5-3D9E-48D7-9810-864848F0F404");
    public static readonly Guid ClsidPortableDeviceFtm = new("F7C0039A-4762-488A-B4B3-760EF9A1BA9B");
    public static readonly Guid ClsidPortableDeviceValues = new("0C15D503-D017-47CE-9016-7B3F978721CC");
    public static readonly Guid ClsidPortableDeviceKeyCollection = new("DE2D022D-2480-43BE-97F0-D1FA2CF98F4F");

    public static readonly Guid WpdContentTypeFolder = new("27E2E392-A111-48E0-AB0C-E17705A05F85");
    public static readonly Guid WpdContentTypeFunctionalObject = new("99ED0160-17FF-4C44-9D98-1D7A6F941921");

    // WPD_OBJECT_PROPERTIES_V1: EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C
    private static readonly Guid FmtObjProps = new("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C");
    // WPD_CLIENT_INFORMATION_PROPERTIES_V1: 204D9F0C-2292-4080-9F42-40664E70F859
    private static readonly Guid FmtClientInfo = new("204D9F0C-2292-4080-9F42-40664E70F859");
    // WPD_RESOURCE_DEFAULT: E81E79BE-34F0-41BF-B53F-F1A06AE87842
    private static readonly Guid FmtResourceDefault = new("E81E79BE-34F0-41BF-B53F-F1A06AE87842");

    public static readonly PROPERTYKEY WPD_OBJECT_NAME = new() { fmtid = FmtObjProps, pid = 4 };
    public static readonly PROPERTYKEY WPD_OBJECT_PERSISTENT_UNIQUE_ID = new() { fmtid = FmtObjProps, pid = 5 };
    public static readonly PROPERTYKEY WPD_OBJECT_CONTENT_TYPE = new() { fmtid = FmtObjProps, pid = 7 };
    public static readonly PROPERTYKEY WPD_OBJECT_SIZE = new() { fmtid = FmtObjProps, pid = 11 };
    public static readonly PROPERTYKEY WPD_OBJECT_ORIGINAL_FILE_NAME = new() { fmtid = FmtObjProps, pid = 12 };
    public static readonly PROPERTYKEY WPD_OBJECT_DATE_CREATED = new() { fmtid = FmtObjProps, pid = 18 };
    public static readonly PROPERTYKEY WPD_OBJECT_DATE_MODIFIED = new() { fmtid = FmtObjProps, pid = 19 };

    public static readonly PROPERTYKEY WPD_CLIENT_NAME = new() { fmtid = FmtClientInfo, pid = 2 };
    public static readonly PROPERTYKEY WPD_CLIENT_MAJOR_VERSION = new() { fmtid = FmtClientInfo, pid = 3 };
    public static readonly PROPERTYKEY WPD_CLIENT_MINOR_VERSION = new() { fmtid = FmtClientInfo, pid = 4 };
    public static readonly PROPERTYKEY WPD_CLIENT_REVISION = new() { fmtid = FmtClientInfo, pid = 5 };
    public static readonly PROPERTYKEY WPD_CLIENT_SECURITY_QUALITY_OF_SERVICE = new() { fmtid = FmtClientInfo, pid = 8 };
    public static readonly PROPERTYKEY WPD_CLIENT_DESIRED_ACCESS = new() { fmtid = FmtClientInfo, pid = 9 };

    public static readonly PROPERTYKEY WPD_RESOURCE_DEFAULT = new() { fmtid = FmtResourceDefault, pid = 0 };

    public const uint GenericRead = 0x80000000;
    public const uint FileShareRead = 0x00000001;
    public const uint StgmRead = 0x00000000;
    public const uint SecurityImpersonation = 2 << 16;
}

internal static class WpdNativeMethods
{
    [DllImport("ole32.dll")]
    internal static extern int PropVariantClear(ref PROPVARIANT pvar);

    internal static object? CreateComInstance(Guid clsid)
    {
        var type = Type.GetTypeFromCLSID(clsid)
            ?? throw new InvalidOperationException($"无法解析 COM CLSID: {clsid}");
        return Activator.CreateInstance(type);
    }
}

[ComImport]
[Guid("A1567595-4C2F-4574-A6FA-ECEF917B9A40")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceManager
{
    void GetDevices([In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[]? pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
    void RefreshDeviceList();
    void GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IntPtr pDeviceFriendlyName, ref uint pcchDeviceFriendlyName);
    void GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IntPtr pDeviceDescription, ref uint pcchDeviceDescription);
    void GetDeviceManufacturer([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IntPtr pDeviceManufacturer, ref uint pcchDeviceManufacturer);
    void GetDeviceProperty([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, [MarshalAs(UnmanagedType.LPWStr)] string pszDevicePropertyName, IntPtr pData, ref uint pcbData, ref uint pdwType);
    void GetPrivateDevices([In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[]? pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
}

[ComImport]
[Guid("625E2DF8-6392-4CF0-9AD1-3CFA5F17775C")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevice
{
    void Open([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IPortableDeviceValues pClientInfo);
    void SendCommand(uint dwFlags, IPortableDeviceValues pParameters, out IPortableDeviceValues ppResults);
    void Content(out IPortableDeviceContent ppContent);
    void Capabilities(out IntPtr ppCapabilities);
    void Cancel();
    void Close();
    void Advise(uint dwFlags, IntPtr pCallback, IPortableDeviceValues? pParameters, [MarshalAs(UnmanagedType.LPWStr)] out string ppszCookie);
    void Unadvise([MarshalAs(UnmanagedType.LPWStr)] string pszCookie);
    void GetPnPDeviceID([MarshalAs(UnmanagedType.LPWStr)] out string ppszPnPDeviceID);
}

[ComImport]
[Guid("6A96ED84-7C73-4480-9938-BF5AF477D426")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceContent
{
    void EnumObjects(uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string pszParentObjectID, IPortableDeviceValues? pFilter, out IEnumPortableDeviceObjectIDs ppEnum);
    void Properties(out IPortableDeviceProperties ppProperties);
    void Transfer(out IPortableDeviceResources ppResources);
    void CreateObjectWithPropertiesOnly(IPortableDeviceValues pValues, [MarshalAs(UnmanagedType.LPWStr)] out string ppszObjectID);
    void CreateObjectWithPropertiesAndData(IPortableDeviceValues pValues, out IStream ppData, ref uint pdwOptimalWriteBufferSize, [MarshalAs(UnmanagedType.LPWStr)] ref string? ppszCookie);
    void Delete(uint dwOptions, IPortableDevicePropVariantCollection pObjectIDs, out IPortableDevicePropVariantCollection ppResults);
    void GetObjectIDsFromPersistentUniqueIDs(IPortableDevicePropVariantCollection pPersistentUniqueIDs, out IPortableDevicePropVariantCollection ppObjectIDs);
    void Cancel();
    void Move(IPortableDevicePropVariantCollection pObjectIDs, [MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID, out IPortableDevicePropVariantCollection ppResults);
    void Copy(IPortableDevicePropVariantCollection pObjectIDs, [MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID, out IPortableDevicePropVariantCollection ppResults);
}

[ComImport]
[Guid("10ECE955-CF41-4728-BFA0-41EEDF1BBF19")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEnumPortableDeviceObjectIDs
{
    [PreserveSig]
    int Next(uint cObjects, [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pObjIDs, out uint pcFetched);
    void Skip(uint cObjects);
    void Reset();
    void Clone(out IEnumPortableDeviceObjectIDs ppEnum);
    void Cancel();
}

[ComImport]
[Guid("7F6D695C-03DF-4439-A809-59266BEEE3A6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceProperties
{
    void GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);
    void GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PROPERTYKEY Key, out IPortableDeviceValues ppAttributes);
    void GetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection? pKeys, out IPortableDeviceValues ppValues);
    void SetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceValues pValues, out IPortableDeviceValues ppResults);
    void Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);
    void Cancel();
}

[ComImport]
[Guid("DADA2357-E0AD-492E-98DB-DD61C53BA353")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceKeyCollection
{
    void GetCount(out uint pcElems);
    void GetAt(uint dwIndex, out PROPERTYKEY pKey);
    void Add(ref PROPERTYKEY Key);
    void Clear();
    void RemoveAt(uint dwIndex);
}

[ComImport]
[Guid("6848F6F2-3155-4F86-B6F5-263EEEAB3143")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceValues
{
    void GetCount(out uint pcelt);
    void GetAt(uint index, out PROPERTYKEY pKey, out PROPVARIANT pValue);
    void SetValue(ref PROPERTYKEY key, ref PROPVARIANT pValue);
    [PreserveSig]
    int GetValue(ref PROPERTYKEY key, out PROPVARIANT pValue);
    void SetStringValue(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.LPWStr)] string Value);
    [PreserveSig]
    int GetStringValue(ref PROPERTYKEY key, out IntPtr pValue);
    void SetUnsignedIntegerValue(ref PROPERTYKEY key, uint Value);
    void GetUnsignedIntegerValue(ref PROPERTYKEY key, out uint pValue);
    void SetSignedIntegerValue(ref PROPERTYKEY key, int Value);
    void GetSignedIntegerValue(ref PROPERTYKEY key, out int pValue);
    void SetUnsignedLargeIntegerValue(ref PROPERTYKEY key, ulong Value);
    [PreserveSig]
    int GetUnsignedLargeIntegerValue(ref PROPERTYKEY key, out ulong pValue);
    void SetSignedLargeIntegerValue(ref PROPERTYKEY key, long Value);
    void GetSignedLargeIntegerValue(ref PROPERTYKEY key, out long pValue);
    void SetFloatValue(ref PROPERTYKEY key, float Value);
    void GetFloatValue(ref PROPERTYKEY key, out float pValue);
    void SetErrorValue(ref PROPERTYKEY key, int Value);
    void GetErrorValue(ref PROPERTYKEY key, out int pValue);
    void SetKeyValue(ref PROPERTYKEY key, ref PROPERTYKEY Value);
    void GetKeyValue(ref PROPERTYKEY key, out PROPERTYKEY pValue);
    void SetBoolValue(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.Bool)] bool Value);
    void GetBoolValue(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.Bool)] out bool pValue);
    void SetIUnknownValue(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.IUnknown)] object pValue);
    void GetIUnknownValue(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.IUnknown)] out object ppValue);
    void SetGuidValue(ref PROPERTYKEY key, ref Guid Value);
    [PreserveSig]
    int GetGuidValue(ref PROPERTYKEY key, out Guid pValue);
    void SetBufferValue(ref PROPERTYKEY key, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pValue, uint cbValue);
    void GetBufferValue(ref PROPERTYKEY key, out IntPtr ppValue, out uint pcbValue);
    void SetIPortableDeviceValuesValue(ref PROPERTYKEY key, IPortableDeviceValues pValue);
    void GetIPortableDeviceValuesValue(ref PROPERTYKEY key, out IPortableDeviceValues ppValue);
    void SetIPortableDevicePropVariantCollectionValue(ref PROPERTYKEY key, IPortableDevicePropVariantCollection pValue);
    void GetIPortableDevicePropVariantCollectionValue(ref PROPERTYKEY key, out IPortableDevicePropVariantCollection ppValue);
    void SetIPortableDeviceKeyCollectionValue(ref PROPERTYKEY key, IPortableDeviceKeyCollection pValue);
    void GetIPortableDeviceKeyCollectionValue(ref PROPERTYKEY key, out IPortableDeviceKeyCollection ppValue);
    void SetIPortableDeviceValuesCollectionValue(ref PROPERTYKEY key, IntPtr pValue);
    void GetIPortableDeviceValuesCollectionValue(ref PROPERTYKEY key, out IntPtr ppValue);
    void RemoveValue(ref PROPERTYKEY key);
    void CopyValuesFromPropertyStore(IntPtr pStore);
    void CopyValuesToPropertyStore(IntPtr pStore);
    void Clear();
}

[ComImport]
[Guid("89B2E422-4F1B-4316-BCEF-A44AFEA83EB3")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDevicePropVariantCollection
{
    void GetCount(out uint pcElems);
    void GetAt(uint dwIndex, out PROPVARIANT pValue);
    void Add(ref PROPVARIANT pValue);
    void GetType(out ushort pvt);
    void ChangeType(ushort vt);
    void Clear();
    void RemoveAt(uint dwIndex);
}

[ComImport]
[Guid("FD8878AC-D841-4D17-891C-E6829CDB6934")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPortableDeviceResources
{
    void GetSupportedResources([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceKeyCollection ppKeys);
    void GetResourceAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PROPERTYKEY Key, out IPortableDeviceValues ppResourceAttributes);
    void GetStream([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PROPERTYKEY Key, uint dwMode, ref uint pdwOptimalBufferSize, out IStream ppStream);
    void Delete([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys);
    void Cancel();
    void CreateResource([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IPortableDeviceValues ppResourceAttributes, out IStream ppData, [MarshalAs(UnmanagedType.LPWStr)] ref string? ppszCookie);
}
