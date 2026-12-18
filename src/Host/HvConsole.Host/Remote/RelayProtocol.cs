// ============================================================================
// RelayProtocol.cs - VMStream Remote AF_HYPERV Relay wire constants
// Client (HvSocketTransport on the viewer PC) <-> Relay (HvConsole.Host.exe --relay
// on the remote Hyper-V host), carried inside an NTLM/Negotiate EncryptAndSign
// NegotiateStream over TCP:
//   Client -> Relay : Hello  { u32 Magic 'VMSR', u16 Version, u16 Reserved, GUID VmId, GUID ServiceId }
//   Relay  -> Client: Status { u8 Code, i32 Detail } (Listening, then GuestConnected)
//   After GuestConnected the stream is a transparent byte pipe to the guest AF_HYPERV socket.
// ============================================================================
namespace HvConsole.Host.Remote;

internal static class RelayProtocol
{
    public const uint HelloMagic = 0x52534D56u; // 'VMSR'
    public const ushort Version = 1;
    public const int HelloSize = 40;
    public const int StatusSize = 5;

    public const byte StatusListening = 0x01;
    public const byte StatusGuestConnected = 0x02;
    public const byte StatusVersionMismatch = 0xE1;
    public const byte StatusBindFailed = 0xE2;
    public const byte StatusAccessDenied = 0xE3;
    public const byte StatusBadHello = 0xE4;
}
