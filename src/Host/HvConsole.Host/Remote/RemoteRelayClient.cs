// ============================================================================
// RemoteRelayClient.cs - Viewer side of the VMStream remote AF_HYPERV relay
// Connects TCP to "HvConsole.Host.exe --relay" on the remote Hyper-V host,
// authenticates with NTLM/Negotiate (EncryptAndSign) using the --computer
// credentials (or the current Windows logon), requests VmId + ServiceId and
// returns the stream once the guest's AF_HYPERV socket is connected.
// ============================================================================
using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;

namespace HvConsole.Host.Remote;

internal static class RemoteRelayClient
{
    private const int ConnectTimeoutMs = 3000;
    private const int AuthTimeoutMs = 15000;

    /// <summary>
    /// Returns an authenticated stream piped to the guest AF_HYPERV socket, or null (caller retries).
    /// Auto-starts / redeploys the relay on the remote host when it is not reachable or incompatible.
    /// </summary>
    public static Stream? ConnectAndWaitForGuest(RemoteHostConnection host, Guid vmId, Guid serviceId, Func<bool> keepRunning)
    {
        TcpClient? tcp = null;
        NegotiateStream? stream = null;
        try
        {
            tcp = new TcpClient { NoDelay = true };
            bool tcpConnected;
            try
            {
                tcpConnected = tcp.ConnectAsync(host.ComputerName, host.RelayPort).Wait(ConnectTimeoutMs) && tcp.Connected;
            }
            catch
            {
                tcpConnected = false;
            }

            if (!tcpConnected)
            {
                tcp.Dispose();
                tcp = null;
                host.EnsureRelayProcess(forceRestart: false);
                return null;
            }

            Socket socket = tcp.Client;
            socket.ReceiveTimeout = AuthTimeoutMs;
            socket.SendTimeout = AuthTimeoutMs;

            stream = new NegotiateStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            // Empty target name => NTLM (works with IP addresses, workgroup hosts and relays not running as SYSTEM)
            stream.AuthenticateAsClient(host.RelayCredential, string.Empty, ProtectionLevel.EncryptAndSign, TokenImpersonationLevel.Identification);

            Span<byte> hello = stackalloc byte[RelayProtocol.HelloSize];
            BinaryPrimitives.WriteUInt32LittleEndian(hello, RelayProtocol.HelloMagic);
            BinaryPrimitives.WriteUInt16LittleEndian(hello[4..], RelayProtocol.Version);
            vmId.TryWriteBytes(hello.Slice(8, 16));
            serviceId.TryWriteBytes(hello.Slice(24, 16));
            stream.Write(hello);

            Span<byte> status = stackalloc byte[RelayProtocol.StatusSize];
            while (keepRunning())
            {
                if (!socket.Poll(500_000, SelectMode.SelectRead))
                {
                    continue;
                }

                stream.ReadExactly(status);
                byte code = status[0];
                int detail = BinaryPrimitives.ReadInt32LittleEndian(status[1..]);

                switch (code)
                {
                    case RelayProtocol.StatusListening:
                        host.ReportRelayError(null);
                        continue;

                    case RelayProtocol.StatusGuestConnected:
                        host.ReportRelayError(null);
                        socket.ReceiveTimeout = 0;
                        socket.SendTimeout = 0;
                        NegotiateStream connected = stream;
                        stream = null;
                        tcp = null;
                        return connected;

                    case RelayProtocol.StatusVersionMismatch:
                        host.ReportRelayError($"Relay on {host.DisplayName} speaks protocol v{detail}, restarting it with this build.");
                        host.EnsureRelayProcess(forceRestart: true);
                        return null;

                    case RelayProtocol.StatusAccessDenied:
                        host.ReportRelayError($"Relay on {host.DisplayName} rejected the credentials (need Administrators / Hyper-V Administrators).");
                        Thread.Sleep(5000);
                        return null;

                    case RelayProtocol.StatusBindFailed:
                        host.ReportRelayError($"Relay on {host.DisplayName}: AF_HYPERV bind failed (WSA {detail}) - VM already attached by another viewer, or service GUIDs not registered (Register-HvSocketServices.ps1).");
                        Thread.Sleep(3000);
                        return null;

                    default:
                        host.ReportRelayError($"Relay on {host.DisplayName} returned status 0x{code:X2} ({detail}).");
                        Thread.Sleep(3000);
                        return null;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            host.ReportRelayError($"Relay {host.ComputerName}:{host.RelayPort}: {ex.Message}");
            Thread.Sleep(1000);
            return null;
        }
        finally
        {
            try { stream?.Dispose(); } catch { }
            try { tcp?.Dispose(); } catch { }
        }
    }
}
