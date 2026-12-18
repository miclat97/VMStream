// ============================================================================
// HvSocketRelayServer.cs - Headless AF_HYPERV <-> TCP relay ("--relay" mode)
// Runs on a remote Hyper-V host. Guests always connect AF_HYPERV to
// HV_GUID_PARENT (their own host), so the relay binds the per-VM AF_HYPERV
// listener there and pipes it over an authenticated (NTLM/Negotiate,
// EncryptAndSign) TCP stream to the VMStream viewer:
//   VM -> AF_HYPERV -> remote host relay -> TCP -> viewer PC (HvSocketTransport)
// ============================================================================
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Principal;
using System.Threading;
using HvConsole.Host.Protocol;
using Microsoft.Win32;

namespace HvConsole.Host.Remote;

/// <summary>SOCKADDR_HV endpoint for managed System.Net.Sockets.Socket (AF_HYPERV = 34).</summary>
internal sealed class HyperVSocketEndPoint : EndPoint
{
    public const AddressFamily HyperV = (AddressFamily)34;
    public const ProtocolType HvProtocolRaw = (ProtocolType)1;
    private const int SockAddrHvSize = 36;

    public Guid VmId { get; }
    public Guid ServiceId { get; }

    public HyperVSocketEndPoint(Guid vmId, Guid serviceId)
    {
        VmId = vmId;
        ServiceId = serviceId;
    }

    public override AddressFamily AddressFamily => HyperV;

    public override SocketAddress Serialize()
    {
        var address = new SocketAddress(HyperV, SockAddrHvSize);
        byte[] vm = VmId.ToByteArray();
        byte[] svc = ServiceId.ToByteArray();
        for (int i = 0; i < 16; i++)
        {
            address[4 + i] = vm[i];
            address[20 + i] = svc[i];
        }
        return address;
    }

    public override EndPoint Create(SocketAddress socketAddress)
    {
        byte[] vm = new byte[16];
        byte[] svc = new byte[16];
        for (int i = 0; i < 16 && 20 + i < socketAddress.Size; i++)
        {
            vm[i] = socketAddress[4 + i];
            svc[i] = socketAddress[20 + i];
        }
        return new HyperVSocketEndPoint(new Guid(vm), new Guid(svc));
    }
}

internal static class HvSocketRelayServer
{
    private const string GuestCommunicationServicesKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices";
    private const string NonAdminSddl = "D:(A;;GA;;;AU)(A;;GA;;;SY)(A;;GA;;;BA)";
    private static readonly SecurityIdentifier HyperVAdministratorsSid = new("S-1-5-32-578");

    private static readonly string LogFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "VMStream",
        "relay.log"
    );

    private static readonly object LogLock = new();
    private static int _activeSessions;
    private static long _lastActivityTick = Environment.TickCount64;

    /// <summary>Runs the relay until idle timeout (0 = forever). Returns the process exit code.</summary>
    public static int Run(int port, int idleExitSeconds)
    {
        Log($"VMStream relay starting on TCP {port} (pid {Environment.ProcessId}, user {WindowsIdentity.GetCurrent().Name}, idle-exit {idleExitSeconds}s).");
        TryEnsureHvSocketServiceRegistration();
        TryEnsureFirewallRule(port);

        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.IPv6Any, port);
            listener.Server.DualMode = true;
            listener.Start(16);
        }
        catch (Exception ex)
        {
            Log($"Cannot listen on TCP {port}: {ex.Message} (another relay already running?). Exiting.");
            return 2;
        }

        while (true)
        {
            try
            {
                if (listener.Server.Poll(1_000_000, SelectMode.SelectRead))
                {
                    Socket client = listener.AcceptSocket();
                    Interlocked.Exchange(ref _lastActivityTick, Environment.TickCount64);
                    new Thread(() => HandleClient(client))
                    {
                        IsBackground = true,
                        Name = "VMStreamRelay-Client",
                        Priority = ThreadPriority.AboveNormal
                    }.Start();
                }
                else if (idleExitSeconds > 0 &&
                         Volatile.Read(ref _activeSessions) == 0 &&
                         Environment.TickCount64 - Interlocked.Read(ref _lastActivityTick) > idleExitSeconds * 1000L)
                {
                    Log("Idle timeout reached, exiting.");
                    listener.Stop();
                    return 0;
                }
            }
            catch (Exception ex)
            {
                Log($"Accept loop error: {ex.Message}");
                Thread.Sleep(500);
            }
        }
    }

    private static void HandleClient(Socket tcp)
    {
        Interlocked.Increment(ref _activeSessions);
        string remote = tcp.RemoteEndPoint?.ToString() ?? "?";
        Socket? hvListener = null;
        Socket? guest = null;
        NegotiateStream? stream = null;

        try
        {
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = 15000;
            tcp.SendTimeout = 15000;

            stream = new NegotiateStream(new NetworkStream(tcp, ownsSocket: true), leaveInnerStreamOpen: false);
            stream.AuthenticateAsServer(
                CredentialCache.DefaultNetworkCredentials,
                ProtectionLevel.EncryptAndSign,
                TokenImpersonationLevel.Identification);

            string who = stream.RemoteIdentity.Name ?? "?";
            if (!IsAuthorized(stream.RemoteIdentity))
            {
                Log($"{remote}: '{who}' is not Administrator / Hyper-V Administrator / relay owner - rejected.");
                WriteStatus(stream, RelayProtocol.StatusAccessDenied, 5);
                return;
            }

            Span<byte> hello = stackalloc byte[RelayProtocol.HelloSize];
            stream.ReadExactly(hello);
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hello);
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hello[4..]);
            if (magic != RelayProtocol.HelloMagic)
            {
                WriteStatus(stream, RelayProtocol.StatusBadHello, 0);
                return;
            }
            if (version != RelayProtocol.Version)
            {
                Log($"{remote}: relay protocol v{version} requested, this relay speaks v{RelayProtocol.Version}.");
                WriteStatus(stream, RelayProtocol.StatusVersionMismatch, RelayProtocol.Version);
                return;
            }

            var vmId = new Guid(hello.Slice(8, 16));
            var serviceId = new Guid(hello.Slice(24, 16));

            try
            {
                hvListener = new Socket(HyperVSocketEndPoint.HyperV, SocketType.Stream, HyperVSocketEndPoint.HvProtocolRaw);
                hvListener.Bind(new HyperVSocketEndPoint(vmId, serviceId));
                hvListener.Listen(1);
            }
            catch (SocketException ex)
            {
                Log($"{remote} ({who}): bind AF_HYPERV VM {vmId} / service {serviceId} failed: {ex.SocketErrorCode} ({ex.ErrorCode}).");
                WriteStatus(stream, RelayProtocol.StatusBindFailed, ex.ErrorCode);
                return;
            }

            WriteStatus(stream, RelayProtocol.StatusListening, 0);
            Log($"{remote} ({who}): waiting for guest VM {vmId} on service {serviceId}.");

            while (guest == null)
            {
                if (hvListener.Poll(500_000, SelectMode.SelectRead))
                {
                    guest = hvListener.Accept();
                }
                else if (tcp.Poll(0, SelectMode.SelectRead) && tcp.Available == 0)
                {
                    Log($"{remote}: viewer disconnected while waiting for guest.");
                    return;
                }
            }

            hvListener.Dispose();
            hvListener = null;

            guest.ReceiveBufferSize = 65536;
            guest.SendBufferSize = 65536;
            tcp.ReceiveTimeout = 0;
            tcp.SendTimeout = 0;

            WriteStatus(stream, RelayProtocol.StatusGuestConnected, 0);
            Log($"{remote}: guest VM {vmId} connected on service {serviceId}, relaying.");

            PumpBidirectional(stream, guest, tcp);
            Log($"{remote}: relay session for VM {vmId} / service {serviceId} ended.");
        }
        catch (AuthenticationException ex)
        {
            Log($"{remote}: authentication failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log($"{remote}: session error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { hvListener?.Dispose(); } catch { }
            try { guest?.Dispose(); } catch { }
            try { stream?.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
            Interlocked.Exchange(ref _lastActivityTick, Environment.TickCount64);
            Interlocked.Decrement(ref _activeSessions);
        }
    }

    private static void PumpBidirectional(NegotiateStream stream, Socket guest, Socket tcp)
    {
        var guestToViewer = new Thread(() =>
        {
            byte[] buffer = new byte[65536];
            try
            {
                int read;
                while ((read = guest.Receive(buffer)) > 0)
                {
                    stream.Write(buffer, 0, read);
                }
            }
            catch
            {
            }
            finally
            {
                try { tcp.Shutdown(SocketShutdown.Both); } catch { }
                try { guest.Shutdown(SocketShutdown.Both); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "VMStreamRelay-GuestToViewer",
            Priority = ThreadPriority.AboveNormal
        };
        guestToViewer.Start();

        byte[] viewerBuffer = new byte[65536];
        try
        {
            int read;
            while ((read = stream.Read(viewerBuffer, 0, viewerBuffer.Length)) > 0)
            {
                int offset = 0;
                while (offset < read)
                {
                    offset += guest.Send(viewerBuffer, offset, read - offset, SocketFlags.None);
                }
            }
        }
        catch
        {
        }
        finally
        {
            try { guest.Shutdown(SocketShutdown.Both); } catch { }
            try { tcp.Shutdown(SocketShutdown.Both); } catch { }
        }

        guestToViewer.Join(2000);
    }

    private static void WriteStatus(Stream stream, byte code, int detail)
    {
        Span<byte> status = stackalloc byte[RelayProtocol.StatusSize];
        status[0] = code;
        BinaryPrimitives.WriteInt32LittleEndian(status[1..], detail);
        stream.Write(status);
    }

    private static bool IsAuthorized(IIdentity identity)
    {
        if (identity is not WindowsIdentity windowsIdentity)
        {
            return false;
        }

        using WindowsIdentity self = WindowsIdentity.GetCurrent();
        if (windowsIdentity.User != null && windowsIdentity.User == self.User)
        {
            return true;
        }

        var principal = new WindowsPrincipal(windowsIdentity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator) || principal.IsInRole(HyperVAdministratorsSid);
    }

    /// <summary>Same keys as Register-HvSocketServices.ps1 (only created when missing; needs elevation).</summary>
    private static void TryEnsureHvSocketServiceRegistration()
    {
        foreach ((Guid serviceId, string elementName) in new[]
                 {
                     (HvProtocolConstants.AudioServiceGuid, "VMStream Hyper-V Console Audio Service (WaveRT 48kHz)"),
                     (HvProtocolConstants.TouchServiceGuid, "VMStream Hyper-V Console Multi-Touch HID Service (VHF)")
                 })
        {
            string keyPath = $@"{GuestCommunicationServicesKey}\{serviceId:D}";
            try
            {
                using RegistryKey? existing = Registry.LocalMachine.OpenSubKey(keyPath);
                if (existing != null)
                {
                    continue;
                }

                using RegistryKey created = Registry.LocalMachine.CreateSubKey(keyPath, writable: true);
                created.SetValue("ElementName", elementName, RegistryValueKind.String);
                created.SetValue("Sddl", NonAdminSddl, RegistryValueKind.String);
                Log($"Registered AF_HYPERV service {serviceId:D}.");
            }
            catch (Exception ex)
            {
                Log($"AF_HYPERV service {serviceId:D} is not registered and cannot be registered ({ex.Message}). Run Register-HvSocketServices.ps1 on this host.");
            }
        }
    }

    private static void TryEnsureFirewallRule(int port)
    {
        string ruleName = $"VMStream Relay (TCP {port})";
        try
        {
            if (RunNetsh($"advfirewall firewall show rule name=\"{ruleName}\"") == 0)
            {
                return;
            }

            int rc = RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={port} profile=any");
            Log(rc == 0 ? $"Added firewall rule '{ruleName}'." : $"Cannot add firewall rule '{ruleName}' (netsh exit {rc}).");
        }
        catch (Exception ex)
        {
            Log($"Firewall rule check failed: {ex.Message}");
        }
    }

    private static int RunNetsh(string arguments)
    {
        using Process? process = Process.Start(new ProcessStartInfo("netsh.exe", arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (process == null) return -1;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit(10000);
        return process.HasExited ? process.ExitCode : -1;
    }

    private static void Log(string message)
    {
        Debug.WriteLine($"[HvSocketRelayServer] {message}");
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
                var info = new FileInfo(LogFilePath);
                if (info.Exists && info.Length > 1024 * 1024)
                {
                    File.Delete(LogFilePath);
                }
                File.AppendAllText(LogFilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
}
