// Adapted from windows-bt-proxy-for-ha (https://github.com/rubenwe/windows-bt-proxy-for-ha, MIT licence in
// WinUIAppKit/EspHome/LICENSE-windows-bt-proxy-for-ha.txt,
// Copyright (c) 2026 Ruben W.), Discovery/DnsSdAdvertiser.cs, CompletionTracker.cs and TxtRecords.cs.
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WinUIAppKit.EspHome;

/// <summary>
/// Advertises the device as an <c>_esphomelib._tcp</c> service through Windows' own DNS-SD API (<c>dnsapi.dll</c>,
/// Windows 10 and later), one registration per network interface, so Home Assistant's ESPHome integration discovers
/// it. Windows' DNS client service answers the queries, so the app needs no mDNS socket or firewall rule of its own.
/// <see cref="Publish"/> replaces what was published before.
/// </summary>
internal sealed unsafe partial class DnsSdAdvertiser : IDisposable
{
    static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    const string ServiceType = "_esphomelib._tcp.local";
    const string NoiseProtocol = "Noise_NNpsk0_25519_ChaChaPoly_SHA256";
    const uint DnsRequestPending = 9506;
    const uint DnsQueryRequestVersion1 = 1;

    readonly Lock _gate = new();
    List<Registration> _active = [];
    string? _published;
    bool _disposed;

    /// <summary>
    /// Registers the device on every advertisable interface, unless nothing it would announce (interfaces, addresses,
    /// identity) has changed since the last publish. Windows reports address changes for many things that do not
    /// matter here (a DHCP renewal), and each publish briefly withdraws the device. Blocks for up to a few seconds
    /// while old registrations are withdrawn, so call it off the UI thread.
    /// </summary>
    public void Publish(EspHomeIdentity identity, int port)
    {
        var interfaces = NetInterface.Advertisable();
        var state = $"{identity}|{port}|" + string.Join(";", interfaces.OrderBy(i => i.Index).Select(i => $"{i.Index}={i.IPv4}"));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (state == _published)
            {
                return;
            }

            Withdraw(TimeSpan.FromSeconds(3));
            var txt = TxtRecords(identity, interfaces);
            foreach (var nic in interfaces)
            {
                if (Register(identity.Name, port, txt, nic) is { } registration)
                {
                    _active.Add(registration);
                }
            }

            if (_active.Count == 0)
            {
                Logger.Warn("mDNS: not advertised on any network interface");
            }

            _published = state;
        }
    }

    /// <summary>
    /// Withdraws the device. <paramref name="wait"/> bounds the wait for Windows to confirm; at app exit it is zero,
    /// and registrations still owed a callback are left for the process exit to reclaim.
    /// </summary>
    public void Stop(TimeSpan wait)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Withdraw(wait);
        }
    }

    public void Dispose() => Stop(TimeSpan.FromSeconds(3));

    /// <summary>The TXT records ESPHome devices publish, which Home Assistant's discovery reads.</summary>
    static Dictionary<string, string> TxtRecords(EspHomeIdentity identity, IReadOnlyList<NetInterface> interfaces) => new()
    {
        ["friendly_name"] = identity.FriendlyName,
        ["version"] = ApiMessages.EsphomeVersion,
        ["mac"] = identity.MacHex,                 // required: Home Assistant drops a discovery without it
        ["platform"] = "Windows",
        ["board"] = "windows",
        ["network"] = interfaces is [{ Type: NetworkInterfaceType.Wireless80211 }, ..] ? "wifi" : "ethernet",
        ["project_name"] = identity.ProjectName,
        ["project_version"] = identity.ProjectVersion,
        ["api_encryption"] = NoiseProtocol,         // Home Assistant goes straight to asking for the key
    };

    Registration? Register(string name, int port, Dictionary<string, string> txt, NetInterface nic)
    {
        var instance = ConstructInstance(name, (ushort)port, txt, nic.IPv4);
        if (instance == 0)
        {
            Logger.Warn("mDNS: couldn't build the service record for {Interface}", nic.Name);
            return null;
        }

        var registration = new Registration(nic.Name, instance);
        registration.Handle = GCHandle.Alloc(registration);

        var request = (DnsServiceRegisterRequest*)NativeMemory.AllocZeroed((nuint)sizeof(DnsServiceRegisterRequest));
        request->Version = DnsQueryRequestVersion1;
        request->InterfaceIndex = (uint)nic.Index;
        request->ServiceInstance = instance;
        request->CompletionCallback = (nint)(delegate* unmanaged[Stdcall]<uint, nint, nint, void>)&OnComplete;
        request->QueryContext = GCHandle.ToIntPtr(registration.Handle);
        registration.Request = request;

        registration.Expect();   // before the call: the callback may fire inside it
        uint status = DnsServiceRegister(request, 0);
        if (status != DnsRequestPending)
        {
            registration.NoCallback();
            if (status != 0)
            {
                Logger.Warn("mDNS: registering on {Interface} failed, status {Status}", nic.Name, status);
                registration.Release();
                return null;
            }
        }

        Logger.Info("mDNS: advertising {Name} on {Interface} ({Address}:{Port})", name, nic.Name, nic.IPv4, port);
        return registration;
    }

    static nint ConstructInstance(string name, ushort port, Dictionary<string, string> txt, IPAddress ipv4)
    {
        var keys = new nint[txt.Count];
        var values = new nint[txt.Count];
        try
        {
            int i = 0;
            foreach (var (key, value) in txt)
            {
                keys[i] = Marshal.StringToCoTaskMemUni(key);
                values[i] = Marshal.StringToCoTaskMemUni(value);
                i++;
            }

            // IP4_ADDRESS holds the address bytes in network order: the same memory layout as these 4 bytes.
            Span<byte> octets = stackalloc byte[4];
            ipv4.TryWriteBytes(octets, out _);
            uint ip4 = Unsafe.ReadUnaligned<uint>(ref MemoryMarshal.GetReference(octets));

            fixed (nint* k = keys)
            fixed (nint* v = values)
            {
                // The API copies everything. The SRV target is the computer's own name: Windows' mDNS responder only
                // answers address queries for that, and Home Assistant drops a discovery whose host it cannot resolve.
                return DnsServiceConstructInstance(
                    $"{name}.{ServiceType}", $"{Dns.GetHostName()}.local", &ip4, 0, port, 0, 0, (uint)txt.Count, k, v);
            }
        }
        finally
        {
            foreach (var p in keys)
            {
                Marshal.FreeCoTaskMem(p);
            }

            foreach (var p in values)
            {
                Marshal.FreeCoTaskMem(p);
            }
        }
    }

    /// <summary>
    /// Deregisters everything. A registration is freed only once every callback Windows owes it has arrived;
    /// one still owed after <paramref name="wait"/> is leaked, because freeing it could crash the callback.
    /// </summary>
    void Withdraw(TimeSpan wait)
    {
        var active = _active;
        _active = [];
        _published = null;

        foreach (var registration in active)
        {
            registration.Expect();
            registration.BeginClose();
            uint status = DnsServiceDeRegister(registration.Request, 0);
            if (status != DnsRequestPending)
            {
                registration.NoCallback();
                if (status != 0)
                {
                    Logger.Warn("mDNS: withdrawing from {Interface} failed, status {Status}", registration.InterfaceName, status);
                }
            }
        }

        var deadline = DateTime.UtcNow + wait;
        foreach (var registration in active)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (registration.WaitSettled(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
            {
                registration.Release();
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void OnComplete(uint status, nint context, nint instance)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is not Registration registration)
            {
                return;
            }

            try
            {
                // The callback gets its own copy of the instance, which is ours to free.
                if (instance != 0 && instance != registration.Instance)
                {
                    DnsServiceFreeInstance(instance);
                }

                if (status != 0)
                {
                    Logger.Warn("mDNS: Windows reported status {Status} for {Interface}", status, registration.InterfaceName);
                }
            }
            finally
            {
                // The last use of the registration: once it settles, Release may free it.
                registration.Arrived();
            }
        }
        catch
        {
            // An exception must never cross into native code.
        }
    }

    /// <summary>
    /// One service instance on one interface, everything the native API still points at, and a count of the
    /// completion callbacks Windows still owes it, so nothing is freed while a callback could still use it.
    /// </summary>
    sealed class Registration(string interfaceName, nint instance)
    {
        readonly Lock _gate = new();
        readonly ManualResetEventSlim _settled = new();
        int _outstanding;
        bool _closing;

        public string InterfaceName { get; } = interfaceName;

        public nint Instance { get; } = instance;

        public GCHandle Handle { get; set; }

        public DnsServiceRegisterRequest* Request { get; set; }

        /// <summary>A native call that will report through the callback is about to be made.</summary>
        public void Expect()
        {
            lock (_gate)
            {
                _outstanding++;
            }
        }

        /// <summary>The native call returned without scheduling a callback.</summary>
        public void NoCallback() => Complete();

        /// <summary>A callback arrived; called last.</summary>
        public void Arrived() => Complete();

        /// <summary>No further native calls will be made.</summary>
        public void BeginClose()
        {
            lock (_gate)
            {
                _closing = true;
                if (_outstanding == 0)
                {
                    _settled.Set();
                }
            }
        }

        public bool WaitSettled(TimeSpan timeout) => _settled.Wait(timeout);

        /// <summary>Frees the native instance, the request and the callback context. Only once settled.</summary>
        public void Release()
        {
            DnsServiceFreeInstance(Instance);
            NativeMemory.Free(Request);
            Request = null;
            Handle.Free();
        }

        void Complete()
        {
            lock (_gate)
            {
                _outstanding--;
                if (_closing && _outstanding == 0)
                {
                    _settled.Set();
                }
            }
        }
    }

    /// <summary>DNS_SERVICE_REGISTER_REQUEST from windns.h.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct DnsServiceRegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public nint ServiceInstance;
        public nint CompletionCallback;
        public nint QueryContext;
        public nint Credentials;
        public int UnicastEnabled;
    }

    [LibraryImport("dnsapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint DnsServiceConstructInstance(
        string serviceName, string hostName, uint* ip4, nint ip6, ushort port, ushort priority, ushort weight,
        uint propertiesCount, nint* keys, nint* values);

    [LibraryImport("dnsapi.dll")]
    private static partial void DnsServiceFreeInstance(nint instance);

    [LibraryImport("dnsapi.dll")]
    private static partial uint DnsServiceRegister(DnsServiceRegisterRequest* request, nint cancel);

    [LibraryImport("dnsapi.dll")]
    private static partial uint DnsServiceDeRegister(DnsServiceRegisterRequest* request, nint cancel);
}
