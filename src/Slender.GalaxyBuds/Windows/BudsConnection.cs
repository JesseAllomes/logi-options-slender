using System.Runtime.InteropServices;

namespace Slender.GalaxyBuds.Windows;

/// <summary>
/// Asks Windows whether a paired device is connected right now: BluetoothFindFirstDevice over all radios, connected devices only and
/// never an inquiry, so it reads what Windows already knows and sends nothing by radio. (BluetoothGetDeviceInfo is not used: its
/// documentation does not allow a null radio.) True or false is an answer; null means Windows could not be asked.
/// </summary>
public static unsafe partial class BudsConnection
{
    private const int ErrorNoMoreItems = 259;
    private const ulong AddressMask = 0xFFFF_FFFF_FFFF;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceInfo
    {
        public uint Size;
        public ulong Address;
        public uint ClassOfDevice;
        public int Connected, Remembered, Authenticated;
        public fixed ushort LastSeen[8];
        public fixed ushort LastUsed[8];
        public fixed ushort Name[248];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SearchParams
    {
        public uint Size;
        public int ReturnAuthenticated, ReturnRemembered, ReturnUnknown, ReturnConnected, IssueInquiry;
        public byte TimeoutMultiplier;
        public nint Radio;
    }

    [LibraryImport("bthprops.cpl", SetLastError = true)]
    private static partial nint BluetoothFindFirstDevice(SearchParams* search, DeviceInfo* info);

    [LibraryImport("bthprops.cpl", SetLastError = true)]
    private static partial int BluetoothFindNextDevice(nint find, DeviceInfo* info);

    [LibraryImport("bthprops.cpl")]
    private static partial int BluetoothFindDeviceClose(nint find);

    [LibraryImport("bthprops.cpl", SetLastError = true)]
    private static partial nint BluetoothFindFirstRadio(uint* findParams, nint* radio);

    [LibraryImport("bthprops.cpl")]
    private static partial int BluetoothFindRadioClose(nint find);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);

    public static bool? IsConnected(ulong address)
    {
        var search = new SearchParams { Size = (uint)sizeof(SearchParams), ReturnConnected = 1 };
        var info = new DeviceInfo { Size = (uint)sizeof(DeviceInfo) };
        nint find = BluetoothFindFirstDevice(&search, &info);
        if (find == 0)
            return WhenNothingFound(Marshal.GetLastPInvokeError(), HasRadio);
        try
        {
            do
            {
                if ((info.Address & AddressMask) == (address & AddressMask)) return info.Connected != 0; // the address is 6 bytes
            }
            while (BluetoothFindNextDevice(find, &info) != 0);

            // The list ran out; a missing radio gives the same code, but then the first call would have found nothing.
            return Marshal.GetLastPInvokeError() == ErrorNoMoreItems ? false : null;
        }
        finally
        {
            BluetoothFindDeviceClose(find);
        }
    }

    /// <summary>Nothing found: "not connected" only when the list simply ended and there is a radio; otherwise Windows could not be asked.</summary>
    internal static bool? WhenNothingFound(int error, Func<bool> hasRadio) => error == ErrorNoMoreItems && hasRadio() ? false : null;

    /// <summary>"Nothing found" is only an answer when there is a radio to have connected it.</summary>
    private static bool HasRadio()
    {
        uint findParams = sizeof(uint); // BLUETOOTH_FIND_RADIO_PARAMS is its own size only
        nint radio = 0;
        nint find = BluetoothFindFirstRadio(&findParams, &radio);
        if (find == 0) return false;
        CloseHandle(radio);
        BluetoothFindRadioClose(find);
        return true;
    }
}
