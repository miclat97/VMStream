// ============================================================================
// RemoteHostConnection.cs - Remote Hyper-V Host Target (--computer)
// Holds the remote host name/IP + optional credentials (DOMAIN\user, \localuser,
// user@domain), opens CIM sessions over WS-Man (WinRM, same as Hyper-V Manager)
// with DCOM fallback and shows the native Windows credential prompt on access
// denied. Guest audio/touch reach this viewer directly over TCP (TCP fallback).
// ============================================================================
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace HvConsole.Host.Remote;

public sealed class RemoteHostConnection
{
    private const string Cimv2Namespace = @"root\cimv2";

    private const int CREDUIWIN_GENERIC = 0x1;
    private const int CRED_PACK_GENERIC_CREDENTIALS = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern int CredUIPromptForWindowsCredentials(
        ref CREDUI_INFO pUiInfo, int dwAuthError, ref uint pulAuthPackage,
        IntPtr pvInAuthBuffer, uint ulInAuthBufferSize,
        out IntPtr ppvOutAuthBuffer, out uint pulOutAuthBufferSize,
        [MarshalAs(UnmanagedType.Bool)] ref bool pfSave, int dwFlags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredUnPackAuthenticationBuffer(
        int dwFlags, IntPtr pAuthBuffer, uint cbAuthBuffer,
        StringBuilder pszUserName, ref int pcchMaxUserName,
        StringBuilder pszDomainName, ref int pcchMaxDomainName,
        StringBuilder pszPassword, ref int pcchMaxPassword);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredPackAuthenticationBuffer(
        int dwFlags, string pszUserName, string pszPassword, IntPtr pPackedCredentials, ref int pcbPackedCredentials);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr ptr);

    private readonly object _sessionLock = new();
    private CimSession? _session;
    private bool _useDcom;
    private string? _rawUserName;

    /// <summary>Host name or IP exactly as passed to --computer (used for RDP :2179 and WinRM).</summary>
    public string ComputerName { get; }
    public string? UserName { get; private set; }
    public string? Password { get; private set; }
    public string? ResolvedMachineName { get; private set; }

    /// <summary>Domain part of the credentials; "" means a local account on the remote host ("\user" / ".\user").</summary>
    public string? Domain { get; private set; }

    /// <summary>--viewer-ip: IPv4 the remote VMs must connect to (default: local address routed towards the host).</summary>
    public string? ViewerAddressOverride { get; set; }

    public bool HasExplicitCredentials => UserName != null;
    public string DisplayName => ResolvedMachineName ?? ComputerName;
    public string CimProtocol => _useDcom ? "DCOM" : "WS-Man";

    /// <summary>Local remote-host accounts resolve to "HOSTNAME\user" once the NetBIOS name is known.</summary>
    public string? EffectiveDomain => Domain == string.Empty ? ResolvedMachineName ?? string.Empty : Domain;

    public RemoteHostConnection(string computerName, string? userName, string? password)
    {
        ComputerName = computerName.Trim().TrimStart('\\');
        if (!string.IsNullOrWhiteSpace(userName))
        {
            SetCredentials(userName, password ?? string.Empty);
        }
    }

    /// <summary>
    /// IPv4 address of this PC that guests on the remote host should use for the direct TCP audio/touch
    /// connection: --viewer-ip, otherwise the local interface address the OS routes towards the host.
    /// </summary>
    public string? GetViewerIPv4Address()
    {
        if (!string.IsNullOrWhiteSpace(ViewerAddressOverride))
        {
            return ViewerAddressOverride.Trim();
        }

        try
        {
            IPAddress? target = Dns.GetHostAddresses(ComputerName).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (target == null)
            {
                return null;
            }

            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(target, 2179); // UDP connect only selects the route, nothing is sent
            return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
        }
        catch
        {
            return null;
        }
    }

    public static bool IsLocalComputerName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.Trim() is "." or "localhost" or "127.0.0.1" or "::1" ||
        string.Equals(name.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    // ========================================================================
    // Connection test + native Windows credential prompt
    // ========================================================================

    /// <summary>
    /// Verifies CIM access to the remote host (WS-Man first, DCOM fallback). If access is denied
    /// (or the password was omitted), shows the standard Windows credential dialog and retries.
    /// </summary>
    public bool EnsureConnected(out string? error)
    {
        if (HasExplicitCredentials && string.IsNullOrEmpty(Password) &&
            !PromptForCredentials($"Enter the password for '{_rawUserName}' on Hyper-V host '{ComputerName}'."))
        {
            error = "Credential prompt cancelled.";
            return false;
        }

        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (TryOpenSession(out error, out bool accessDenied))
            {
                try
                {
                    ResolvedMachineName = Execute(s => QueryFirstValue(s, Cimv2Namespace, "SELECT Name FROM Win32_ComputerSystem", "Name"));
                }
                catch
                {
                }
                return true;
            }

            if (!accessDenied && (attempt > 0 || HasExplicitCredentials))
            {
                return false;
            }

            if (!PromptForCredentials($"Connecting to Hyper-V host '{ComputerName}' failed:\n{error}"))
            {
                error = "Credential prompt cancelled.";
                return false;
            }
        }

        error = "Too many failed authentication attempts.";
        return false;
    }

    public bool PromptForCredentials(string message)
    {
        var info = new CREDUI_INFO
        {
            cbSize = Marshal.SizeOf<CREDUI_INFO>(),
            hwndParent = IntPtr.Zero,
            pszCaptionText = $"VMStream - Connect to {ComputerName}",
            pszMessageText = message.Length > 1000 ? message[..1000] : message
        };

        IntPtr inBuffer = IntPtr.Zero;
        int inSize = 0;
        if (!string.IsNullOrEmpty(_rawUserName))
        {
            CredPackAuthenticationBuffer(CRED_PACK_GENERIC_CREDENTIALS, _rawUserName, string.Empty, IntPtr.Zero, ref inSize);
            if (inSize > 0)
            {
                inBuffer = Marshal.AllocCoTaskMem(inSize);
                if (!CredPackAuthenticationBuffer(CRED_PACK_GENERIC_CREDENTIALS, _rawUserName, string.Empty, inBuffer, ref inSize))
                {
                    Marshal.FreeCoTaskMem(inBuffer);
                    inBuffer = IntPtr.Zero;
                    inSize = 0;
                }
            }
        }

        try
        {
            uint authPackage = 0;
            bool save = false;
            int rc = CredUIPromptForWindowsCredentials(
                ref info, 0, ref authPackage, inBuffer, (uint)inSize,
                out IntPtr outBuffer, out uint outSize, ref save, CREDUIWIN_GENERIC);
            if (rc != 0 || outBuffer == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var user = new StringBuilder(514);
                var domain = new StringBuilder(338);
                var password = new StringBuilder(514);
                int userLen = user.Capacity, domainLen = domain.Capacity, passwordLen = password.Capacity;
                if (!CredUnPackAuthenticationBuffer(0, outBuffer, outSize, user, ref userLen, domain, ref domainLen, password, ref passwordLen))
                {
                    return false;
                }

                string typedUser = domain.Length > 0 ? $"{domain}\\{user}" : user.ToString();
                SetCredentials(typedUser, password.ToString());
                password.Clear();
                InvalidateSession();
                return true;
            }
            finally
            {
                CoTaskMemFree(outBuffer);
            }
        }
        finally
        {
            if (inBuffer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(inBuffer);
            }
        }
    }

    private void SetCredentials(string rawUserName, string password)
    {
        _rawUserName = rawUserName.Trim();
        Password = password;

        int slash = _rawUserName.IndexOf('\\');
        if (slash >= 0)
        {
            string domain = _rawUserName[..slash];
            Domain = domain == "." ? string.Empty : domain;
            UserName = _rawUserName[(slash + 1)..];
        }
        else
        {
            Domain = null; // "user" or UPN "user@domain"
            UserName = _rawUserName;
        }
    }

    // ========================================================================
    // CIM sessions (WS-Man -> DCOM fallback)
    // ========================================================================

    internal T Execute<T>(Func<CimSession, T> action)
    {
        try
        {
            return action(GetOrCreateSession());
        }
        catch (CimException)
        {
            InvalidateSession();
            return action(GetOrCreateSession());
        }
    }

    private bool TryOpenSession(out string? error, out bool accessDenied)
    {
        InvalidateSession();
        var errors = new StringBuilder();
        accessDenied = false;

        foreach (bool dcom in new[] { false, true })
        {
            CimSession? session = null;
            try
            {
                session = CreateSession(dcom);
                if (session.TestConnection(out CimInstance? instance, out CimException? cimError))
                {
                    instance?.Dispose();
                    lock (_sessionLock)
                    {
                        _useDcom = dcom;
                        _session = session;
                    }
                    error = null;
                    return true;
                }

                accessDenied |= IsAccessDenied(cimError);
                errors.AppendLine($"{(dcom ? "DCOM" : "WS-Man")}: {cimError?.Message?.Trim() ?? "connection failed"}");
            }
            catch (Exception ex)
            {
                accessDenied |= IsAccessDenied(ex);
                errors.AppendLine($"{(dcom ? "DCOM" : "WS-Man")}: {ex.Message.Trim()}");
            }
            session?.Dispose();
        }

        error = errors.ToString().Trim();
        return false;
    }

    private CimSession GetOrCreateSession()
    {
        lock (_sessionLock)
        {
            return _session ??= CreateSession(_useDcom);
        }
    }

    private void InvalidateSession()
    {
        CimSession? old;
        lock (_sessionLock)
        {
            old = _session;
            _session = null;
        }
        try { old?.Dispose(); } catch { }
    }

    private CimSession CreateSession(bool dcom)
    {
        CimSessionOptions options = dcom ? new DComSessionOptions() : new WSManSessionOptions();
        options.Timeout = TimeSpan.FromSeconds(20);

        if (HasExplicitCredentials)
        {
            SecureString securePassword = new();
            foreach (char c in Password ?? string.Empty)
            {
                securePassword.AppendChar(c);
            }
            securePassword.MakeReadOnly();

            string? domain = string.IsNullOrEmpty(EffectiveDomain) ? null : EffectiveDomain;
            options.AddDestinationCredentials(new CimCredential(PasswordAuthenticationMechanism.Default, domain, UserName, securePassword));
        }

        return CimSession.Create(ComputerName, options);
    }

    private static bool IsAccessDenied(Exception? ex) =>
        ex is UnauthorizedAccessException ||
        (ex is CimException cim && cim.NativeErrorCode == NativeErrorCode.AccessDenied) ||
        (ex != null && (uint)ex.HResult == 0x80070005);

    private static string? QueryFirstValue(CimSession session, string ns, string wql, string property)
    {
        foreach (CimInstance instance in session.QueryInstances(ns, "WQL", wql))
        {
            using (instance)
            {
                return instance.CimInstanceProperties[property]?.Value?.ToString();
            }
        }
        return null;
    }
}
