// ============================================================================
// HyperVVmDiscovery.cs - Hyper-V WMI v2 VM Enumeration & Control
// Queries root\virtualization\v2 -> Msvm_ComputerSystem, CPU, RAM, and GPU-PV
// on the local host or a remote --computer host (CIM over WS-Man / DCOM).
// Project: VMStream - Host Console Client (HvConsole.Host)
// ============================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using HvConsole.Host.Remote;
using Microsoft.Management.Infrastructure;

namespace HvConsole.Host.Wmi;

public enum HyperVVmState : ushort
{
    Unknown   = 0,
    Running   = 2,
    Off       = 3,
    Stopping  = 4,
    Saved     = 6,
    Paused    = 9,
    Starting  = 10,
    Reset     = 11,
    Saving    = 32773,
    Pausing   = 32776,
    Resuming  = 32777,
    FastSaved = 32769,
    FastPaused = 32768
}

public sealed record HyperVVmInfo
{
    public required Guid VmId { get; init; }
    public required string Name { get; init; }
    public required HyperVVmState RawState { get; init; }
    public required string StateDisplay { get; init; }
    public required int CpuCount { get; init; }
    public required long MemoryMb { get; init; }
    public required bool HasGpuPv { get; init; }
    public required TimeSpan Uptime { get; init; }

    /// <summary>Remote Hyper-V host owning this VM (null = local host).</summary>
    public RemoteHostConnection? RemoteHost { get; init; }

    public string HostDisplayName => RemoteHost?.DisplayName ?? Environment.MachineName;

    public bool IsRunning => RawState == HyperVVmState.Running;

    /// <summary>
    /// Formats the VM GUID strictly WITHOUT curly braces ("d8a3f120-...")
    /// as required by vmms.exe on port 2179 for ExtendedSettings["PCB"].
    /// Passing braces "{...}" causes silent connection rejection (0x80070057).
    /// </summary>
    public string PcbGuidString => VmId.ToString("D").ToLowerInvariant();
}

public static class HyperVVmDiscovery
{
    private const string VirtualizationNamespace = @"root\virtualization\v2";

    public static IReadOnlyList<HyperVVmInfo> DiscoverLocalVirtualMachines(RemoteHostConnection? remoteHost = null)
        => WithSession(remoteHost, session => DiscoverVirtualMachines(session, remoteHost));

    private static IReadOnlyList<HyperVVmInfo> DiscoverVirtualMachines(CimSession session, RemoteHostConnection? remoteHost)
    {
        var results = new List<HyperVVmInfo>();

        // Map VM InstanceID/Name -> GPU-PV status, vCPU count, and Memory MB
        var gpuPartitionVms = QueryVmsWithGpuPartition(session);
        var (cpuByVmId, memByVmId) = QueryVmHardwareSettings(session);

        foreach (CimInstance vmObj in session.QueryInstances(
                     VirtualizationNamespace,
                     "WQL",
                     "SELECT Name, ElementName, Caption, EnabledState, OnTimeInMilliseconds FROM Msvm_ComputerSystem"))
        {
            using (vmObj)
            {
                string? nameProp = GetProperty(vmObj, "Name")?.ToString();
                string? elementName = GetProperty(vmObj, "ElementName")?.ToString();
                string? caption = GetProperty(vmObj, "Caption")?.ToString();

                // Skip the Host computer system record (where Name == Environment.MachineName)
                if (string.IsNullOrWhiteSpace(nameProp) || !Guid.TryParse(nameProp, out Guid vmGuid))
                {
                    continue;
                }

                if (caption != null &&
                    !caption.Contains("Virtual Machine", StringComparison.OrdinalIgnoreCase) &&
                    !caption.Contains("Maszyna wirtualna", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(nameProp, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ushort enabledStateRaw = Convert.ToUInt16(GetProperty(vmObj, "EnabledState") ?? 0);
                ulong uptimeMs = Convert.ToUInt64(GetProperty(vmObj, "OnTimeInMilliseconds") ?? 0UL);

                var state = Enum.IsDefined(typeof(HyperVVmState), enabledStateRaw)
                    ? (HyperVVmState)enabledStateRaw
                    : HyperVVmState.Unknown;

                string key = vmGuid.ToString("D").ToUpperInvariant();
                int vCpus = cpuByVmId.TryGetValue(key, out int c) ? c : 2;
                long ramMb = memByVmId.TryGetValue(key, out long m) ? m : 4096;
                bool hasGpuPv = gpuPartitionVms.Contains(key);

                results.Add(new HyperVVmInfo
                {
                    VmId = vmGuid,
                    Name = string.IsNullOrWhiteSpace(elementName) ? vmGuid.ToString("D") : elementName,
                    RawState = state,
                    StateDisplay = FormatStateDisplay(state),
                    CpuCount = vCpus,
                    MemoryMb = ramMb,
                    HasGpuPv = hasGpuPv,
                    Uptime = TimeSpan.FromMilliseconds(uptimeMs),
                    RemoteHost = remoteHost
                });
            }
        }

        return results
            .OrderByDescending(v => v.IsRunning)
            .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static HyperVVmInfo? FindVmByNameOrGuid(string nameOrGuid, RemoteHostConnection? remoteHost = null)
    {
        var allVms = DiscoverLocalVirtualMachines(remoteHost);
        if (Guid.TryParse(nameOrGuid.Trim('{', '}', ' '), out Guid parsedGuid))
        {
            return allVms.FirstOrDefault(v => v.VmId == parsedGuid);
        }

        return allVms.FirstOrDefault(v =>
            string.Equals(v.Name, nameOrGuid, StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryStartVirtualMachine(Guid vmGuid, out string? errorMessage, RemoteHostConnection? remoteHost = null)
    {
        try
        {
            string? error = WithSession(remoteHost, session =>
            {
                string guidStr = vmGuid.ToString("D").ToUpperInvariant();
                foreach (CimInstance vm in session.QueryInstances(
                             VirtualizationNamespace,
                             "WQL",
                             $"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{guidStr}'"))
                {
                    using (vm)
                    {
                        var inParams = new CimMethodParametersCollection
                        {
                            CimMethodParameter.Create("RequestedState", (ushort)2, CimType.UInt16, CimFlags.In) // Enabled / Running
                        };
                        using CimMethodResult outParams = session.InvokeMethod(VirtualizationNamespace, vm, "RequestStateChange", inParams);
                        uint returnValue = Convert.ToUInt32(outParams.ReturnValue?.Value ?? 1u);
                        // 0 = Completed with No Error, 4096 = Job Started
                        return returnValue is 0 or 4096
                            ? null
                            : $"WMI RequestStateChange returned code {returnValue}.";
                    }
                }

                return $"VM {vmGuid:D} not found in root\\virtualization\\v2.";
            });

            errorMessage = error;
            return error == null;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Adds/updates (value != null) or removes (value == null) a host-to-guest Hyper-V Data Exchange (KVP)
    /// item. The guest sees it under HKLM\SOFTWARE\Microsoft\Virtual Machine\External\{name}.
    /// </summary>
    public static bool TrySetGuestKvpItem(Guid vmGuid, string name, string? value, out string? errorMessage, RemoteHostConnection? remoteHost = null)
    {
        try
        {
            errorMessage = WithSession(remoteHost, session =>
            {
                string guidStr = vmGuid.ToString("D").ToUpperInvariant();
                using CimInstance? vm = session.QueryInstances(
                        VirtualizationNamespace,
                        "WQL",
                        $"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{guidStr}'")
                    .FirstOrDefault();
                using CimInstance? managementService = session.QueryInstances(
                        VirtualizationNamespace,
                        "WQL",
                        "SELECT * FROM Msvm_VirtualSystemManagementService")
                    .FirstOrDefault();
                if (vm == null || managementService == null)
                {
                    return $"VM {vmGuid:D} or Msvm_VirtualSystemManagementService not found.";
                }

                // Embedded Msvm_KvpExchangeDataItem (WMIDTD20 text), Source = 0 (host -> guest)
                string dataItem =
                    "<INSTANCE CLASSNAME=\"Msvm_KvpExchangeDataItem\">" +
                    $"<PROPERTY NAME=\"Data\" TYPE=\"string\"><VALUE>{System.Security.SecurityElement.Escape(value ?? string.Empty)}</VALUE></PROPERTY>" +
                    $"<PROPERTY NAME=\"Name\" TYPE=\"string\"><VALUE>{System.Security.SecurityElement.Escape(name)}</VALUE></PROPERTY>" +
                    "<PROPERTY NAME=\"Source\" TYPE=\"uint16\"><VALUE>0</VALUE></PROPERTY>" +
                    "</INSTANCE>";

                string[] methods = value == null
                    ? new[] { "RemoveKvpItems" }
                    : new[] { "ModifyKvpItems", "AddKvpItems" }; // Modify fails when the item does not exist yet
                string? lastError = null;
                foreach (string method in methods)
                {
                    var inParams = new CimMethodParametersCollection
                    {
                        CimMethodParameter.Create("TargetSystem", vm, CimType.Reference, CimFlags.In),
                        CimMethodParameter.Create("DataItems", new[] { dataItem }, CimType.StringArray, CimFlags.In)
                    };
                    using CimMethodResult result = session.InvokeMethod(VirtualizationNamespace, managementService, method, inParams);
                    lastError = WaitForMethodResult(session, result, method);
                    if (lastError == null)
                    {
                        return null;
                    }
                }
                return lastError;
            });
            return errorMessage == null;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>Returns null on success; waits for Msvm_ConcreteJob when the method returned 4096 (Job Started).</summary>
    private static string? WaitForMethodResult(CimSession session, CimMethodResult result, string method)
    {
        uint returnValue = Convert.ToUInt32(result.ReturnValue?.Value ?? 1u);
        if (returnValue == 0)
        {
            return null;
        }
        if (returnValue != 4096 || result.OutParameters["Job"]?.Value is not CimInstance jobRef)
        {
            return $"{method} returned code {returnValue}.";
        }

        // JobState: 7 = Completed, 8 = Terminated, 9 = Killed, 10 = Exception
        for (int i = 0; i < 100; i++)
        {
            using CimInstance job = session.GetInstance(VirtualizationNamespace, jobRef);
            ushort state = Convert.ToUInt16(GetProperty(job, "JobState") ?? 0);
            if (state == 7)
            {
                return null;
            }
            if (state >= 8)
            {
                return $"{method} job failed: {GetProperty(job, "ErrorDescription") ?? $"JobState {state}"}";
            }
            System.Threading.Thread.Sleep(100);
        }
        return $"{method} job timed out.";
    }

    private static T WithSession<T>(RemoteHostConnection? remoteHost, Func<CimSession, T> action)
    {
        if (remoteHost != null)
        {
            return remoteHost.Execute(action);
        }

        using CimSession localSession = CimSession.Create(null);
        return action(localSession);
    }

    private static object? GetProperty(CimInstance instance, string name) => instance.CimInstanceProperties[name]?.Value;

    private static HashSet<string> QueryVmsWithGpuPartition(CimSession session)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (CimInstance obj in session.QueryInstances(VirtualizationNamespace, "WQL", "SELECT InstanceID FROM Msvm_GpuPartitionSettingData"))
            {
                using (obj)
                {
                    string? instanceId = GetProperty(obj, "InstanceID")?.ToString();
                    string? vmGuid = ExtractVmGuidFromInstanceId(instanceId);
                    if (vmGuid != null)
                    {
                        set.Add(vmGuid);
                    }
                }
            }
        }
        catch
        {
            // Msvm_GpuPartitionSettingData may not exist on older Hyper-V builds
        }
        return set;
    }

    private static (Dictionary<string, int> CpuByVm, Dictionary<string, long> MemByVm) QueryVmHardwareSettings(CimSession session)
    {
        var cpuByVm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var memByVm = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (CimInstance obj in session.QueryInstances(VirtualizationNamespace, "WQL", "SELECT InstanceID, VirtualQuantity FROM Msvm_ProcessorSettingData"))
            {
                using (obj)
                {
                    string? vmGuid = ExtractVmGuidFromInstanceId(GetProperty(obj, "InstanceID")?.ToString());
                    object? quantity = GetProperty(obj, "VirtualQuantity");
                    if (vmGuid != null && quantity != null)
                    {
                        cpuByVm[vmGuid] = Convert.ToInt32(quantity);
                    }
                }
            }

            foreach (CimInstance obj in session.QueryInstances(VirtualizationNamespace, "WQL", "SELECT InstanceID, VirtualQuantity FROM Msvm_MemorySettingData"))
            {
                using (obj)
                {
                    string? vmGuid = ExtractVmGuidFromInstanceId(GetProperty(obj, "InstanceID")?.ToString());
                    object? quantity = GetProperty(obj, "VirtualQuantity");
                    if (vmGuid != null && quantity != null)
                    {
                        memByVm[vmGuid] = Convert.ToInt64(quantity);
                    }
                }
            }
        }
        catch
        {
            // Ignore partial hardware query failures
        }

        return (cpuByVm, memByVm);
    }

    private static string? ExtractVmGuidFromInstanceId(string? instanceId)
    {
        // Typical format: "Microsoft:D8A3F120-5C3D-4F18-9A2E-7D6C4B8E1001\\..."
        if (string.IsNullOrWhiteSpace(instanceId)) return null;

        int colonIdx = instanceId.IndexOf(':');
        if (colonIdx < 0 || colonIdx + 36 >= instanceId.Length) return null;

        string candidate = instanceId.Substring(colonIdx + 1, 36);
        return Guid.TryParse(candidate, out Guid g) ? g.ToString("D").ToUpperInvariant() : null;
    }

    private static string FormatStateDisplay(HyperVVmState state) => state switch
    {
        HyperVVmState.Running               => "Running",
        HyperVVmState.Off                   => "Off",
        HyperVVmState.Paused or
        HyperVVmState.FastPaused            => "Paused",
        HyperVVmState.Saved or
        HyperVVmState.FastSaved             => "Saved",
        HyperVVmState.Starting              => "Starting...",
        HyperVVmState.Stopping              => "Stopping...",
        _                                   => state.ToString()
    };
}
